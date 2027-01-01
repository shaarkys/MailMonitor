#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]
//! MailMonitor desktop application.

mod about;
mod account_editor;
mod account_form;
mod account_wizard;
mod accounts_window;
mod agents_window;
mod app;
mod columns;
mod composition;
mod config_updater;
mod connection_tester;
mod demo;
mod diagnostics;
mod dialogs;
mod display;
mod host;
mod import_window;
mod locale;
mod main_view;
mod message_rows;
mod message_window;
mod native;
mod navigation;
mod notification_service;
mod oauth_registrations;
mod oauth_store;
mod planner;
mod popup;
mod preview;
mod rules_apply;
mod rules_editor;
mod rules_paste;
mod rules_text;
mod rules_window;
mod settings_form;
mod settings_transfer;
mod settings_window;
mod shell;
#[cfg(test)]
mod shots;
mod sign_in;
mod strings;
mod ui;
mod update_monitor;
mod webview;
mod windows;

use mailmonitor_core::clock::SystemClock;
use mailmonitor_infrastructure::{
    logging::FileLog,
    paths::{PORTABLE_FLAG_FILE, PathError},
};
use mailmonitor_platform::{installer, product, single_instance::SingleInstanceGuard, startup::StartupOptions};
use shell::StartupFailure;
use std::{cell::Cell, process::ExitCode, rc::Rc, sync::Arc};
use strings::{tr, trf};
use tracing_subscriber::layer::SubscriberExt;

/// Exit codes: 0 normal (also when another instance was activated), 1 startup failure, 2 data folders not available or (portable
/// copy) not protectable, 3 configuration not loadable.
fn main() -> ExitCode {
    let arguments: Vec<String> = std::env::args_os().skip(1).map(|a| a.to_string_lossy().into_owned()).collect();
    // Must stay first: for a call of the setup program the process ends here.
    let installed = installer::run_hooks(&arguments);
    let options = StartupOptions::parse(&arguments);
    strings::set_language(strings::resolve_language(None, &locale::ui_language()));

    let runtime = match tokio::runtime::Builder::new_multi_thread().worker_threads(2).enable_all().build() {
        Ok(runtime) => runtime,
        Err(_) => return ExitCode::from(1),
    };
    // Tasks on the UI thread use timers, sockets and `spawn_blocking` of this runtime.
    let entered = runtime.enter();
    let exit_code = Rc::new(Cell::new(0));

    let paths = match composition::resolve_paths() {
        Ok(paths) => paths,
        Err(error) => {
            // There is no log yet: its folder is one of those that cannot be used.
            let (title, message) = match &error {
                PathError::PortableDataProtection { directory, .. } => (
                    tr("Startup_PortableUnprotectedTitle"),
                    trf("Startup_PortableUnprotectedMessage", &[&directory.display().to_string(), PORTABLE_FLAG_FILE]),
                ),
                _ => (tr("Startup_DataDirectoriesTitle"), tr("Startup_DataDirectoriesMessage").to_owned()),
            };
            shell::show_failure(StartupFailure { title: title.to_owned(), message, exit_code: 2 }, exit_code.clone());
            let _ = slint::run_event_loop_until_quit();
            return ExitCode::from(2);
        }
    };

    match FileLog::new(
        &paths,
        options.log_level.as_tracing().into(),
        mailmonitor_security::redaction::redact,
        Arc::new(SystemClock),
    ) {
        // The redacting file is the only place where log lines go.
        Ok(log) => {
            let _ = tracing::subscriber::set_global_default(tracing_subscriber::registry().with(log));
        }
        Err(_) => eprintln!("{}: the log file cannot be written.", product::PRODUCT_NAME),
    }
    log_panics();
    if installed && paths.executable_directory().join(PORTABLE_FLAG_FILE).exists() {
        tracing::warn!(
            "{PORTABLE_FLAG_FILE} is ignored in an installed copy: uninstalling would delete the data in the program folder"
        );
    }

    // Development builds can run beside an installed copy.
    let test_instance = if cfg!(debug_assertions) { std::env::var("MAILMONITOR_TEST_INSTANCE").ok() } else { None };
    let mut guard = match SingleInstanceGuard::acquire(test_instance.as_deref().unwrap_or(product::PRODUCT_NAME)) {
        Ok(guard) => guard,
        Err(error) => {
            tracing::error!(error, "The check for a running instance failed");
            return ExitCode::from(1);
        }
    };
    if !guard.is_first_instance() {
        tracing::info!(activated = guard.signal_first_instance(), "Another instance is already running");
        return ExitCode::SUCCESS;
    }
    if let Err(error) = guard.start_listening(|| ui::post(shell::activate)) {
        tracing::warn!(error, "Later instances cannot activate this one");
    }

    shell::start(paths, options, exit_code.clone());
    if let Err(error) = slint::run_event_loop_until_quit() {
        tracing::error!(%error, "The user interface failed");
        exit_code.set(1);
    }
    drop(entered);
    runtime.shutdown_timeout(std::time::Duration::from_secs(2));
    tracing::info!("Process exiting");
    ExitCode::from(exit_code.get())
}

/// A panic goes to the log; its text is written by this program and passes the redaction like every line.
fn log_panics() {
    let previous = std::panic::take_hook();
    std::panic::set_hook(Box::new(move |info| {
        tracing::error!("Panic: {info}");
        previous(info);
    }));
}
