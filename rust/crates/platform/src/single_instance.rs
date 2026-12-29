//! One application instance per user and session.
//!
//! The names and the message are those of the .NET version, so that the two versions never run on the same data at once and can
//! activate each other. With `<scope>` = `<ASCII letters and digits of the instance name, at most 32>-<first 12 bytes of
//! SHA-256(UTF-8 "<instance name>\n<user SID>") as lower-case hex>`:
//!
//! * mutex `Local\<scope>`: whoever created it is the first instance; an open handle marks it as running;
//! * pipe `\\.\pipe\<scope>`, restricted to the current user: a later instance writes `ACTIVATE` and exits.

/// Holding this marks the instance as running.
pub struct SingleInstanceGuard {
    #[cfg(windows)]
    inner: native::Guard,
}

impl SingleInstanceGuard {
    /// `instance_name` is normally [`PRODUCT_NAME`](crate::product::PRODUCT_NAME).
    pub fn acquire(instance_name: &str) -> Result<Self, String> {
        #[cfg(windows)]
        {
            native::Guard::acquire(instance_name).map(|inner| Self { inner })
        }
        #[cfg(not(windows))]
        {
            let _ = instance_name;
            Ok(Self {})
        }
    }

    /// Always true where the check is not supported.
    pub fn is_first_instance(&self) -> bool {
        #[cfg(windows)]
        {
            self.inner.is_first_instance
        }
        #[cfg(not(windows))]
        true
    }

    /// Listens for later instances (first instance only). `on_activate` runs on a background thread: post to the event loop.
    pub fn start_listening(&mut self, on_activate: impl Fn() + Send + 'static) -> Result<(), String> {
        if !self.is_first_instance() {
            return Err("Only the first instance listens for activation requests.".into());
        }
        #[cfg(windows)]
        {
            self.inner.start_listening(Box::new(on_activate))
        }
        #[cfg(not(windows))]
        {
            drop(on_activate);
            Ok(())
        }
    }

    /// Asks the first instance to bring its window to the front; waits up to 3 seconds. False when it did not answer.
    pub fn signal_first_instance(&self) -> bool {
        #[cfg(windows)]
        {
            self.inner.signal_first_instance()
        }
        #[cfg(not(windows))]
        false
    }
}

#[cfg(any(windows, test))]
fn scoped_name(instance_name: &str, user: &str) -> String {
    use sha2::{Digest, Sha256};
    let hash = Sha256::digest(format!("{instance_name}\n{user}"));
    let mut name: String = instance_name.chars().filter(char::is_ascii_alphanumeric).take(32).collect();
    name.push('-');
    for byte in &hash[..12] {
        name.push_str(&format!("{byte:02x}"));
    }
    name
}

#[cfg(windows)]
mod native {
    use super::scoped_name;
    use crate::wide;
    use std::{
        os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle},
        sync::mpsc,
        time::{Duration, Instant},
    };
    use windows::{
        Win32::{
            Foundation::{
                ERROR_ACCESS_DENIED, ERROR_ALREADY_EXISTS, ERROR_FILE_NOT_FOUND, ERROR_IO_PENDING, ERROR_PIPE_BUSY,
                ERROR_PIPE_CONNECTED, GENERIC_WRITE, GetLastError, HANDLE, HLOCAL, LocalFree, WAIT_OBJECT_0, WIN32_ERROR,
            },
            Security::{
                Authorization::{
                    ConvertSidToStringSidW, ConvertStringSecurityDescriptorToSecurityDescriptorW, GetSecurityInfo,
                    SDDL_REVISION_1, SE_KERNEL_OBJECT,
                },
                GetTokenInformation, OWNER_SECURITY_INFORMATION, PSECURITY_DESCRIPTOR, PSID, SECURITY_ATTRIBUTES,
                TOKEN_INFORMATION_CLASS, TOKEN_OWNER, TOKEN_QUERY, TOKEN_USER, TokenOwner, TokenUser,
            },
            Storage::FileSystem::{
                CreateFileW, FILE_FLAG_OVERLAPPED, FILE_SHARE_NONE, OPEN_EXISTING, PIPE_ACCESS_INBOUND, ReadFile,
                SECURITY_IDENTIFICATION, SECURITY_SQOS_PRESENT, WriteFile,
            },
            System::{
                IO::{CancelIoEx, GetOverlappedResult, OVERLAPPED},
                Pipes::{
                    ConnectNamedPipe, CreateNamedPipeW, PIPE_READMODE_BYTE, PIPE_REJECT_REMOTE_CLIENTS, PIPE_TYPE_BYTE,
                    PIPE_WAIT, WaitNamedPipeW,
                },
                Threading::{
                    CreateEventW, CreateMutexW, GetCurrentProcess, INFINITE, OpenProcessToken, SetEvent, WaitForMultipleObjects,
                    WaitForSingleObject,
                },
            },
        },
        core::{Error, PCWSTR, PWSTR},
    };

    const ACTIVATE_MESSAGE: &[u8; 8] = b"ACTIVATE";
    const CONNECT_TIMEOUT: Duration = Duration::from_secs(3);
    /// A client that connects and stays silent must not block the next one.
    const READ_TIMEOUT_MS: u32 = 5000;
    const STOP_TIMEOUT: Duration = Duration::from_secs(2);

    pub struct Guard {
        pub is_first_instance: bool,
        /// `None` when the mutex belongs to an instance this process may not access (for example an elevated one).
        _mutex: Option<OwnedHandle>,
        pipe_name: Vec<u16>,
        listener: Option<Listener>,
    }

    struct Listener {
        stop: OwnedHandle,
        /// Disconnected when the thread has ended.
        ended: mpsc::Receiver<()>,
    }

    impl Guard {
        pub fn acquire(instance_name: &str) -> Result<Self, String> {
            let scope = scoped_name(instance_name, &current_sid(TokenUser).map_err(describe)?);
            let name = wide(&format!(r"Local\{scope}"));
            // SAFETY: the name is NUL-terminated; the last error is read before any other call.
            let (mutex, last_error) = unsafe { (CreateMutexW(None, false, PCWSTR(name.as_ptr())), GetLastError()) };
            let (is_first_instance, mutex) = match mutex {
                Ok(handle) => (last_error != ERROR_ALREADY_EXISTS, Some(owned(handle))),
                Err(error) if is(&error, ERROR_ACCESS_DENIED) => (false, None),
                Err(error) => return Err(describe(error)),
            };
            Ok(Self { is_first_instance, _mutex: mutex, pipe_name: wide(&format!(r"\\.\pipe\{scope}")), listener: None })
        }

        pub fn start_listening(&mut self, on_activate: Box<dyn Fn() + Send>) -> Result<(), String> {
            if self.listener.is_some() {
                return Ok(());
            }
            let stop = event().map_err(describe)?;
            let thread_stop = stop.try_clone().map_err(|error| error.kind().to_string())?;
            let pipe_name = self.pipe_name.clone();
            let (ended_sender, ended) = mpsc::channel();
            std::thread::Builder::new()
                .name("single-instance".into())
                .spawn(move || {
                    let _ended = ended_sender;
                    listen(&pipe_name, &thread_stop, on_activate.as_ref());
                })
                .map_err(|error| error.kind().to_string())?;
            self.listener = Some(Listener { stop, ended });
            Ok(())
        }

        pub fn signal_first_instance(&self) -> bool {
            signal(&self.pipe_name)
                .inspect_err(|error| tracing::warn!(code = error.code().0, "Could not reach the running instance"))
                .is_ok()
        }
    }

    impl Drop for Guard {
        fn drop(&mut self) {
            if let Some(listener) = self.listener.take() {
                // SAFETY: the event handle is open.
                let _ = unsafe { SetEvent(raw(&listener.stop)) };
                if listener.ended.recv_timeout(STOP_TIMEOUT) == Err(mpsc::RecvTimeoutError::Timeout) {
                    tracing::warn!("Single-instance listener did not stop in time");
                }
            }
        }
    }

    fn listen(pipe_name: &[u16], stop: &OwnedHandle, on_activate: &dyn Fn()) {
        // SAFETY: the event handle is open.
        let stopped = |timeout| unsafe { WaitForSingleObject(raw(stop), timeout) } == WAIT_OBJECT_0;
        while !stopped(0) {
            match receive(pipe_name, stop) {
                Ok(Some(message)) if message == ACTIVATE_MESSAGE => {
                    tracing::info!("Another instance asked this instance to activate");
                    on_activate();
                }
                // The pipe is restricted to this user, but the content is still checked.
                Ok(Some(message)) => tracing::warn!(length = message.len(), "Ignored an unexpected single-instance message"),
                Ok(None) => {}
                Err(error) => {
                    tracing::warn!(code = error.code().0, "Single-instance listener error; retrying");
                    stopped(200);
                }
            }
        }
    }

    /// One client: at most the length of the message; `None` when the listener was stopped or the client was too slow.
    fn receive(pipe_name: &[u16], stop: &OwnedHandle) -> windows::core::Result<Option<Vec<u8>>> {
        let owner = current_sid(TokenOwner)?;
        let descriptor = SecurityDescriptor::parse(&format!("O:{owner}D:P(A;;GA;;;{owner})"))?;
        let attributes = SECURITY_ATTRIBUTES {
            nLength: size_of::<SECURITY_ATTRIBUTES>() as u32,
            lpSecurityDescriptor: descriptor.0.0,
            bInheritHandle: false.into(),
        };
        // SAFETY: the name is NUL-terminated and the attributes with their descriptor outlive the call.
        let pipe = unsafe {
            CreateNamedPipeW(
                PCWSTR(pipe_name.as_ptr()),
                PIPE_ACCESS_INBOUND | FILE_FLAG_OVERLAPPED,
                PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS,
                1,
                0,
                64,
                0,
                Some(&attributes),
            )
        };
        if pipe.is_invalid() {
            return Err(Error::from_thread());
        }
        let pipe = owned(pipe);
        let ready = event()?;

        let mut overlapped = OVERLAPPED { hEvent: raw(&ready), ..Default::default() };
        // SAFETY: `overlapped` stays in place until `finish` has seen the operation end.
        let started = unsafe { ConnectNamedPipe(raw(&pipe), Some(&mut overlapped)) };
        if !started.as_ref().is_err_and(|error| is(error, ERROR_PIPE_CONNECTED))
            && finish(&pipe, &overlapped, started, stop, INFINITE)?.is_none()
        {
            return Ok(None);
        }

        let mut message = Vec::new();
        while message.len() < ACTIVATE_MESSAGE.len() {
            let mut buffer = [0u8; ACTIVATE_MESSAGE.len()];
            let wanted = buffer.len() - message.len();
            let mut overlapped = OVERLAPPED { hEvent: raw(&ready), ..Default::default() };
            // SAFETY: `buffer` and `overlapped` stay in place until `finish` has seen the operation end.
            let started = unsafe { ReadFile(raw(&pipe), Some(&mut buffer[..wanted]), None, Some(&mut overlapped)) };
            match finish(&pipe, &overlapped, started, stop, READ_TIMEOUT_MS) {
                Ok(Some(read)) if read > 0 => message.extend(&buffer[..read as usize]),
                Ok(None) => return Ok(None),
                Ok(Some(_)) | Err(_) => break, // the client closed the pipe
            }
        }
        Ok(Some(message))
    }

    /// Waits for an overlapped operation; `None` when it was cancelled by `stop` or the timeout. On return the system no longer
    /// uses the buffers of the operation.
    fn finish(
        pipe: &OwnedHandle,
        overlapped: &OVERLAPPED,
        started: windows::core::Result<()>,
        stop: &OwnedHandle,
        timeout_ms: u32,
    ) -> windows::core::Result<Option<u32>> {
        if let Err(error) = started
            && !is(&error, ERROR_IO_PENDING)
        {
            return Err(error);
        }
        let mut transferred = 0;
        // SAFETY: the handles are open and `overlapped` belongs to an operation started on `pipe`.
        unsafe {
            if WaitForMultipleObjects(&[overlapped.hEvent, raw(stop)], false, timeout_ms) != WAIT_OBJECT_0 {
                let _ = CancelIoEx(raw(pipe), Some(overlapped));
                let _ = GetOverlappedResult(raw(pipe), overlapped, &mut transferred, true);
                return Ok(None);
            }
            GetOverlappedResult(raw(pipe), overlapped, &mut transferred, true)?;
        }
        Ok(Some(transferred))
    }

    fn signal(pipe_name: &[u16]) -> windows::core::Result<()> {
        let deadline = Instant::now() + CONNECT_TIMEOUT;
        let pipe = loop {
            // SAFETY: the name is NUL-terminated. The server may only identify this process, not act for it.
            let opened = unsafe {
                CreateFileW(
                    PCWSTR(pipe_name.as_ptr()),
                    GENERIC_WRITE.0,
                    FILE_SHARE_NONE,
                    None,
                    OPEN_EXISTING,
                    SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION,
                    None,
                )
            };
            let left = deadline.saturating_duration_since(Instant::now());
            match opened {
                Ok(handle) => break owned(handle),
                Err(error) if left.is_zero() => return Err(error),
                // SAFETY: the name is NUL-terminated.
                Err(error) if is(&error, ERROR_PIPE_BUSY) => unsafe {
                    let _ = WaitNamedPipeW(PCWSTR(pipe_name.as_ptr()), (left.as_millis() as u32).max(1));
                },
                Err(error) if is(&error, ERROR_FILE_NOT_FOUND) => std::thread::sleep(left.min(Duration::from_millis(50))),
                Err(error) => return Err(error),
            }
        };
        // Another user could have created a pipe of this name first.
        if owner_of(&pipe)? != current_sid(TokenOwner)? {
            return Err(ERROR_ACCESS_DENIED.into());
        }
        let mut written = 0;
        // SAFETY: the handle is open for synchronous writing and the buffer outlives the call.
        unsafe { WriteFile(raw(&pipe), Some(ACTIVATE_MESSAGE), Some(&mut written), None) }
    }

    fn is(error: &Error, code: WIN32_ERROR) -> bool {
        error.code() == code.to_hresult()
    }

    fn describe(error: Error) -> String {
        format!("The single-instance check failed ({:#010x}).", error.code().0)
    }

    fn raw(handle: &OwnedHandle) -> HANDLE {
        HANDLE(handle.as_raw_handle())
    }

    /// `handle` must have been opened by the caller, who gives it away.
    fn owned(handle: HANDLE) -> OwnedHandle {
        // SAFETY: every caller passes a valid handle it just opened and does not use otherwise.
        unsafe { OwnedHandle::from_raw_handle(handle.0) }
    }

    /// A manual-reset event.
    fn event() -> windows::core::Result<OwnedHandle> {
        // SAFETY: no pointers are passed.
        unsafe { CreateEventW(None, true, false, PCWSTR::null()) }.map(owned)
    }

    struct SecurityDescriptor(PSECURITY_DESCRIPTOR);
    impl SecurityDescriptor {
        fn parse(sddl: &str) -> windows::core::Result<Self> {
            let sddl = wide(sddl);
            let mut descriptor = PSECURITY_DESCRIPTOR::default();
            // SAFETY: the text is NUL-terminated; the result is freed by `drop`.
            unsafe {
                ConvertStringSecurityDescriptorToSecurityDescriptorW(
                    PCWSTR(sddl.as_ptr()),
                    SDDL_REVISION_1,
                    &mut descriptor,
                    None,
                )?;
            }
            Ok(Self(descriptor))
        }
    }
    impl Drop for SecurityDescriptor {
        fn drop(&mut self) {
            // SAFETY: the system allocated the descriptor with LocalAlloc for this owner.
            unsafe { LocalFree(Some(HLOCAL(self.0.0))) };
        }
    }

    fn owner_of(handle: &OwnedHandle) -> windows::core::Result<String> {
        let mut owner = PSID::default();
        let mut descriptor = PSECURITY_DESCRIPTOR::default();
        // SAFETY: the handle is open; `owner` points into `descriptor`, which is freed after the last use.
        unsafe {
            GetSecurityInfo(
                raw(handle),
                SE_KERNEL_OBJECT,
                OWNER_SECURITY_INFORMATION,
                Some(&mut owner),
                None,
                None,
                None,
                Some(&mut descriptor),
            )
            .ok()?;
            let _descriptor = SecurityDescriptor(descriptor);
            sid_text(owner)
        }
    }

    /// The user, or the default owner of new objects, of this process.
    fn current_sid(class: TOKEN_INFORMATION_CLASS) -> windows::core::Result<String> {
        // Aligned for the structures read from it; a SID has at most 68 bytes.
        let mut buffer = [0u64; 32];
        let mut length = 0;
        // SAFETY: the buffer is large enough and aligned; the SID pointer in it is valid as long as the buffer.
        unsafe {
            let mut token = HANDLE::default();
            OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token)?;
            let token = owned(token);
            let size = size_of_val(&buffer) as u32;
            GetTokenInformation(raw(&token), class, Some(buffer.as_mut_ptr().cast()), size, &mut length)?;
            let sid = if class == TokenOwner {
                (*buffer.as_ptr().cast::<TOKEN_OWNER>()).Owner
            } else {
                (*buffer.as_ptr().cast::<TOKEN_USER>()).User.Sid
            };
            sid_text(sid)
        }
    }

    /// # Safety
    /// `sid` must point to a valid SID.
    unsafe fn sid_text(sid: PSID) -> windows::core::Result<String> {
        let mut text = PWSTR::null();
        // SAFETY: the caller guarantees `sid`; the returned text is NUL-terminated and freed once after copying.
        unsafe {
            ConvertSidToStringSidW(sid, &mut text)?;
            let result = String::from_utf16_lossy(text.as_wide());
            LocalFree(Some(HLOCAL(text.0.cast())));
            Ok(result)
        }
    }

    #[cfg(test)]
    mod tests {
        use super::*;

        #[test]
        fn the_pipe_and_the_mutex_have_the_scoped_name() {
            let name = format!("MailMonitorTest-{}", uuid::Uuid::new_v4().simple());
            let guard = Guard::acquire(&name).unwrap();
            let sid = current_sid(TokenUser).unwrap();
            assert!(sid.starts_with("S-1-"));
            assert_eq!(wide(&format!(r"\\.\pipe\{}", scoped_name(&name, &sid))), guard.pipe_name);
        }

        #[test]
        fn other_messages_are_ignored_and_the_listener_goes_on() {
            let name = format!("MailMonitorTest-{}", uuid::Uuid::new_v4().simple());
            let mut guard = Guard::acquire(&name).unwrap();
            let (sender, activated) = mpsc::channel();
            guard
                .start_listening(Box::new(move || {
                    let _ = sender.send(());
                }))
                .unwrap();
            let path = String::from_utf16(&guard.pipe_name[..guard.pipe_name.len() - 1]).unwrap();
            for message in [&b"SOMETHING"[..], b"ACT", b""] {
                // The pipe is created again after every client.
                let mut pipe = (0..100)
                    .find_map(|_| {
                        std::thread::sleep(Duration::from_millis(20));
                        std::fs::OpenOptions::new().write(true).open(&path).ok()
                    })
                    .expect("pipe");
                let _ = std::io::Write::write_all(&mut pipe, message);
            }
            assert!(guard.signal_first_instance());
            activated.recv_timeout(Duration::from_secs(10)).unwrap();
            assert!(activated.try_recv().is_err());
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn scoped_name_is_safe_user_specific_and_that_of_the_dotnet_version() {
        let scoped = scoped_name("Mail Monitor/..\\x", "S-1-5-21-1");
        assert!(scoped.chars().all(|c| c.is_ascii_alphanumeric() || c == '-'));
        assert_ne!(scoped, scoped_name("Other", "S-1-5-21-1"));
        assert_ne!(scoped, scoped_name("Mail Monitor/..\\x", "S-1-5-21-2"));
        assert_eq!(scoped, scoped_name("Mail Monitor/..\\x", "S-1-5-21-1"));
        assert_eq!("MailMonitor-4a6811bae7b647debb695390", scoped_name("MailMonitor", "S-1-5-21-1-2-3-1001"));
    }

    #[cfg(windows)]
    mod instances {
        use super::*;
        use std::{sync::mpsc, time::Duration};

        fn unique_name() -> String {
            format!("MailMonitorTest-{}", uuid::Uuid::new_v4().simple())
        }

        #[test]
        fn second_instance_is_detected_and_can_activate_the_first() {
            let name = unique_name();
            let mut first = SingleInstanceGuard::acquire(&name).unwrap();
            let mut second = SingleInstanceGuard::acquire(&name).unwrap();
            assert!(first.is_first_instance());
            assert!(!second.is_first_instance());
            assert!(second.start_listening(|| ()).is_err());

            let (sender, activated) = mpsc::channel();
            first
                .start_listening(move || {
                    let _ = sender.send(());
                })
                .unwrap();
            for _ in 0..2 {
                assert!(second.signal_first_instance());
                activated.recv_timeout(Duration::from_secs(10)).unwrap();
            }
        }

        #[test]
        fn signal_fails_when_nobody_listens() {
            assert!(!SingleInstanceGuard::acquire(&unique_name()).unwrap().signal_first_instance());
        }

        #[test]
        fn name_is_released_after_drop() {
            let name = unique_name();
            let mut first = SingleInstanceGuard::acquire(&name).unwrap();
            first.start_listening(|| ()).unwrap();
            drop(first);
            assert!(SingleInstanceGuard::acquire(&name).unwrap().is_first_instance());
        }
    }
}
