//! Safe preview of one message, as text or (when the user chose it) formatted. The raw message is downloaded through its
//! provider with a size limit and shown only as `SafeMessageReader` rebuilt it: HTML in the isolated `webview`, pictures from
//! the internet only when the user allowed them, attachments listed but never opened, links with their real destination.

use crate::{
    app::App,
    display,
    host::AllowsPictures,
    message_rows::{AccountLook, MessageRow},
    native,
    strings::{count, tr, trf},
    ui::{self, AttachmentItem, LinkItem, Preview},
    webview::{self, Bounds, WebView, WebViewEvent},
};
use mailmonitor_core::{
    accounts::{AccountSettings, MailProtocol},
    configuration::GeneralSettings,
    messages::{RemotePictureData, RemotePictureLoader},
    providers::ProviderErrorCategory,
    storage::{CachedMessage, LocalMessageState},
};
use mailmonitor_security::{
    content::{
        AttachmentInfo, BodySource, ExtractedLink, FormattedMessage, MessageReadError, RemotePicture, SafeMessageReader,
        SafeMessageView, SafeReadOptions,
    },
    links::{LinkInspection, LinkRisk, LinkVerdict},
    text::{clean_single_line, escape_invisible},
};
use slint::ComponentHandle;
use std::{
    cell::{Cell, RefCell},
    rc::{Rc, Weak},
    sync::Arc,
};
use tokio::task::JoinSet;
use tokio_util::sync::CancellationToken;
use url::Url;

/// Largest raw message the preview downloads.
const MAX_MESSAGE_BYTES: u64 = 10 * 1024 * 1024;
const MAX_PICTURES: usize = 100;
const MAX_PICTURE_BYTES: usize = 5 * 1024 * 1024;
const MAX_ALL_PICTURES_BYTES: usize = 20 * 1024 * 1024;
const PARALLEL_PICTURES: usize = 6;

/// A downloaded picture and the placeholder it belongs to.
struct LoadedPicture {
    target: RemotePicture,
    data: Arc<RemotePictureData>,
}

impl LoadedPicture {
    /// The element for the page, built like the embedded pictures of the sanitizer.
    fn element(&self) -> Option<String> {
        self.target.create_image(self.data.media_type, &self.data.data)
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
enum Pictures {
    #[default]
    NotRequested,
    Loading,
    Done,
}

/// Everything that decides what the preview shows, without a window.
#[derive(Default)]
struct State {
    /// The formatted view can run on this computer.
    supported: bool,
    /// It could, but has failed.
    failed: bool,
    /// The user's choices (kept in the settings).
    show_formatted: bool,
    automatic_pictures: bool,

    message: Option<CachedMessage>,
    placeholder: String,
    loading: bool,
    from: String,
    to: String,
    subject: String,
    date: String,
    body: String,
    /// Why there is no content.
    error: String,
    full_download: bool,
    view: Option<SafeMessageView>,
    pictures: Pictures,
    loaded: Vec<LoadedPicture>,
}

impl State {
    /// Forgets the message but keeps the choices.
    fn reset(&mut self) {
        *self = Self {
            supported: self.supported,
            failed: self.failed,
            show_formatted: self.show_formatted,
            automatic_pictures: self.automatic_pictures,
            ..Default::default()
        };
    }

    fn start(&mut self, message: &CachedMessage, account: &AccountSettings) {
        self.reset();
        let row =
            MessageRow::new(message.clone(), AccountLook { name: Default::default(), color: None }, Some(Default::default()));
        self.from = row.sender();
        self.subject = row.subject();
        self.date = display::date_time(message.summary.received_utc);
        self.message = Some(message.clone());
        self.loading = true;
        // POP3 has no partial download: the whole message is loaded.
        self.full_download = account.protocol == MailProtocol::Pop3;
    }

    fn apply(&mut self, result: Result<SafeMessageView, LoadError>) {
        self.loading = false;
        let view = match result {
            Ok(view) => view,
            Err(error) => {
                self.error = error.describe();
                return;
            }
        };
        if !view.from.is_empty() {
            self.from = clean_single_line(&view.from, 500);
        }
        self.to = clean_single_line(&view.to, 1000);
        if !view.subject.is_empty() {
            self.subject = clean_single_line(&view.subject, 1000);
        }
        if view.date_utc.is_some() {
            self.date = display::date_time(view.date_utc);
        }
        self.body =
            if view.body_source == BodySource::None { tr("Preview_NoTextBody").to_owned() } else { view.plain_text.clone() };
        self.view = Some(view);
    }

    fn formatted(&self) -> Option<&FormattedMessage> {
        self.view.as_ref()?.formatted.as_ref()
    }
    fn can_show_formatted(&self) -> bool {
        self.supported && self.formatted().is_some()
    }
    fn formatted_visible(&self) -> bool {
        self.show_formatted && self.can_show_formatted()
    }
    /// The browser component stays alive while the next message loads, but not in text mode or for a message without HTML.
    fn keeps_browser(&self) -> bool {
        self.show_formatted && self.supported && (self.loading || self.formatted().is_some())
    }

    /// Falls back to the text; the stored choice is kept.
    fn browser_failed(&mut self) {
        self.supported = false;
        self.failed = true;
    }

    /// The formatted message refers to pictures that were not requested yet.
    fn can_load_pictures(&self) -> bool {
        self.formatted_visible()
            && self.pictures == Pictures::NotRequested
            && self.formatted().is_some_and(|f| !f.remote_pictures.is_empty())
    }

    fn notice(&self) -> String {
        let mut parts: Vec<String> = vec![];
        if self.full_download {
            parts.push(tr("Preview_Pop3FullDownload").into());
        }
        if !self.error.is_empty() {
            parts.push(self.error.clone());
        }
        if let Some(view) = &self.view {
            if self.formatted_visible() {
                if let Some(omitted) = self.formatted().map(|f| f.omitted_images).filter(|n| *n > 0) {
                    parts.push(trf("Preview_OmittedImages", &[&omitted.to_string()]));
                }
            } else {
                if view.body_source == BodySource::ConvertedFromHtml {
                    parts.push(tr("Preview_ConvertedFromHtml").into());
                }
                if self.show_formatted && view.has_html {
                    parts.push(tr(if self.failed { "Preview_FormattedFailed" } else { "Preview_FormattedTooLarge" }).into());
                }
            }
            if view.truncated {
                parts.push(tr("Preview_Truncated").into());
            }
        }
        parts.join(" ")
    }

    fn blocked(&self) -> String {
        let Some(blocked) = self.view.as_ref().map(|v| v.blocked_remote_resources).filter(|n| *n > 0) else {
            return String::new();
        };
        match self.pictures {
            Pictures::Loading => tr("Preview_PicturesLoading").into(),
            Pictures::Done if self.loaded.is_empty() => tr("Preview_PicturesFailed").into(),
            Pictures::Done => {
                let all = self.formatted().map_or(0, |f| f.remote_pictures.len());
                trf("Preview_PicturesLoaded", &[&self.loaded.len().to_string(), &all.to_string()])
            }
            Pictures::NotRequested => {
                let text = count("Preview_BlockedResources", blocked as u64, &[]);
                if self.can_load_pictures() { format!("{text}. {}", tr("Preview_PicturesWarning")) } else { text }
            }
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum LoadError {
    Provider(ProviderErrorCategory),
    Read(MessageReadError),
    Task,
}

impl LoadError {
    fn describe(self) -> String {
        match self {
            Self::Provider(ProviderErrorCategory::LimitExceeded) => tr("Preview_Error_TooLarge").into(),
            Self::Provider(ProviderErrorCategory::NotFound) => tr("Preview_Error_NotFound").into(),
            Self::Provider(category) => trf("Preview_Error_Provider", &[display::error_category(category)]),
            Self::Read(MessageReadError::TimedOut) => tr("Preview_Error_Timeout").into(),
            Self::Read(_) | Self::Task => tr("Preview_Error_Generic").into(),
        }
    }
}

async fn download(
    app: &App,
    message: &CachedMessage,
    account: &AccountSettings,
    cancel: &CancellationToken,
) -> Result<SafeMessageView, LoadError> {
    let raw = {
        let lease = app.services.providers.acquire_provider(account).map_err(|e| LoadError::Provider(e.category))?;
        let download = lease.provider().download_raw_message(&message.summary.key, MAX_MESSAGE_BYTES, cancel);
        download.await.map_err(|e| LoadError::Provider(e.category))?
    };
    let cancel = cancel.clone();
    tokio::task::spawn_blocking(move || SafeMessageReader::new().read(&raw, &SafeReadOptions::default(), &cancel))
        .await
        .map_err(|_| LoadError::Task)?
        .map_err(LoadError::Read)
}

/// Loads every address once and hands over the picture for each of its places. Every use counts towards the total size,
/// because each one is embedded in the page. Dropping the future ends the downloads.
async fn load_pictures(loader: Arc<dyn RemotePictureLoader>, pictures: Vec<RemotePicture>, mut place: impl FnMut(LoadedPicture)) {
    let mut groups: Vec<(Url, Vec<RemotePicture>)> = vec![];
    for picture in pictures {
        match groups.iter_mut().find(|(address, _)| address == picture.address()) {
            Some((_, targets)) => targets.push(picture),
            None => groups.push((picture.address().clone(), vec![picture])),
        }
    }
    let mut waiting = groups.into_iter().take(MAX_PICTURES);
    let mut running = JoinSet::new();
    let mut total = 0;
    loop {
        while running.len() < PARALLEL_PICTURES && total < MAX_ALL_PICTURES_BYTES {
            let Some((address, targets)) = waiting.next() else { break };
            let (loader, limit) = (loader.clone(), MAX_PICTURE_BYTES.min(MAX_ALL_PICTURES_BYTES - total));
            running.spawn(async move { (targets, loader.load(&address, limit).await) });
        }
        let Some(result) = running.join_next().await else { return };
        let Ok((targets, Some(data))) = result else { continue };
        let data = Arc::new(data);
        for target in targets {
            if total + data.data.len() > MAX_ALL_PICTURES_BYTES {
                break;
            }
            total += data.data.len();
            place(LoadedPicture { target, data: data.clone() });
        }
    }
}

const RISKS: [(LinkRisk, &str); 11] = [
    (LinkRisk::DISALLOWED_SCHEME, "Risk_DisallowedScheme"),
    (LinkRisk::MALFORMED, "Risk_Malformed"),
    (LinkRisk::EMBEDDED_CREDENTIALS, "Risk_EmbeddedCredentials"),
    (LinkRisk::INTERNATIONALIZED_HOST, "Risk_InternationalizedHost"),
    (LinkRisk::MIXED_SCRIPT_HOST, "Risk_MixedScriptHost"),
    (LinkRisk::BIDI_OR_INVISIBLE_CHARACTERS, "Risk_BidiOrInvisibleCharacters"),
    (LinkRisk::DISPLAY_TEXT_MISMATCH, "Risk_DisplayTextMismatch"),
    (LinkRisk::IP_ADDRESS_HOST, "Risk_IpAddressHost"),
    (LinkRisk::NON_DEFAULT_PORT, "Risk_NonDefaultPort"),
    (LinkRisk::PUNYCODE_HOST, "Risk_PunycodeHost"),
    (LinkRisk::EXCESSIVE_LENGTH, "Risk_ExcessiveLength"),
];

fn risks(inspection: &LinkInspection) -> String {
    RISKS.iter().filter(|(risk, _)| inspection.has_risk(*risk)).map(|(_, key)| tr(key)).collect::<Vec<_>>().join(", ")
}

/// The address to open; none unless the inspector allows it and it is a web address.
fn openable(inspection: &LinkInspection) -> Option<&Url> {
    inspection.url.as_ref().filter(|url| inspection.is_openable() && matches!(url.scheme(), "http" | "https"))
}

fn link_item(link: &ExtractedLink) -> LinkItem {
    let inspection = &link.inspection;
    let text = escape_invisible(&link.display_text, 200);
    let (ascii, unicode) = (&inspection.display_host_ascii, &inspection.display_host_unicode);
    let host = if ascii == unicode { ascii.clone() } else { format!("{ascii} ({unicode})") };
    let verdict = tr(match inspection.verdict {
        LinkVerdict::Block => "Link_Blocked",
        LinkVerdict::Warn => "Link_Warning",
        LinkVerdict::Allowed => "Link_Allowed",
    });
    let can_open = openable(inspection).is_some();
    LinkItem {
        name: format!("{text} → {host}, {verdict}").into(),
        text: text.into(),
        host: host.into(),
        risks: risks(inspection).into(),
        verdict: verdict.into(),
        blocked: !can_open,
        can_open,
    }
}

fn attachment_item(info: &AttachmentInfo) -> AttachmentItem {
    let size = display::size(info.approximate_size_bytes.and_then(|b| i64::try_from(b).ok()), true);
    let mut text = format!("{} ({}, {size})", info.sanitized_file_name, clean_single_line(&info.content_type, 100));
    if info.is_potentially_dangerous {
        text = format!("{text} – {}", tr("Attachment_Dangerous"));
    }
    AttachmentItem { text: text.into(), dangerous: info.is_potentially_dangerous }
}

/// Asks (showing the full destination) and opens the link in the web browser. The user can turn the question off for links
/// without a warning; a link with a warning always asks.
async fn open_link(app: &App, link: ExtractedLink) {
    let inspection = &link.inspection;
    let Some(url) = openable(inspection).cloned() else { return };
    let can_skip = inspection.verdict == LinkVerdict::Allowed;
    let wanted = !can_skip || !matches!(app.services.configuration.load().await, Ok(c) if !c.general.confirm_open_links);
    if wanted && !confirm_link(app, inspection, can_skip).await {
        return;
    }
    let launcher = app.services.launcher.clone();
    if !tokio::task::spawn_blocking(move || launcher.open_url(&url)).await.unwrap_or(false) {
        app.dialogs.message(tr("Link_ConfirmTitle"), tr("Link_OpenFailed")).await;
    }
}

async fn confirm_link(app: &App, inspection: &LinkInspection, can_skip: bool) -> bool {
    let risks = risks(inspection);
    let risks = if risks.is_empty() { tr("Common_None") } else { &risks };
    let arguments = [&*inspection.safe_display_url, &*inspection.display_host_ascii, &*inspection.display_host_unicode, risks];
    let message = trf("Link_ConfirmMessage", &arguments);
    let (title, open) = (tr("Link_ConfirmTitle"), tr("Link_Open"));
    if !can_skip {
        return app.dialogs.confirm(title, &message, open, false).await;
    }
    let (confirmed, skip) = app.dialogs.confirm_with_skip(title, &message, open, tr("Link_SkipConfirmation")).await;
    if confirmed
        && skip
        && let Err(error) = app.services.configuration.update_general(|g| g.confirm_open_links = false).await
    {
        // The link still opens; the question simply comes again next time.
        tracing::warn!(%error, "The setting for links could not be saved");
    }
    confirmed
}

/// What the controller needs from its window, independent of the window's type.
trait Host {
    /// Calls the action with the `Preview` global unless the window is gone.
    fn with(&self, action: &mut dyn FnMut(&Preview<'_>));
    fn handle(&self) -> Option<isize>;
    fn scale(&self) -> f32;
}

struct WindowHost<T: ComponentHandle>(slint::Weak<T>);

impl<T> Host for WindowHost<T>
where
    T: ComponentHandle + 'static,
    for<'a> Preview<'a>: slint::Global<'a, T>,
{
    fn with(&self, action: &mut dyn FnMut(&Preview<'_>)) {
        if let Some(window) = self.0.upgrade() {
            action(&window.global::<Preview>());
        }
    }
    fn handle(&self) -> Option<isize> {
        native::handle(self.0.upgrade()?.window())
    }
    fn scale(&self) -> f32 {
        self.0.upgrade().map_or(1.0, |w| w.window().scale_factor())
    }
}

/// Loads messages into the `Preview` global of one window.
pub struct PreviewController {
    me: Weak<Self>,
    app: Rc<App>,
    host: Rc<dyn Host>,
    allows_pictures: AllowsPictures,
    state: RefCell<State>,
    /// Ends the load and the downloads of the shown message.
    cancel: RefCell<CancellationToken>,
    browser: RefCell<Option<WebView>>,
    bounds: Cell<Bounds>,
    waits_for_window: Cell<bool>,
}

impl PreviewController {
    pub fn new<T>(app: &Rc<App>, window: slint::Weak<T>, allows_pictures: AllowsPictures) -> Rc<Self>
    where
        T: ComponentHandle + 'static,
        for<'a> Preview<'a>: slint::Global<'a, T>,
    {
        let general = app.windows.general();
        let controller = Rc::new_cyclic(|me| Self {
            me: me.clone(),
            app: app.clone(),
            host: Rc::new(WindowHost(window)),
            allows_pictures,
            state: RefCell::new(State {
                supported: webview::is_available(),
                show_formatted: general.show_formatted_messages,
                automatic_pictures: general.load_remote_pictures,
                ..Default::default()
            }),
            cancel: RefCell::default(),
            browser: RefCell::default(),
            bounds: Cell::default(),
            waits_for_window: Cell::new(false),
        });
        controller.connect();
        controller.clear(None);
        controller
    }

    fn connect(&self) {
        self.host.with(&mut |preview| {
            let me = self.me.clone();
            preview.on_toggle_formatted(move || me.upgrade().into_iter().for_each(|m| m.toggle_formatted()));
            let me = self.me.clone();
            preview.on_load_pictures(move || me.upgrade().into_iter().for_each(|m| m.request_pictures()));
            let me = self.me.clone();
            preview.on_open_link(move |index| {
                let Some(me) = me.upgrade() else { return };
                let link = usize::try_from(index).ok().and_then(|i| me.state.borrow().view.as_ref()?.links.get(i).cloned());
                me.open(link);
            });
            let me = self.me.clone();
            preview.on_formatted_bounds(move |x, y, width, height| {
                if let Some(me) = me.upgrade() {
                    let bounds = Bounds { x, y, width, height };
                    me.bounds.set(bounds);
                    if let Some(browser) = &*me.browser.borrow() {
                        browser.set_bounds(bounds);
                    }
                }
            });
        });
    }

    /// Loads and shows a message; the load of an earlier one is cancelled and its result ignored.
    pub fn show(&self, message: &CachedMessage, account: &AccountSettings) {
        let cancel = self.restart();
        self.state.borrow_mut().start(message, account);
        self.push_content();
        self.apply_rule_info(Some(&message.local));
        let (me, app, message, account) = (self.me.clone(), self.app.clone(), message.clone(), account.clone());
        ui::spawn(async move {
            let result = download(&app, &message, &account, &cancel).await;
            let Some(me) = me.upgrade().filter(|_| !cancel.is_cancelled()) else { return };
            if let Err(error) = &result {
                tracing::warn!(account = %account.id, ?error, "The preview of a message failed");
            }
            me.state.borrow_mut().apply(result);
            me.push_content();
            me.start_automatic_pictures();
        });
    }

    /// Shows nothing but this text (the default text for `None`).
    pub fn clear(&self, placeholder: Option<&str>) {
        self.restart();
        {
            let mut state = self.state.borrow_mut();
            state.reset();
            state.placeholder = placeholder.unwrap_or(tr("Preview_SelectMessage")).to_owned();
        }
        self.push_content();
        self.apply_rule_info(None);
    }

    /// Shows the rule annotations, also after the list was reloaded.
    pub fn apply_rule_info(&self, local: Option<&LocalMessageState>) {
        let clean = |values: &[String]| {
            let mut result: Vec<String> = vec![];
            for value in values.iter().map(|v| clean_single_line(v, 100)).filter(|v| !v.is_empty()) {
                if !result.contains(&value) {
                    result.push(value);
                }
            }
            result
        };
        let names = local.map(|l| clean(&l.matched_rules)).unwrap_or_default();
        let categories = local.map(|l| clean(&l.categories)).unwrap_or_default();
        let highlight = local.and_then(|l| ui::color(l.highlight_color.as_deref()?));
        self.host.with(&mut |preview| {
            preview.set_rules(if names.is_empty() {
                Default::default()
            } else {
                trf("Preview_RuleMatches", &[&names.join(", ")]).into()
            });
            preview.set_rules_tip(names.join("\n").into());
            preview.set_categories(ui::texts(categories.clone()));
            preview.set_has_highlight(highlight.is_some());
            preview.set_highlight(highlight.unwrap_or_default());
        });
    }

    /// Takes over the choices made in the settings or in another window. Turning pictures off does not remove shown ones.
    pub fn apply_settings(&self, general: &GeneralSettings) {
        {
            let mut state = self.state.borrow_mut();
            state.show_formatted = general.show_formatted_messages;
            state.automatic_pictures = general.load_remote_pictures;
        }
        self.push_state();
        self.start_automatic_pictures();
    }

    /// Cancels what runs for the shown message.
    fn restart(&self) -> CancellationToken {
        let cancel = CancellationToken::new();
        self.cancel.replace(cancel.clone()).cancel();
        cancel
    }

    fn toggle_formatted(&self) {
        let value = {
            let mut state = self.state.borrow_mut();
            state.show_formatted = !state.show_formatted;
            state.show_formatted
        };
        self.push_state();
        self.start_automatic_pictures();
        let app = self.app.clone();
        ui::spawn(async move {
            if let Err(error) = app.services.configuration.update_general(|g| g.show_formatted_messages = value).await {
                tracing::warn!(%error, "The choice of the formatted view could not be saved");
            }
        });
    }

    // ----- Pictures from the internet (ADR 0018) -----

    /// The user's click, or the setting: only for the shown message.
    fn request_pictures(&self) {
        let pictures = {
            let mut state = self.state.borrow_mut();
            if !state.can_load_pictures() {
                return;
            }
            state.pictures = Pictures::Loading;
            state.formatted().map(|f| f.remote_pictures.clone()).unwrap_or_default()
        };
        self.push_state();
        let (me, loader, cancel) = (self.me.clone(), self.app.services.pictures.clone(), self.cancel.borrow().clone());
        ui::spawn(async move {
            let place = |picture: LoadedPicture| {
                if let Some(me) = me.upgrade().filter(|_| !cancel.is_cancelled()) {
                    if let (Some(browser), Some(element)) = (&*me.browser.borrow(), picture.element()) {
                        browser.add_picture(picture.target.id(), element);
                    }
                    me.state.borrow_mut().loaded.push(picture);
                }
            };
            tokio::select! {
                biased;
                () = cancel.cancelled() => return,
                () = load_pictures(loader, pictures, place) => {}
            }
            if let Some(me) = me.upgrade().filter(|_| !cancel.is_cancelled()) {
                me.state.borrow_mut().pictures = Pictures::Done;
                me.push_state();
            }
        });
    }

    fn start_automatic_pictures(&self) {
        let message = {
            let state = self.state.borrow();
            if !state.automatic_pictures || !state.can_load_pictures() {
                return;
            }
            state.message.clone()
        };
        let Some(message) = message else { return };
        // Loading in a junk folder would confirm the address to the sender.
        let (me, cancel, allowed) = (self.me.clone(), self.cancel.borrow().clone(), (self.allows_pictures)(message));
        ui::spawn(async move {
            if allowed.await
                && !cancel.is_cancelled()
                && let Some(me) = me.upgrade()
                && me.state.borrow().automatic_pictures
            {
                me.request_pictures();
            }
        });
    }

    // ----- Links -----

    fn open(&self, link: Option<ExtractedLink>) {
        if let Some(link) = link {
            let app = self.app.clone();
            ui::spawn(async move { open_link(&app, link).await });
        }
    }

    fn browser_event(&self, event: WebViewEvent) {
        match event {
            // Only the numbered links of the shown page lead anywhere.
            WebViewEvent::Link(address) => {
                let link = Url::parse(&address).ok().and_then(|a| self.state.borrow().formatted()?.try_get_link(&a).cloned());
                self.open(link);
            }
            WebViewEvent::Failed => {
                self.state.borrow_mut().browser_failed();
                self.push_state();
            }
        }
    }

    // ----- Window -----

    fn push_content(&self) {
        {
            let state = self.state.borrow();
            let attachments = state.view.iter().flat_map(|v| &v.attachments).map(attachment_item).collect::<Vec<_>>();
            let links = state.view.iter().flat_map(|v| &v.links).map(link_item).collect::<Vec<_>>();
            self.host.with(&mut |preview| {
                preview.set_has_message(state.message.is_some());
                preview.set_placeholder(state.placeholder.as_str().into());
                preview.set_loading(state.loading);
                preview.set_from(state.from.as_str().into());
                preview.set_to(state.to.as_str().into());
                preview.set_subject(state.subject.as_str().into());
                preview.set_date(state.date.as_str().into());
                preview.set_body(state.body.as_str().into());
                preview.set_attachments(ui::model(attachments.clone()));
                preview.set_links(ui::model(links.clone()));
            });
        }
        if let Some(browser) = &*self.browser.borrow() {
            self.show_page(browser);
        }
        self.push_state();
    }

    /// Everything that changes while the same message is shown.
    fn push_state(&self) {
        {
            let state = self.state.borrow();
            self.host.with(&mut |preview| {
                preview.set_notice(state.notice().into());
                preview.set_blocked(state.blocked().into());
                preview.set_can_load_pictures(state.can_load_pictures());
                preview.set_can_show_formatted(state.can_show_formatted());
                preview.set_show_formatted(state.show_formatted);
                preview.set_formatted_visible(state.formatted_visible());
            });
        }
        self.update_browser();
    }

    fn show_page(&self, browser: &WebView) {
        let state = self.state.borrow();
        browser.show(state.formatted().map(|f| f.html.as_str()));
        for picture in &state.loaded {
            if let Some(element) = picture.element() {
                browser.add_picture(picture.target.id(), element);
            }
        }
    }

    /// Creates, shows, hides or closes the browser component.
    fn update_browser(&self) {
        let (keeps, visible) = {
            let state = self.state.borrow();
            (state.keeps_browser(), state.formatted_visible())
        };
        if !keeps {
            let browser = self.browser.borrow_mut().take();
            drop(browser);
            return;
        }
        if self.browser.borrow().is_none() && visible {
            let Some(parent) = self.host.handle() else { return self.update_later() };
            let folder = self.app.services.infrastructure.paths.data_directory().join("FormattedView");
            let (host, me) = (self.host.clone(), self.me.clone());
            let browser = WebView::new(
                parent,
                &folder,
                move || host.scale(),
                move |event| {
                    if let Some(me) = me.upgrade() {
                        me.browser_event(event);
                    }
                },
            );
            browser.set_bounds(self.bounds.get());
            self.show_page(&browser);
            *self.browser.borrow_mut() = Some(browser);
        }
        if let Some(browser) = &*self.browser.borrow() {
            browser.set_visible(visible);
        }
    }

    /// The native window does not exist yet.
    fn update_later(&self) {
        if self.waits_for_window.replace(true) {
            return;
        }
        let me = self.me.clone();
        ui::when_native(
            move || me.upgrade(),
            |m| m.host.handle(),
            |me, _| {
                me.waits_for_window.set(false);
                me.update_browser();
            },
        );
    }
}

impl Drop for PreviewController {
    fn drop(&mut self) {
        self.cancel.borrow().cancel();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{
        message_rows::tests::message,
        strings::{Language, test_language},
    };
    use mailmonitor_core::accounts::AccountId;
    use std::sync::{
        Mutex,
        atomic::{AtomicUsize, Ordering},
    };

    const HTML: &str = "From: a@example.test\r\nSubject: Hello\r\nContent-Type: text/html\r\n\r\n<p>Hello <a href='https://example.org/x'>link</a></p>\r\n";
    const PICTURES: &str = "From: a@example.test\r\nContent-Type: text/html\r\n\r\n<p>Hello</p><img src='https://p.example/a.png'>\
        <img src='https://p.example/b.png'><img src='https://p.example/a.png'>\r\n";

    fn read(mime: &str) -> SafeMessageView {
        SafeMessageReader::new().read(mime.as_bytes(), &SafeReadOptions::default(), &CancellationToken::new()).unwrap()
    }

    fn state(protocol: MailProtocol, mime: &str) -> State {
        let mut state = State { supported: true, ..Default::default() };
        state.start(&message(1, "1", "Hello"), &AccountSettings::new(AccountId::new_random(), "Home", protocol));
        state.apply(Ok(read(mime)));
        state
    }

    #[test]
    fn text_is_the_default_and_the_choice_shows_the_formatted_view() {
        let _guard = test_language(Language::English);
        let mut state = state(MailProtocol::Imap, HTML);
        assert!(state.can_show_formatted() && !state.formatted_visible() && !state.keeps_browser());
        assert_eq!(state.notice(), tr("Preview_ConvertedFromHtml"));
        assert!(state.body.contains("Hello"));

        state.show_formatted = true;
        assert!(state.formatted_visible() && state.keeps_browser());
        assert_eq!(state.notice(), "");

        // The next message starts with the same choice; the browser waits for it, but never without a message.
        state.start(&message(1, "2", "Next"), &AccountSettings::new(AccountId::new_random(), "Home", MailProtocol::Imap));
        assert!(state.keeps_browser() && !state.formatted_visible());
        state.reset();
        assert!(state.show_formatted && !state.keeps_browser());
    }

    #[test]
    fn a_text_message_and_a_computer_without_the_component_show_text() {
        let _guard = test_language(Language::English);
        let mut text = state(MailProtocol::Imap, "From: a@example.test\r\n\r\nHello\r\n");
        text.show_formatted = true;
        assert!(!text.can_show_formatted() && !text.keeps_browser());
        assert_eq!(text.notice(), "");

        let mut unsupported = state(MailProtocol::Imap, HTML);
        unsupported.supported = false;
        unsupported.show_formatted = true;
        assert!(!unsupported.can_show_formatted() && !unsupported.formatted_visible() && !unsupported.keeps_browser());
    }

    #[test]
    fn a_failed_view_falls_back_to_the_text_and_says_so() {
        let _guard = test_language(Language::English);
        let mut state = state(MailProtocol::Imap, HTML);
        state.show_formatted = true;
        state.browser_failed();
        assert!(!state.formatted_visible() && !state.keeps_browser() && state.show_formatted);
        assert!(state.notice().contains(tr("Preview_FormattedFailed")));
        assert!(state.body.contains("Hello"));
    }

    #[test]
    fn failures_are_explained_and_pop3_mentions_the_full_download() {
        let _guard = test_language(Language::English);
        let mut state = state(MailProtocol::Pop3, HTML);
        assert!(state.notice().starts_with(tr("Preview_Pop3FullDownload")));
        state.start(&message(1, "1", "Hello"), &AccountSettings::new(AccountId::new_random(), "Home", MailProtocol::Pop3));
        assert!(state.loading);
        state.apply(Err(LoadError::Provider(ProviderErrorCategory::NotFound)));
        assert_eq!(state.notice(), format!("{} {}", tr("Preview_Pop3FullDownload"), tr("Preview_Error_NotFound")));
        assert!(!state.loading && state.body.is_empty());
        assert_eq!(LoadError::Provider(ProviderErrorCategory::LimitExceeded).describe(), tr("Preview_Error_TooLarge"));
        assert_eq!(LoadError::Read(MessageReadError::TimedOut).describe(), tr("Preview_Error_Timeout"));
    }

    #[test]
    fn pictures_can_be_loaded_only_in_the_formatted_view_and_the_sender_is_mentioned() {
        let _guard = test_language(Language::English);
        let mut state = state(MailProtocol::Imap, PICTURES);
        assert!(!state.can_load_pictures());
        assert!(!state.blocked().contains(tr("Preview_PicturesWarning")));
        state.show_formatted = true;
        assert!(state.can_load_pictures());
        assert!(state.blocked().contains(tr("Preview_PicturesWarning")));

        state.pictures = Pictures::Loading;
        assert!(!state.can_load_pictures());
        assert_eq!(state.blocked(), tr("Preview_PicturesLoading"));
        state.pictures = Pictures::Done;
        assert_eq!(state.blocked(), tr("Preview_PicturesFailed"));
        let target = state.formatted().unwrap().remote_pictures[0].clone();
        state.loaded.push(LoadedPicture { target, data: Arc::new(RemotePictureData { media_type: "image/png", data: vec![1] }) });
        assert_eq!(state.blocked(), trf("Preview_PicturesLoaded", &["1", "3"]));

        // The click counts for this message only.
        state.start(&message(1, "1", "Hello"), &AccountSettings::new(AccountId::new_random(), "Home", MailProtocol::Imap));
        state.apply(Ok(read(PICTURES)));
        assert!(state.loaded.is_empty() && state.can_load_pictures());
    }

    struct Loader {
        bytes: usize,
        fail: Option<&'static str>,
        calls: AtomicUsize,
        limits: Mutex<Vec<usize>>,
    }

    #[async_trait::async_trait]
    impl RemotePictureLoader for Loader {
        async fn load(&self, address: &Url, max_bytes: usize) -> Option<RemotePictureData> {
            self.calls.fetch_add(1, Ordering::Relaxed);
            self.limits.lock().unwrap().push(max_bytes);
            (self.fail != Some(address.path())).then(|| RemotePictureData { media_type: "image/png", data: vec![0; self.bytes] })
        }
    }

    async fn load(mime: &str, bytes: usize, fail: Option<&'static str>) -> (Arc<Loader>, Vec<LoadedPicture>) {
        let loader = Arc::new(Loader { bytes, fail, calls: AtomicUsize::new(0), limits: Mutex::default() });
        let mut loaded = vec![];
        load_pictures(loader.clone(), read(mime).formatted.unwrap().remote_pictures, |p| loaded.push(p)).await;
        (loader, loaded)
    }

    #[tokio::test]
    async fn a_repeated_picture_is_downloaded_once_and_a_failed_one_is_left_out() {
        let (loader, loaded) = load(PICTURES, 2, Some("/b.png")).await;
        assert_eq!((loader.calls.load(Ordering::Relaxed), loaded.len()), (2, 2));
        assert!(
            loaded.iter().all(|p| p.target.address().path() == "/a.png"
                && p.element().unwrap().starts_with("<img src=\"data:image/png;base64,"))
        );
    }

    #[tokio::test]
    async fn repeated_pictures_count_towards_the_total_size() {
        let mime = format!(
            "From: a@example.test\r\nContent-Type: text/html\r\n\r\n{}",
            "<img src='https://p.example/a.png'>\r\n".repeat(50)
        );
        let (loader, loaded) = load(&mime, MAX_PICTURE_BYTES, None).await;
        assert_eq!((loader.calls.load(Ordering::Relaxed), loaded.len()), (1, 4));
    }

    #[tokio::test]
    async fn the_number_and_the_size_of_downloads_are_limited() {
        let page = |n: usize| {
            let images: String = (0..n).map(|i| format!("<img src='https://p.example/{i}.png'>\r\n")).collect();
            format!("From: a@example.test\r\nContent-Type: text/html\r\n\r\n{images}")
        };
        let (loader, loaded) = load(&page(150), 1, None).await;
        assert_eq!((loader.calls.load(Ordering::Relaxed), loaded.len()), (MAX_PICTURES, MAX_PICTURES));
        let (loader, loaded) = load(&page(20), 4 * 1024 * 1024, None).await;
        assert_eq!(loaded.len(), 5);
        assert!(loader.calls.load(Ordering::Relaxed) <= 5 + PARALLEL_PICTURES);
        assert!(loader.limits.lock().unwrap().iter().all(|l| *l <= MAX_PICTURE_BYTES));
    }

    #[test]
    fn only_checked_web_links_can_be_opened() {
        let _guard = test_language(Language::English);
        let view = read(
            "From: a@example.test\r\nContent-Type: text/html\r\n\r\n<a href='https://example.org/x'>fine</a> \
             <a href='https://evil.example/'>https://bank.example/</a> <a href='javascript:alert(1)'>script</a> <a href='file:///c:/x'>file</a>",
        );
        let items: Vec<LinkItem> = view.links.iter().map(link_item).collect();
        let find = |text: &str| items.iter().find(|i| i.text.contains(text)).unwrap();
        assert!(find("fine").can_open && find("fine").risks.is_empty());
        let disguised = find("bank.example");
        assert_eq!(
            (disguised.can_open, disguised.host.as_str(), disguised.verdict.as_str()),
            (true, "evil.example", tr("Link_Warning"))
        );
        assert!(disguised.risks.contains(tr("Risk_DisplayTextMismatch")));
        for blocked in items.iter().filter(|i| i.text == "script" || i.text == "file") {
            assert!(blocked.blocked && !blocked.can_open);
        }

        // In the page, only its own numbered addresses are links.
        let formatted = view.formatted.unwrap();
        for address in ["https://example.org/x", "https://link.invalid/0"] {
            assert!(formatted.try_get_link(&Url::parse(address).unwrap()).is_none());
        }
        assert!(formatted.try_get_link(&Url::parse(&format!("{}0", formatted.link_base)).unwrap()).is_some());
    }

    #[test]
    fn dangerous_attachments_are_marked() {
        let _guard = test_language(Language::English);
        let info = |name: &str, dangerous| AttachmentInfo {
            sanitized_file_name: name.into(),
            original_file_name_for_display: name.into(),
            content_type: "application/x\r\ny".into(),
            approximate_size_bytes: Some(5),
            is_potentially_dangerous: dangerous,
            is_inline: false,
        };
        let item = attachment_item(&info("run.exe", true));
        assert!(item.dangerous && item.text.ends_with(tr("Attachment_Dangerous")) && !item.text.contains('\n'));
        assert!(!attachment_item(&info("a.pdf", false)).text.contains(tr("Attachment_Dangerous")));
    }

    /// A window with a blocked picture, attachments and links; nothing of it may leave the pane.
    #[test]
    #[ignore = "writes pictures"]
    fn pictures() {
        use slint::ComponentHandle;
        crate::shots::prepare();
        let _language = test_language(Language::Czech);
        let window = crate::ui::MessageWindow::new().unwrap();
        let preview = window.global::<Preview>();
        preview.set_has_message(true);
        preview.set_subject(
            "Letn\u{ed} v\u{fd}prodej: a\u{17e} \u{2212}50 % na v\u{161}echno z cel\u{e9} nab\u{ed}dky do konce t\u{fd}dne"
                .into(),
        );
        preview.set_from("Od: Obchod P\u{159}\u{ed}klad <newsletter@obchod.example.com>".into());
        preview.set_to("Komu: jan.novak@example.org".into());
        preview.set_date("29.12.2026 0:53".into());
        preview.set_body("Text zpr\u{e1}vy. ".repeat(60).into());
        preview.set_rules("Pravidla: Newslettery, Obchody, D\u{16f}le\u{17e}it\u{e9} zpr\u{e1}vy z cel\u{e9} firmy".into());
        preview.set_blocked(count("Preview_BlockedResources", 12, &[]).into());
        preview.set_can_load_pictures(true);
        preview.set_can_show_formatted(true);
        preview.set_attachments(ui::model(vec![AttachmentItem {
            text: "cenik-zima-2027-kompletni-verze.pdf (1,2 MB)".into(),
            dangerous: false,
        }]));
        preview.set_links(ui::model(
            (1..6)
                .map(|n| LinkItem {
                    text: format!("Nab\u{ed}dka {n}").into(),
                    host: "www.obchod.example.com".into(),
                    verdict: "Bez podez\u{159}en\u{ed}".into(),
                    can_open: true,
                    ..Default::default()
                })
                .collect::<Vec<_>>(),
        ));
        for (width, height) in [(900, 400), (620, 400), (480, 400), (480, 320), (900, 230), (640, 250)] {
            crate::shots::take(&window, &format!("preview-{width}x{height}"), width, height);
        }
    }
}
