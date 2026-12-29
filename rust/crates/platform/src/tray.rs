//! The icon in the notification area. Create, update and drop it on the main thread, which must run the message loop.
#[cfg(not(windows))]
use crate::tray_indicator::TrayState;

/// An entry of the context menu. In `text`, `&` marks the access key and `&&` is a plain ampersand.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum TrayMenuEntry {
    Item { id: &'static str, text: String, enabled: bool },
    Separator,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum TrayEvent {
    /// Left button released on the icon. A double-click sends it twice; [`TrayClickToggle`](crate::tray_click::TrayClickToggle)
    /// ignores the second one.
    Click,
    DoubleClick,
    /// The `id` of the chosen menu entry.
    Menu(String),
}

#[cfg(windows)]
pub use native::Tray;

#[cfg(windows)]
mod native {
    use super::{TrayEvent, TrayMenuEntry};
    use crate::{
        app_icon::{IconVariant, render_rgba},
        tray_indicator::{TrayIconKey, TrayState},
    };
    use std::sync::{Arc, Mutex, Once, PoisonError};
    use tray_icon::{
        Icon, MouseButton, MouseButtonState, TrayIcon, TrayIconBuilder, TrayIconEvent,
        menu::{Menu, MenuEvent, MenuItem, PredefinedMenuItem},
    };
    use windows::{
        Win32::UI::{
            HiDpi::{GetDpiForSystem, GetDpiForWindow, GetSystemMetricsForDpi},
            WindowsAndMessaging::{FindWindowW, SM_CXSMICON},
        },
        core::{PCWSTR, w},
    };

    type Handler = Arc<dyn Fn(TrayEvent) + Send + Sync>;

    /// The library has one event handler per process, set once; it forwards to the current tray icon.
    static HANDLER: Mutex<Option<Handler>> = Mutex::new(None);
    static FORWARD: Once = Once::new();

    fn set_handler(handler: Option<Handler>) {
        *HANDLER.lock().unwrap_or_else(PoisonError::into_inner) = handler;
    }

    fn forward(event: TrayEvent) {
        // The lock is not held during the call: the handler may drop the tray.
        let handler = HANDLER.lock().unwrap_or_else(PoisonError::into_inner).clone();
        if let Some(handler) = handler {
            handler(event);
        }
    }

    /// The icon is removed when this is dropped. The library adds it again when Explorer restarts.
    pub struct Tray {
        icon: TrayIcon,
        items: Vec<MenuItem>,
        shown_icon: Option<TrayIconKey>,
        shown_tool_tip: Option<String>,
    }

    impl Tray {
        /// `on_event` runs on the main thread inside the message loop: post to the event loop instead of working there.
        pub fn new(
            state: &TrayState,
            menu: &[TrayMenuEntry],
            on_event: impl Fn(TrayEvent) + Send + Sync + 'static,
        ) -> Result<Self, String> {
            FORWARD.call_once(|| {
                TrayIconEvent::set_event_handler(Some(|event| match event {
                    TrayIconEvent::Click { button: MouseButton::Left, button_state: MouseButtonState::Up, .. } => {
                        forward(TrayEvent::Click);
                    }
                    TrayIconEvent::DoubleClick { button: MouseButton::Left, .. } => forward(TrayEvent::DoubleClick),
                    _ => {}
                }));
                MenuEvent::set_event_handler(Some(Arc::new(|event: MenuEvent| forward(TrayEvent::Menu(event.id.0)))));
            });

            let native_menu = Menu::new();
            let mut items = Vec::new();
            for entry in menu {
                match entry {
                    TrayMenuEntry::Item { id, text, enabled } => {
                        let item = MenuItem::with_id(*id, text, *enabled, None);
                        native_menu.append(&item).map_err(|error| error.to_string())?;
                        items.push(item);
                    }
                    TrayMenuEntry::Separator => {
                        native_menu.append(&PredefinedMenuItem::separator()).map_err(|error| error.to_string())?;
                    }
                }
            }

            let key = state.icon_key(icon_pixel_size());
            let icon = TrayIconBuilder::new()
                .with_icon(draw(state, key.pixel_size)?)
                .with_tooltip(&state.tool_tip)
                .with_menu(Box::new(native_menu))
                .with_menu_on_left_click(false)
                .build()
                .map_err(|error| error.to_string())?;
            set_handler(Some(Arc::new(on_event)));
            Ok(Self { icon, items, shown_icon: Some(key), shown_tool_tip: Some(state.tool_tip.clone()) })
        }

        /// Shows `state`. The icon is drawn again only when the shown number, its colour, the paused state or the size changed,
        /// so this can be called after every refresh; call it also when the display scaling changed. What failed (Explorer is
        /// restarting) is tried again by the next call.
        pub fn update(&mut self, state: &TrayState) {
            let key = state.icon_key(icon_pixel_size());
            if self.shown_icon.as_ref() != Some(&key) {
                let result = draw(state, key.pixel_size)
                    .and_then(|icon| self.icon.set_icon(Some(icon)).map_err(|error| error.to_string()));
                self.shown_icon =
                    result.inspect_err(|error| tracing::debug!(error, "The tray icon was not changed")).is_ok().then_some(key);
            }
            if self.shown_tool_tip.as_deref() != Some(&state.tool_tip) {
                let result = self.icon.set_tooltip(Some(&state.tool_tip));
                self.shown_tool_tip = result.is_ok().then(|| state.tool_tip.clone());
            }
        }

        /// Changes text and enabled state of the entry `id`.
        pub fn set_menu_item(&self, id: &str, text: &str, enabled: bool) {
            if let Some(item) = self.items.iter().find(|item| item.id().0 == id) {
                if item.text() != text {
                    item.set_text(text);
                }
                item.set_enabled(enabled);
            }
        }
    }

    impl Drop for Tray {
        fn drop(&mut self) {
            set_handler(None);
        }
    }

    fn draw(state: &TrayState, pixel_size: u32) -> Result<Icon, String> {
        let variant = IconVariant { paused: state.paused, unread: false, badge: state.badge };
        let pixels = render_rgba(pixel_size, variant).map_err(|error| error.to_string())?;
        Icon::from_rgba(pixels, pixel_size, pixel_size).map_err(|error| error.to_string())
    }

    /// The small icon size at the scaling of the taskbar: 16, 20, 24, 32 … pixels.
    fn icon_pixel_size() -> u32 {
        // SAFETY: the class name is a static string; the other calls take plain values.
        let size = unsafe {
            let dpi = FindWindowW(w!("Shell_TrayWnd"), PCWSTR::null()).map_or(0, |taskbar| GetDpiForWindow(taskbar));
            GetSystemMetricsForDpi(SM_CXSMICON, if dpi == 0 { GetDpiForSystem() } else { dpi })
        };
        u32::try_from(size).unwrap_or(16).clamp(16, 256)
    }

    #[cfg(test)]
    mod tests {
        use super::*;

        #[test]
        fn the_icon_size_is_usable() {
            assert!((16..=64).contains(&icon_pixel_size()));
            assert!(draw(&TrayState::default(), icon_pixel_size()).is_ok());
        }

        #[test]
        fn events_go_to_the_current_handler_only() {
            let events = Arc::new(Mutex::new(Vec::new()));
            let log = events.clone();
            set_handler(Some(Arc::new(move |event| log.lock().unwrap().push(event))));
            forward(TrayEvent::Click);
            forward(TrayEvent::Menu("exit".into()));
            set_handler(None);
            forward(TrayEvent::DoubleClick);
            assert_eq!(vec![TrayEvent::Click, TrayEvent::Menu("exit".into())], *events.lock().unwrap());
        }
    }
}

/// There is no tray on this platform; `new` always fails.
#[cfg(not(windows))]
pub struct Tray(std::convert::Infallible);

#[cfg(not(windows))]
impl Tray {
    pub fn new(
        _state: &TrayState,
        _menu: &[TrayMenuEntry],
        _on_event: impl Fn(TrayEvent) + Send + Sync + 'static,
    ) -> Result<Self, String> {
        Err("The tray icon is not supported on this platform.".into())
    }
    pub fn update(&mut self, _state: &TrayState) {}
    pub fn set_menu_item(&self, _id: &str, _text: &str, _enabled: bool) {}
}
