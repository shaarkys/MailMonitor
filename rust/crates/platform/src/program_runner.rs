//! Runs a program in the background that the user chose, at the moment only the tunnel for agents (ADR 0024).
use mailmonitor_core::agents::{ProgramError, ProgramRunner, RunningProgram};
use sha2::{Digest, Sha256};
use std::{
    fs::File,
    io::{self, Read},
    path::{Path, PathBuf},
    process::{Child, Command, Stdio},
};

/// Started by the tunnel program from its own folder.
const HELPERS: &[&str] = if cfg!(windows) { &["cloudflared.exe"] } else { &["cloudflared"] };
/// Variables of the user that the program may see. Others could change what it does or contain secrets.
const PASSED_ON: &[&str] = &[
    "SystemRoot",
    "SystemDrive",
    "windir",
    "TEMP",
    "TMP",
    "USERPROFILE",
    "HOME",
    "APPDATA",
    "LOCALAPPDATA",
    "ProgramData",
    "HTTP_PROXY",
    "HTTPS_PROXY",
    "NO_PROXY",
];

#[derive(Default)]
pub struct SystemProgramRunner;

fn missing(error: io::Error) -> ProgramError {
    tracing::warn!(kind = ?error.kind(), "a chosen program cannot be read");
    if error.kind() == io::ErrorKind::NotFound { ProgramError::Missing } else { ProgramError::Failed }
}

/// While the file is open, nobody can change, replace or delete it.
fn open(path: &Path) -> io::Result<File> {
    let mut options = File::options();
    options.read(true);
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        const FILE_SHARE_READ: u32 = 1;
        options.share_mode(FILE_SHARE_READ);
    }
    options.open(path)
}

/// The fingerprint, and the open files, which stay open while the program runs: it may start the other one later.
fn inspect(program: &Path) -> Result<(String, Vec<File>), ProgramError> {
    if !crate::external_launcher::is_program(program) || program.to_string_lossy().starts_with(r"\\") {
        return Err(ProgramError::Missing);
    }
    let helpers = HELPERS.iter().map(|name| program.with_file_name(name)).filter(|p| p != program && p.exists());
    let paths: Vec<PathBuf> = std::iter::once(program.to_owned()).chain(helpers).collect();
    let mut all = Sha256::new();
    let mut files = vec![];
    for path in paths {
        let mut file = open(&path).map_err(missing)?;
        let mut hash = Sha256::new();
        let mut buffer = vec![0; 256 * 1024];
        loop {
            match file.read(&mut buffer).map_err(missing)? {
                0 => break,
                count => hash.update(&buffer[..count]),
            }
        }
        all.update(hash.finalize());
        files.push(file);
    }
    Ok((all.finalize().iter().map(|b| format!("{b:02x}")).collect(), files))
}

impl ProgramRunner for SystemProgramRunner {
    fn fingerprint(&self, program: &Path) -> Result<String, ProgramError> {
        inspect(program).map(|(fingerprint, _)| fingerprint)
    }

    fn start(
        &self,
        program: &Path,
        fingerprint: &str,
        arguments: &[String],
        variables: &[(&str, &str)],
    ) -> Result<Box<dyn RunningProgram>, ProgramError> {
        let (current, files) = inspect(program)?;
        if current != fingerprint {
            return Err(ProgramError::Changed);
        }
        let mut command = Command::new(program);
        command.args(arguments).env_clear().stdin(Stdio::null()).stdout(Stdio::null()).stderr(Stdio::null());
        command.envs(PASSED_ON.iter().filter_map(|name| Some((name, std::env::var_os(name)?))));
        command.envs(variables.iter().copied());
        if let Some(folder) = program.parent() {
            command.current_dir(folder);
        }
        match contained::start(command, files) {
            Ok(running) => Ok(Box::new(running)),
            Err(error) => {
                tracing::error!(%error, "a chosen program could not be started");
                Err(ProgramError::Failed)
            }
        }
    }
}

#[cfg(not(windows))]
mod contained {
    use super::*;

    pub struct Running(Child, #[allow(dead_code)] Vec<File>);

    pub fn start(mut command: Command, files: Vec<File>) -> io::Result<Running> {
        Ok(Running(command.spawn()?, files))
    }

    impl RunningProgram for Running {
        fn is_running(&mut self) -> bool {
            matches!(self.0.try_wait(), Ok(None))
        }
    }

    impl Drop for Running {
        fn drop(&mut self) {
            let _ = self.0.kill();
            let _ = self.0.wait();
        }
    }
}

#[cfg(windows)]
mod contained {
    use super::*;
    use std::os::windows::{
        io::{AsRawHandle, FromRawHandle, OwnedHandle},
        process::CommandExt,
    };
    use windows::Win32::{
        Foundation::HANDLE,
        System::{
            Diagnostics::ToolHelp::{CreateToolhelp32Snapshot, TH32CS_SNAPTHREAD, THREADENTRY32, Thread32First, Thread32Next},
            JobObjects::{
                AssignProcessToJobObject, CreateJobObjectW, JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
                JOBOBJECT_EXTENDED_LIMIT_INFORMATION, JobObjectExtendedLimitInformation, SetInformationJobObject,
            },
            Threading::{CREATE_NO_WINDOW, CREATE_SUSPENDED, OpenThread, ResumeThread, THREAD_SUSPEND_RESUME},
        },
    };

    /// Windows ends every process of the job when its only handle is closed, however the application ends.
    pub struct Running {
        child: Child,
        _job: OwnedHandle,
        _files: Vec<File>,
    }

    fn handle(owner: &impl AsRawHandle) -> HANDLE {
        HANDLE(owner.as_raw_handle())
    }

    fn create_job() -> io::Result<OwnedHandle> {
        // SAFETY: no pointers are passed; the new handle is owned from here on.
        let job = unsafe { OwnedHandle::from_raw_handle(CreateJobObjectW(None, None)?.0) };
        let mut limits = JOBOBJECT_EXTENDED_LIMIT_INFORMATION::default();
        limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        // SAFETY: the pointer and the size describe `limits`, which outlives the call.
        unsafe {
            SetInformationJobObject(
                handle(&job),
                JobObjectExtendedLimitInformation,
                (&raw const limits).cast(),
                size_of_val(&limits) as u32,
            )?;
        }
        Ok(job)
    }

    /// Lets the only thread of a process run that was created suspended.
    fn resume(process: u32) -> io::Result<()> {
        // SAFETY: no pointers are passed; the new handle is owned from here on.
        let threads = unsafe { OwnedHandle::from_raw_handle(CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0)?.0) };
        let mut entry = THREADENTRY32 { dwSize: size_of::<THREADENTRY32>() as u32, ..Default::default() };
        // SAFETY: `entry` has the size it states and outlives the calls.
        let mut found = unsafe { Thread32First(handle(&threads), &mut entry) };
        while found.is_ok() {
            if entry.th32OwnerProcessID == process {
                // SAFETY: no pointers are passed; the new handle is owned from here on.
                let thread =
                    unsafe { OwnedHandle::from_raw_handle(OpenThread(THREAD_SUSPEND_RESUME, false, entry.th32ThreadID)?.0) };
                // SAFETY: the handle is open and allows resuming.
                return if unsafe { ResumeThread(handle(&thread)) } == u32::MAX {
                    Err(io::Error::last_os_error())
                } else {
                    Ok(())
                };
            }
            // SAFETY: as above.
            found = unsafe { Thread32Next(handle(&threads), &mut entry) };
        }
        Err(io::ErrorKind::NotFound.into())
    }

    /// Suspended until it belongs to the job, so that nothing it starts can escape.
    pub fn start(mut command: Command, files: Vec<File>) -> io::Result<Running> {
        let job = create_job()?;
        let mut child = command.creation_flags(CREATE_NO_WINDOW.0 | CREATE_SUSPENDED.0).spawn()?;
        // SAFETY: both handles are open.
        let assigned = unsafe { AssignProcessToJobObject(handle(&job), handle(&child)) }.map_err(io::Error::from);
        if let Err(error) = assigned.and_then(|()| resume(child.id())) {
            let _ = child.kill();
            return Err(error);
        }
        Ok(Running { child, _job: job, _files: files })
    }

    impl RunningProgram for Running {
        fn is_running(&mut self) -> bool {
            matches!(self.child.try_wait(), Ok(None))
        }
    }
}

#[cfg(all(test, windows))]
mod tests {
    use super::*;
    use std::time::{Duration, Instant};

    /// A copy of a program of Windows in a folder of its own.
    struct Copy(PathBuf);
    impl Copy {
        fn new(name: &str) -> Self {
            let folder = std::env::temp_dir().join(format!("mailmonitor-test-{}", uuid::Uuid::new_v4()));
            std::fs::create_dir(&folder).unwrap();
            let system = PathBuf::from(std::env::var_os("SystemRoot").unwrap()).join("System32");
            std::fs::copy(system.join(name), folder.join(name)).unwrap();
            Self(folder.join(name))
        }
    }
    impl Drop for Copy {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(self.0.parent().unwrap());
        }
    }

    fn until(mut done: impl FnMut() -> bool) -> bool {
        let start = Instant::now();
        while start.elapsed() < Duration::from_secs(10) {
            if done() {
                return true;
            }
            std::thread::sleep(Duration::from_millis(50));
        }
        false
    }

    #[test]
    fn a_program_gets_only_its_variables_and_ends_with_everything_it_started() {
        let program = Copy::new("cmd.exe");
        let runner = SystemProgramRunner;
        let print = runner.fingerprint(&program.0).unwrap();
        let folder = program.0.parent().unwrap();
        let script = "set > seen.txt & %SystemRoot%\\System32\\ping.exe -n 60 127.0.0.1 > ping.txt";
        let arguments = ["/d", "/c", script].map(str::to_owned);
        let mut running = runner.start(&program.0, &print, &arguments, &[("TEST_SECRET", "a b")]).unwrap();
        // The second program has begun to write.
        assert!(until(|| std::fs::metadata(folder.join("ping.txt")).is_ok_and(|m| m.len() > 0)));
        assert!(running.is_running());
        assert!(std::fs::write(&program.0, "other").is_err(), "nobody replaces it while it runs");
        let seen = std::fs::read_to_string(folder.join("seen.txt")).unwrap();
        assert!(seen.contains("TEST_SECRET=a b") && seen.contains("SystemRoot="), "{seen}");
        assert!(!seen.contains("CARGO"), "variables of the application are not passed on");
        drop(running);
        // Only a program that ended releases its file.
        assert!(until(|| std::fs::remove_file(folder.join("ping.txt")).is_ok()));
    }

    #[test]
    fn a_changed_or_missing_program_is_not_started() {
        let program = Copy::new("where.exe");
        let runner = SystemProgramRunner;
        let print = runner.fingerprint(&program.0).unwrap();
        let start = |print: &str| runner.start(&program.0, print, &[], &[]).err();
        assert_eq!(start(&print), None);
        assert!(until(|| std::fs::write(program.0.with_file_name("cloudflared.exe"), "new").is_ok()));
        assert_eq!(start(&print), Some(ProgramError::Changed), "a program it starts was added");
        std::fs::remove_file(program.0.with_file_name("cloudflared.exe")).unwrap();
        assert_eq!(start(&print), None);
        assert_eq!(start("other"), Some(ProgramError::Changed));
        for missing in [r"C:\no such folder\x.exe", "where.exe", r"\\server\share\x.exe"] {
            assert_eq!(runner.fingerprint(Path::new(missing)), Err(ProgramError::Missing), "{missing}");
        }
    }
}
