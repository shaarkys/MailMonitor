//! About window. Nothing here uses the network; the project website opens only on a click.

use crate::{
    app::App,
    strings::{tr, trf},
    ui::{self, AboutCommand, AboutView, AboutWindow},
    windows::{ShowOptions, WindowKind},
};
use mailmonitor_core::platform::ExternalLauncher;
use mailmonitor_infrastructure::paths::AppPaths;
use mailmonitor_platform::product;
use slint::ComponentHandle;
use std::{
    io::{self, Read},
    path::{Path, PathBuf},
    rc::Rc,
};
use url::Url;

ui::app_windows!(AboutWindow);

/// Shipped next to the program.
const NOTICES_FILE: &str = "THIRD-PARTY-NOTICES.md";
const MAX_NOTICES_BYTES: u64 = 2 * 1024 * 1024;
pub const SLINT_VERSION: &str = "1.19.1";

/// The Rust version that builds the program ("Rust 1.x.y").
pub fn runtime() -> String {
    let toolchain = include_str!("../../../rust-toolchain.toml");
    let version = toolchain.lines().find_map(|l| l.strip_prefix("channel = ")).unwrap_or_default();
    format!("Rust {}", version.trim_matches('"'))
}

fn website(url: Option<&str>) -> Option<Url> {
    Url::parse(url?.trim()).ok().filter(|u| matches!(u.scheme(), "https" | "http"))
}

fn view(paths: &AppPaths, operating_system: &str, website: Option<&Url>) -> AboutView {
    let (version, revision) = (product::version(), product::source_revision().unwrap_or_default());
    AboutView {
        product: product::PRODUCT_NAME.into(),
        title: trf("About_Title", &[product::PRODUCT_NAME]).into(),
        version: match revision.get(..12).unwrap_or(revision) {
            "" => trf("About_Version", &[version]),
            short => trf("About_VersionWithCommit", &[version, short]),
        }
        .into(),
        revision: revision.into(),
        runtime: trf("About_Runtime", &[&runtime(), product::architecture()]).into(),
        system: trf("About_OperatingSystem", &[operating_system]).into(),
        folder: paths.data_directory().to_string_lossy().as_ref().into(),
        folder_mode: tr(if paths.is_portable() { "About_DataFolder_Portable" } else { "About_DataFolder_Standard" }).into(),
        notices: notices_path(paths).is_file(),
        website: website.map(Url::as_str).unwrap_or_default().into(),
    }
}

fn notices_path(paths: &AppPaths) -> PathBuf {
    paths.executable_directory().join(NOTICES_FILE)
}

fn read_notices(path: &Path) -> io::Result<String> {
    let mut text = String::new();
    std::fs::File::open(path)?.take(MAX_NOTICES_BYTES + 1).read_to_string(&mut text)?;
    if text.len() as u64 > MAX_NOTICES_BYTES { Err(io::ErrorKind::FileTooLarge.into()) } else { Ok(text) }
}

/// The error text to show, empty after a success.
fn open_website(launcher: &dyn ExternalLauncher, website: Option<&Url>) -> &'static str {
    if website.is_none_or(|url| launcher.open_url(url)) { "" } else { tr("About_LinkFailed") }
}

/// Shows the window (one at most). Returns while it is open.
pub async fn show(app: &Rc<App>) {
    if app.windows.activate(WindowKind::About) {
        return;
    }
    let window = match AboutWindow::new() {
        Ok(window) => window,
        Err(error) => {
            tracing::error!(%error, "The about window could not be created");
            return app.notify(&trf("About_Title", &[product::PRODUCT_NAME]), tr("Notify_WindowFailed"), true);
        }
    };
    let paths = &app.services.infrastructure.paths;
    let project = website(product::project_url());
    window.set_view(view(paths, &product::operating_system(), project.as_ref()));
    let id = app.windows.show(&window, ShowOptions { kind: Some(WindowKind::About), ..Default::default() });
    let (weak, owner, notices) = (window.as_weak(), Rc::downgrade(app), notices_path(paths));
    window.on_command(move |command| {
        let (Some(app), Some(window)) = (owner.upgrade(), weak.upgrade()) else { return };
        match command {
            AboutCommand::Done => app.windows.close(id),
            AboutCommand::Website => window.set_error(open_website(&*app.services.launcher, project.as_ref()).into()),
            AboutCommand::Notices => {
                let (path, weak) = (notices.clone(), weak.clone());
                ui::spawn(async move {
                    let text = tokio::task::spawn_blocking(move || read_notices(&path)).await.map_err(io::Error::other).flatten();
                    let error = match &text {
                        Ok(_) => "",
                        Err(error) => {
                            tracing::warn!(kind = ?error.kind(), "The third-party notices cannot be shown");
                            tr("About_NoticesUnavailable")
                        }
                    };
                    if let Some(window) = weak.upgrade() {
                        window.set_error(error.into());
                    }
                    if let Ok(text) = text {
                        app.dialogs.text(tr("About_ThirdPartyNotices"), &text).await;
                    }
                });
            }
        }
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{
        account_form::testing::Fixture,
        strings::{Language, test_language},
    };

    struct Launcher(bool);

    impl ExternalLauncher for Launcher {
        fn open_url(&self, _: &Url) -> bool {
            self.0
        }
        fn open_file(&self, _: &Path) -> bool {
            false
        }
    }

    fn paths(fixture: &Fixture, portable: bool) -> AppPaths {
        let old = &fixture.infrastructure.paths;
        let folder = |path: &Path| path.to_owned();
        let data = folder(old.data_directory());
        AppPaths::new("Test", folder(old.executable_directory()), portable, data.clone(), data.clone(), data.clone(), data)
            .unwrap()
    }

    #[test]
    fn the_product_its_version_and_the_environment_are_shown() {
        let _language = test_language(Language::English);
        let fixture = Fixture::new();
        let shown = view(&paths(&fixture, false), "TestOS 1.0", None);
        assert!(shown.title.contains(product::PRODUCT_NAME) && shown.product == product::PRODUCT_NAME);
        assert!(shown.version.contains(product::version()));
        assert_eq!(shown.version.contains('('), !shown.revision.is_empty());
        assert!(shown.system.contains("TestOS 1.0") && shown.runtime.contains("Rust 1."));
        assert_eq!(shown.folder, fixture.infrastructure.paths.data_directory().to_string_lossy().as_ref());
        assert!(shown.website.is_empty() && tr("About_License").contains("MIT"));
        assert_ne!(shown.folder_mode, view(&paths(&fixture, true), "", None).folder_mode);
    }

    #[test]
    fn the_shown_slint_version_is_the_one_in_use() {
        let lock = include_str!("../../../Cargo.lock").replace('\r', "");
        assert!(lock.contains(&format!("name = \"slint\"\nversion = \"{SLINT_VERSION}\"")));
    }

    #[test]
    fn notices_need_the_shipped_file() {
        let fixture = Fixture::new();
        let paths = paths(&fixture, false);
        assert!(!view(&paths, "", None).notices);
        let path = notices_path(&paths);
        std::fs::create_dir_all(path.parent().unwrap()).unwrap();
        std::fs::write(&path, "Example component - MIT").unwrap();
        assert!(view(&paths, "", None).notices);
        assert_eq!(read_notices(&path).unwrap(), "Example component - MIT");
        std::fs::write(&path, vec![b' '; MAX_NOTICES_BYTES as usize + 1]).unwrap();
        assert!(read_notices(&path).is_err());
        std::fs::remove_file(&path).unwrap();
        assert!(read_notices(&path).is_err());
    }

    #[test]
    fn only_web_addresses_are_opened() {
        assert!(website(product::project_url()).is_some());
        for url in [None, Some(""), Some("file:///C:/x.exe"), Some("not a url"), Some("javascript:alert(1)")] {
            assert!(website(url).is_none(), "{url:?}");
        }
        let url = website(Some("https://example.com/"));
        assert_eq!(open_website(&Launcher(true), url.as_ref()), "");
        assert_eq!(open_website(&Launcher(false), url.as_ref()), tr("About_LinkFailed"));
    }

    #[test]
    #[ignore = "writes pictures"]
    fn pictures() {
        crate::shots::prepare();
        for (language, suffix) in [(Language::English, "en"), (Language::Czech, "cs")] {
            let _language = test_language(language);
            let fixture = Fixture::new();
            let window = AboutWindow::new().unwrap();
            let mut shown =
                view(&paths(&fixture, false), "Microsoft Windows 10.0.26200", website(product::project_url()).as_ref());
            shown.notices = true;
            window.set_view(shown);
            window.set_error(tr("About_LinkFailed").into());
            crate::shots::take(&window, &format!("about-{suffix}"), 560, 440);
            window.hide().unwrap();
        }
    }
}
