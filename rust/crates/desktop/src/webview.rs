//! The isolated view for formatted messages (ADR 0017): WebView2 as a child of the Slint window. It runs in separate sandboxed
//! processes in private mode, with scripts off, every request blocked and every host and address unreachable. Each restriction
//! holds on its own; when one cannot be applied, nothing is shown and [`WebViewEvent::Failed`] is reported.

use std::fmt::Write;

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum WebViewEvent {
    /// The user clicked a link; nothing was opened.
    Link(String),
    /// The view cannot be used any more.
    Failed,
}

/// Place in the window, in logical pixels.
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Bounds {
    pub x: f32,
    pub y: f32,
    pub width: f32,
    pub height: f32,
}

impl Bounds {
    /// Left, top, right and bottom edge in physical pixels.
    #[cfg_attr(not(windows), allow(dead_code))]
    fn edges(self, scale: f32) -> [i32; 4] {
        [self.x, self.y, self.x + self.width, self.y + self.height].map(|v| (v * scale).round() as i32)
    }
}

/// A JavaScript string literal that contains only harmless ASCII characters.
fn js_string(text: &str) -> String {
    let mut result = String::with_capacity(text.len() + 2);
    result.push('"');
    for unit in text.encode_utf16() {
        match u8::try_from(unit) {
            Ok(byte) if byte.is_ascii_alphanumeric() || b" +/=,.:;-_#()!".contains(&byte) => result.push(char::from(byte)),
            _ => {
                let _ = write!(result, "\\u{unit:04x}");
            }
        }
    }
    result.push('"');
    result
}

/// Puts a picture in the place of its placeholder. The identifiers are random for every message, so this does nothing while
/// another message is shown. The host runs it; the scripts of the page stay off.
fn place_script(id: &str, image: &str) -> String {
    let selector = js_string(&format!("[data-mm-picture=\"{id}\"]"));
    format!("(()=>{{const p=document.querySelector({selector});if(p)p.outerHTML={}}})()", js_string(image))
}

#[cfg(windows)]
mod imp {
    use super::{Bounds, WebViewEvent, place_script};
    use crate::ui;
    use slint::{Timer, TimerMode};
    use std::{
        cell::{Cell, RefCell},
        path::Path,
        rc::{Rc, Weak},
        sync::OnceLock,
        time::Duration,
    };
    use webview2_com::{
        CoreWebView2EnvironmentOptions, CreateCoreWebView2ControllerCompletedHandler,
        CreateCoreWebView2EnvironmentCompletedHandler, DOMContentLoadedEventHandler, DownloadStartingEventHandler,
        ExecuteScriptCompletedHandler, LaunchingExternalUriSchemeEventHandler, Microsoft::Web::WebView2::Win32::*,
        MoveFocusRequestedEventHandler, NavigationCompletedEventHandler, NavigationStartingEventHandler,
        NewWindowRequestedEventHandler, PermissionRequestedEventHandler, ProcessFailedEventHandler,
        WebResourceRequestedEventHandler, take_pwstr,
    };
    use windows::Win32::{
        Foundation::{HWND, LPARAM, LRESULT, WPARAM},
        UI::{
            Input::KeyboardAndMouse::SetFocus,
            Shell::{DefSubclassProc, RemoveWindowSubclass, SetWindowSubclass},
            WindowsAndMessaging::{SIZE_MINIMIZED, WM_MOVE, WM_NCDESTROY, WM_SIZE},
        },
    };
    use windows_webview::{
        Win32::Foundation::{E_FAIL, HWND as WebHwnd, RECT},
        core::{BOOL, Error, HSTRING, Interface, PCWSTR, PWSTR, Result},
    };

    /// Sends every request, including those to IP addresses and to this computer, nowhere.
    const BROWSER_ARGUMENTS: &str = "--host-resolver-rules=\"MAP * ~NOTFOUND\" --proxy-server=\"http://0.0.0.0:9\" \
        --proxy-bypass-list=\"<-loopback>\" --disable-background-networking --no-pings";
    /// Older versions lack a setting that `restrict` needs.
    const MINIMUM_VERSION: &str = "119.0.2151.40";
    const EMPTY_PAGE: &str = "<!DOCTYPE html><html><body></body></html>";
    const START_TIMEOUT: Duration = Duration::from_secs(15);

    /// Whether the WebView2 runtime is installed.
    pub fn is_available() -> bool {
        static AVAILABLE: OnceLock<bool> = OnceLock::new();
        *AVAILABLE.get_or_init(|| {
            let mut version = PWSTR::null();
            // SAFETY: the result is a string that `take_pwstr` frees.
            unsafe { GetAvailableCoreWebView2BrowserVersionString(PCWSTR::null(), &mut version) }.is_ok()
                && !take_pwstr(version).is_empty()
        })
    }

    struct Browser {
        controller: ICoreWebView2Controller,
        core: ICoreWebView2,
    }

    struct Inner {
        me: Weak<Inner>,
        parent: isize,
        scale: Box<dyn Fn() -> f32>,
        events: Box<dyn Fn(WebViewEvent)>,
        browser: RefCell<Option<Browser>>,
        bounds: Cell<Bounds>,
        visible: Cell<bool>,
        minimized: Cell<bool>,
        page_loaded: Cell<bool>,
        /// Of the page shown last.
        navigation: Cell<u64>,
        failed: Cell<bool>,
        html: RefCell<String>,
        /// Placeholder id and element of the pictures loaded so far.
        pictures: RefCell<Vec<(String, String)>>,
        start: Timer,
        subclass: Cell<usize>,
    }

    /// Closes the browser and its processes when dropped.
    pub struct WebView(Rc<Inner>);

    impl WebView {
        /// `parent` is a window of this thread. Events arrive after the browser's own callback has returned.
        pub fn new(
            parent: isize,
            folder: &Path,
            scale: impl Fn() -> f32 + 'static,
            events: impl Fn(WebViewEvent) + 'static,
        ) -> Self {
            let inner = Rc::new_cyclic(|me| Inner {
                me: me.clone(),
                parent,
                scale: Box::new(scale),
                events: Box::new(events),
                browser: RefCell::default(),
                bounds: Cell::default(),
                visible: Cell::new(false),
                minimized: Cell::new(false),
                page_loaded: Cell::new(false),
                navigation: Cell::new(0),
                failed: Cell::new(false),
                html: RefCell::new(EMPTY_PAGE.to_owned()),
                pictures: RefCell::default(),
                start: Timer::default(),
                subclass: Cell::new(0),
            });
            let me = inner.me.clone();
            inner.start.start(TimerMode::SingleShot, START_TIMEOUT, move || {
                if let Some(me) = me.upgrade() {
                    me.fail("The start took too long");
                }
            });
            inner.watch_parent();
            if let Err(error) = inner.create_environment(folder) {
                inner.fail(error);
            }
            Self(inner)
        }

        /// Shows a page of the sanitizer; an empty page for `None`.
        pub fn show(&self, html: Option<&str>) {
            *self.0.html.borrow_mut() = html.unwrap_or(EMPTY_PAGE).to_owned();
            self.0.pictures.borrow_mut().clear();
            self.0.render();
        }

        pub fn add_picture(&self, id: &str, image: String) {
            self.0.pictures.borrow_mut().push((id.to_owned(), image));
            if self.0.page_loaded.get() {
                self.0.place_pictures(true);
            }
        }

        pub fn set_bounds(&self, bounds: Bounds) {
            if self.0.bounds.replace(bounds) != bounds {
                self.0.arrange();
            }
        }

        pub fn set_visible(&self, visible: bool) {
            if self.0.visible.replace(visible) != visible {
                self.0.arrange();
            }
        }
    }

    impl Drop for WebView {
        fn drop(&mut self) {
            self.0.close();
        }
    }

    /// Reads a string property of an event.
    fn text(read: impl FnOnce(*mut PWSTR) -> Result<()>) -> Result<String> {
        let mut value = PWSTR::null();
        read(&mut value)?;
        Ok(take_pwstr(value))
    }

    fn flag(read: impl FnOnce(*mut BOOL) -> Result<()>) -> Result<bool> {
        let mut value = BOOL::default();
        read(&mut value)?;
        Ok(value.as_bool())
    }

    fn number(read: impl FnOnce(*mut u64) -> Result<()>) -> Result<u64> {
        let mut value = 0;
        read(&mut value)?;
        Ok(value)
    }

    impl Inner {
        fn create_environment(&self, folder: &Path) -> Result<()> {
            let options = CoreWebView2EnvironmentOptions::default();
            // SAFETY: nobody else has the options yet.
            unsafe {
                options.set_additional_browser_arguments(BROWSER_ARGUMENTS.to_owned());
                options.set_target_compatible_browser_version(MINIMUM_VERSION.to_owned());
            }
            let options = ICoreWebView2EnvironmentOptions::from(options);
            let me = self.me.clone();
            let handler = CreateCoreWebView2EnvironmentCompletedHandler::create(Box::new(move |result, environment| {
                if let Some(me) = me.upgrade().filter(|m| !m.failed.get())
                    && let Err(error) = result.and_then(|()| me.create_controller(environment.ok_or(E_FAIL)?))
                {
                    me.fail(error);
                }
                Ok(())
            }));
            // SAFETY: called on the UI thread, which runs a message loop; all arguments live for the call.
            unsafe { CreateCoreWebView2EnvironmentWithOptions(PCWSTR::null(), &HSTRING::from(folder), &options, &handler) }
        }

        fn create_controller(&self, environment: ICoreWebView2Environment) -> Result<()> {
            let me = self.me.clone();
            let creator = environment.cast::<ICoreWebView2Environment10>()?;
            let handler = CreateCoreWebView2ControllerCompletedHandler::create(Box::new(move |result, controller| {
                let Some(me) = me.upgrade().filter(|m| !m.failed.get()) else {
                    if let Some(controller) = controller {
                        // SAFETY: a controller of this thread that nobody uses.
                        unsafe { controller.Close() }?;
                    }
                    return Ok(());
                };
                if let Err(error) = result.and_then(|()| me.start(&environment, controller.ok_or(E_FAIL)?)) {
                    me.fail(error);
                }
                Ok(())
            }));
            // SAFETY: COM calls on the thread that created the environment; the parent is a live window of this thread.
            unsafe {
                let options = creator.CreateCoreWebView2ControllerOptions()?;
                options.SetIsInPrivateModeEnabled(true)?;
                creator.CreateCoreWebView2ControllerWithOptions(WebHwnd(self.parent as _), &options, &handler)
            }
        }

        fn start(&self, environment: &ICoreWebView2Environment, controller: ICoreWebView2Controller) -> Result<()> {
            // SAFETY: a COM call on the thread of the controller.
            let core = unsafe { controller.CoreWebView2() }?;
            // Stored first, so that a failure closes it.
            *self.browser.borrow_mut() = Some(Browser { controller: controller.clone(), core: core.clone() });
            self.restrict(environment, &controller, &core)?;
            self.start.stop();
            self.arrange();
            self.render();
            Ok(())
        }

        fn restrict(
            &self,
            environment: &ICoreWebView2Environment,
            controller: &ICoreWebView2Controller,
            core: &ICoreWebView2,
        ) -> Result<()> {
            // SAFETY: COM calls on the thread of the controller; the pointers for results and tokens are valid for each call.
            unsafe {
                controller.SetIsVisible(false)?;
                controller.cast::<ICoreWebView2Controller4>()?.SetAllowExternalDrop(false)?;
                let settings = core.Settings()?;
                settings.SetIsScriptEnabled(false)?;
                settings.SetIsWebMessageEnabled(false)?;
                settings.SetAreDefaultScriptDialogsEnabled(false)?;
                settings.SetIsStatusBarEnabled(false)?;
                settings.SetAreDevToolsEnabled(false)?;
                settings.SetAreDefaultContextMenusEnabled(false)?;
                settings.SetAreHostObjectsAllowed(false)?;
                settings.SetIsBuiltInErrorPageEnabled(false)?;
                settings.cast::<ICoreWebView2Settings3>()?.SetAreBrowserAcceleratorKeysEnabled(false)?;
                let forms = settings.cast::<ICoreWebView2Settings4>()?;
                forms.SetIsGeneralAutofillEnabled(false)?;
                forms.SetIsPasswordAutosaveEnabled(false)?;
                // SmartScreen would ask a service about addresses; nothing is ever navigated to.
                settings.cast::<ICoreWebView2Settings8>()?.SetIsReputationCheckingRequired(false)?;
                if flag(|v| settings.IsScriptEnabled(v))? {
                    return Err(Error::new(E_FAIL, "Scripts could not be turned off"));
                }

                let mut token = 0;
                let me = self.me.clone();
                core.add_NavigationStarting(
                    &NavigationStartingEventHandler::create(Box::new(move |_, args| {
                        let Some(args) = args else { return Ok(()) };
                        let address = text(|v| args.Uri(v)).unwrap_or_default();
                        let by_user = flag(|v| args.IsUserInitiated(v)).unwrap_or(true);
                        // The sanitizer writes no such addresses into links, so this is only a page shown by `render`.
                        if !by_user && (address.starts_with("data:") || address == "about:blank") {
                            if let Some(me) = me.upgrade() {
                                me.navigation.set(number(|v| args.NavigationId(v))?);
                                me.page_loaded.set(false);
                            }
                            return Ok(());
                        }
                        args.SetCancel(true)?;
                        if by_user && let Some(me) = me.upgrade() {
                            me.raise(WebViewEvent::Link(address));
                        }
                        Ok(())
                    })),
                    &mut token,
                )?;
                core.add_FrameNavigationStarting(
                    &NavigationStartingEventHandler::create(Box::new(|_, args| args.map_or(Ok(()), |a| a.SetCancel(true)))),
                    &mut token,
                )?;
                let me = self.me.clone();
                core.add_NewWindowRequested(
                    &NewWindowRequestedEventHandler::create(Box::new(move |_, args| {
                        let Some(args) = args else { return Ok(()) };
                        args.SetHandled(true)?;
                        if flag(|v| args.IsUserInitiated(v))?
                            && let Some(me) = me.upgrade()
                        {
                            me.raise(WebViewEvent::Link(text(|v| args.Uri(v))?));
                        }
                        Ok(())
                    })),
                    &mut token,
                )?;
                core.add_PermissionRequested(
                    &PermissionRequestedEventHandler::create(Box::new(|_, args| {
                        args.map_or(Ok(()), |a| a.SetState(COREWEBVIEW2_PERMISSION_STATE_DENY))
                    })),
                    &mut token,
                )?;
                core.cast::<ICoreWebView2_4>()?.add_DownloadStarting(
                    &DownloadStartingEventHandler::create(Box::new(|_, args| {
                        let Some(args) = args else { return Ok(()) };
                        args.SetCancel(true)?;
                        args.SetHandled(true)
                    })),
                    &mut token,
                )?;
                core.cast::<ICoreWebView2_18>()?.add_LaunchingExternalUriScheme(
                    &LaunchingExternalUriSchemeEventHandler::create(Box::new(|_, args| {
                        args.map_or(Ok(()), |a| a.SetCancel(true))
                    })),
                    &mut token,
                )?;
                core.cast::<ICoreWebView2_22>()?.AddWebResourceRequestedFilterWithRequestSourceKinds(
                    &HSTRING::from("*"),
                    COREWEBVIEW2_WEB_RESOURCE_CONTEXT_ALL,
                    COREWEBVIEW2_WEB_RESOURCE_REQUEST_SOURCE_KINDS_ALL,
                )?;
                let (me, responses) = (self.me.clone(), environment.clone());
                core.add_WebResourceRequested(
                    &WebResourceRequestedEventHandler::create(Box::new(move |_, args| {
                        let block = || -> Result<()> {
                            let args = args.ok_or(E_FAIL)?;
                            // Pages and pictures handed over by this program carry their content in the address.
                            if text(|v| args.Request()?.Uri(v))?.starts_with("data:") {
                                return Ok(());
                            }
                            let refusal =
                                responses.CreateWebResourceResponse(None, 403, &HSTRING::from("Blocked"), &HSTRING::new())?;
                            args.SetResponse(&refusal)
                        };
                        if let (Err(error), Some(me)) = (block(), me.upgrade()) {
                            me.fail(error);
                        }
                        Ok(())
                    })),
                    &mut token,
                )?;
                let me = self.me.clone();
                // Not the end of loading: a page that refers to something blocked may never reach it.
                core.cast::<ICoreWebView2_2>()?.add_DOMContentLoaded(
                    &DOMContentLoadedEventHandler::create(Box::new(move |_, args| {
                        let (Some(args), Some(me)) = (args, me.upgrade()) else { return Ok(()) };
                        // A page that was replaced meanwhile does not count.
                        if number(|v| args.NavigationId(v))? == me.navigation.get() {
                            me.page_loaded.set(true);
                            me.arrange();
                            me.place_pictures(false);
                        }
                        Ok(())
                    })),
                    &mut token,
                )?;
                let me = self.me.clone();
                core.add_NavigationCompleted(
                    &NavigationCompletedEventHandler::create(Box::new(move |_, args| {
                        let (Some(args), Some(me)) = (args, me.upgrade()) else { return Ok(()) };
                        if number(|v| args.NavigationId(v))? == me.navigation.get()
                            && !me.page_loaded.get()
                            && !flag(|v| args.IsSuccess(v))?
                        {
                            let mut status = COREWEBVIEW2_WEB_ERROR_STATUS::default();
                            args.WebErrorStatus(&mut status)?;
                            // The next page replaced this one before it was there.
                            if matches!(
                                status,
                                COREWEBVIEW2_WEB_ERROR_STATUS_CONNECTION_ABORTED
                                    | COREWEBVIEW2_WEB_ERROR_STATUS_OPERATION_CANCELED
                            ) {
                                return Ok(());
                            }
                            me.fail("The page could not be shown");
                        }
                        Ok(())
                    })),
                    &mut token,
                )?;
                let me = self.me.clone();
                core.add_ProcessFailed(
                    &ProcessFailedEventHandler::create(Box::new(move |_, _| {
                        if let Some(me) = me.upgrade() {
                            me.fail("A process of the component ended");
                        }
                        Ok(())
                    })),
                    &mut token,
                )?;
                // The Tab key leaves the page at its end instead of starting again.
                let parent = self.parent;
                controller.add_MoveFocusRequested(
                    &MoveFocusRequestedEventHandler::create(Box::new(move |_, args| {
                        let _ = SetFocus(Some(HWND(parent as _)));
                        args.map_or(Ok(()), |a| a.SetHandled(true))
                    })),
                    &mut token,
                )
            }
        }

        fn controller(&self) -> Option<ICoreWebView2Controller> {
            self.browser.borrow().as_ref().map(|b| b.controller.clone())
        }
        fn core(&self) -> Option<ICoreWebView2> {
            self.browser.borrow().as_ref().filter(|_| !self.failed.get()).map(|b| b.core.clone())
        }

        fn arrange(&self) {
            let Some(controller) = self.controller().filter(|_| !self.failed.get()) else { return };
            let [left, top, right, bottom] = self.bounds.get().edges((self.scale)());
            let visible = self.visible.get() && self.page_loaded.get() && !self.minimized.get() && right > left && bottom > top;
            // SAFETY: COM calls on the thread of the controller.
            let result = unsafe {
                controller
                    .SetBounds(RECT { left, top, right: right.max(left), bottom: bottom.max(top) })
                    .and_then(|()| controller.SetIsVisible(visible))
            };
            if let Err(error) = result {
                self.fail(error);
            }
        }

        fn render(&self) {
            let Some(core) = self.core() else { return };
            // Hidden until the new page is there.
            self.page_loaded.set(false);
            self.arrange();
            let page = HSTRING::from(self.html.borrow().as_str());
            // SAFETY: a COM call on the thread of the controller; the text lives for the call.
            if let Err(error) = unsafe { core.NavigateToString(&page) } {
                self.fail(error);
            }
        }

        fn place_pictures(&self, only_last: bool) {
            let Some(core) = self.core() else { return };
            let pictures = self.pictures.borrow();
            let skip = if only_last { pictures.len().saturating_sub(1) } else { 0 };
            for (id, image) in &pictures[skip..] {
                let script = HSTRING::from(place_script(id, image));
                let done = ExecuteScriptCompletedHandler::create(Box::new(|_, _| Ok(())));
                // SAFETY: a COM call on the thread of the controller; the text lives for the call.
                if unsafe { core.ExecuteScript(&script, &done) }.is_err() {
                    // The placeholder stays.
                    tracing::debug!("A picture could not be placed");
                }
            }
        }

        /// Outside the callback of the browser: a dialog must not run inside it.
        fn raise(&self, event: WebViewEvent) {
            let me = self.me.clone();
            ui::later(move || {
                if let Some(me) = me.upgrade() {
                    (me.events)(event);
                }
            });
        }

        fn fail(&self, reason: impl std::fmt::Display) {
            if !self.failed.replace(true) {
                tracing::warn!(%reason, "The formatted view cannot be used");
                self.start.stop();
                // Later: this can be a callback of the controller.
                let me = self.me.clone();
                ui::later(move || {
                    if let Some(me) = me.upgrade() {
                        me.close();
                        (me.events)(WebViewEvent::Failed);
                    }
                });
            }
        }

        fn close(&self) {
            self.failed.set(true);
            self.start.stop();
            self.unwatch_parent();
            let browser = self.browser.borrow_mut().take();
            if let Some(browser) = browser {
                // SAFETY: a COM call on the thread of the controller. It also works after the parent window was destroyed.
                if let Err(error) = unsafe { browser.controller.Close() } {
                    tracing::warn!(%error, "The formatted view could not be closed");
                }
            }
        }

        /// The browser wants to know when its window moves, and needs no memory while the window is minimized.
        fn watch_parent(&self) {
            let data = Box::into_raw(Box::new(self.me.clone())) as usize;
            // The address is also the id, so that two views of one window never meet.
            // SAFETY: a window of this thread. The box is freed by WM_NCDESTROY or `unwatch_parent`, whichever comes first.
            if unsafe { SetWindowSubclass(HWND(self.parent as _), Some(parent_procedure), data, data) }.as_bool() {
                self.subclass.set(data);
            } else {
                // SAFETY: the subclass was not installed, so nobody else has the pointer.
                drop(unsafe { Box::from_raw(data as *mut Weak<Inner>) });
            }
        }

        fn unwatch_parent(&self) {
            let (window, data) = (HWND(self.parent as _), self.subclass.take());
            // SAFETY: the box is freed only by whoever removes the subclass; `data` is 0 when WM_NCDESTROY has done it.
            unsafe {
                if data != 0 && RemoveWindowSubclass(window, Some(parent_procedure), data).as_bool() {
                    drop(Box::from_raw(data as *mut Weak<Inner>));
                }
            }
        }

        fn parent_moved(&self) {
            if let Some(controller) = self.controller() {
                // SAFETY: a COM call on the thread of the controller.
                let _ = unsafe { controller.NotifyParentWindowPositionChanged() };
            }
        }
    }

    /// SAFETY: called by Windows on the thread of the window with the pointer passed to `SetWindowSubclass`.
    unsafe extern "system" fn parent_procedure(
        window: HWND,
        message: u32,
        w: WPARAM,
        l: LPARAM,
        id: usize,
        data: usize,
    ) -> LRESULT {
        // SAFETY: the box lives while the subclass is installed; the clone keeps nothing alive.
        let me = unsafe { (*(data as *const Weak<Inner>)).clone() };
        match message {
            WM_NCDESTROY => {
                // SAFETY: the subclass is removed first, so this is the last use of the pointer.
                unsafe {
                    let _ = RemoveWindowSubclass(window, Some(parent_procedure), id);
                    drop(Box::from_raw(data as *mut Weak<Inner>));
                }
                if let Some(me) = me.upgrade() {
                    me.subclass.set(0);
                }
            }
            WM_MOVE => {
                if let Some(me) = me.upgrade() {
                    me.parent_moved();
                }
            }
            WM_SIZE => {
                if let Some(me) = me.upgrade() {
                    me.minimized.set(w.0 == SIZE_MINIMIZED as usize);
                }
                // Later: the scale factor can change together with the size.
                ui::later(move || {
                    if let Some(me) = me.upgrade() {
                        me.arrange();
                    }
                });
            }
            _ => {}
        }
        // SAFETY: passes the unchanged message on.
        unsafe { DefSubclassProc(window, message, w, l) }
    }
}

#[cfg(not(windows))]
mod imp {
    use super::{Bounds, WebViewEvent};
    use std::path::Path;

    pub fn is_available() -> bool {
        false
    }

    pub struct WebView;

    impl WebView {
        pub fn new(
            _parent: isize,
            _folder: &Path,
            _scale: impl Fn() -> f32 + 'static,
            _events: impl Fn(WebViewEvent) + 'static,
        ) -> Self {
            Self
        }
        pub fn show(&self, _html: Option<&str>) {}
        pub fn add_picture(&self, _id: &str, _image: String) {}
        pub fn set_bounds(&self, _bounds: Bounds) {}
        pub fn set_visible(&self, _visible: bool) {}
    }
}

pub use imp::*;

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn script_text_cannot_leave_its_literal() {
        assert_eq!(js_string("aZ0+/="), "\"aZ0+/=\"");
        assert_eq!(
            js_string("\"\\</script>\n\u{2028}ž😀"),
            "\"\\u0022\\u005c\\u003c/script\\u003e\\u000a\\u2028\\u017e\\ud83d\\ude00\""
        );
        let script = place_script("1\"];alert(1)//", "<img alt=\"x\">");
        assert_eq!(script.matches('"').count(), 4, "{script}");
    }

    #[test]
    fn the_place_follows_the_scale_factor() {
        let bounds = Bounds { x: 10.0, y: 20.5, width: 100.0, height: 50.0 };
        assert_eq!(bounds.edges(1.0), [10, 21, 110, 71]);
        assert_eq!(bounds.edges(1.5), [15, 31, 165, 106]);
    }
}
