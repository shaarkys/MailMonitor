# Changelog

All notable changes to this project are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project intends to use [Semantic Versioning](https://semver.org/spec/v2.0.0.html) from its first release on.

## [Unreleased]

## [0.1.0-beta.3] - 2026-12-24

### Added

- Help > Check for updates looks at the releases on GitHub, shows what is new and opens the download page. Settings > Updates can do it once a day (off by default); a newer version then appears in the status bar. Nothing is downloaded or installed by itself.
- A sound for new mail, chosen in Settings > Notifications, per account or in a rule. It uses the notification sounds of Windows and stays silent whenever the popup is held back. New: it is on by default.

### Fixed

- Settings, Accounts, Rules and other windows that were open when the main window went to the tray could not be opened again until a restart. They now come back with the main window, including edits that were not saved yet.
- A selected folder that no longer exists on the server made every check of the account fail. The other folders are now checked, and the account shows a warning.

## [0.1.0-beta.2] - 2026-12-24

### Added

- The new-mail popup follows Windows Do not disturb (newer Windows 11 versions). When it ends, or a full-screen app closes, one popup sums up what arrived meanwhile. Settings > Notifications has an option for each, also for the full-screen rule that was always on.
- The question before opening a link can be turned off, in the question itself or in Settings > Reading. Suspicious links always ask.

### Changed

- Clicking the tray icon while the main window is in view puts it back into the tray. A window behind other programs comes to the front first.
- New README with screenshots and a short guide to importing from PopMan.

### Fixed

- A server that did not answer in time was occasionally reported as a TLS failure instead of a timeout.

## [0.1.0-beta.1] - 2026-12-24

First preview. Windows x64 and ARM64. The development history before it is in the Git log.

### Added

- **Accounts:** IMAP and POP3 with SSL/TLS or STARTTLS. A wizard finds the server settings, tests the connection before anything is saved and stores the password encrypted by Windows. Several accounts with their own colour, checking interval and folders; new accounts are read-only until you allow changes.
- **Editing accounts:** server, port, security, user name and e-mail address can be changed and tested before saving. Another server always needs the password again. After a change of server or user name the mailbox is listed from scratch, without new-mail notifications.
- **Sign-in with Microsoft and Google** in the system browser or the Windows sign-in window. It needs a client ID ([how to get one](docs/authentication/developer-setup.md)).
- **Message list:** search, sorting, unread filter, account tree or tabs, safe plain-text preview and separate message windows. New and read messages are remembered across restarts.
- **New mail:** a small popup in the corner of the desktop that never takes the keyboard focus, a number on the tray icon, do-not-disturb hours, and an option to hide sender and subject.
- **Deleting:** move to the Trash, delete permanently, or mark messages and delete them together later. POP3 has no Trash, so deletion there is permanent.
- **Rules:** highlight, categorize, silence, flag, mark as read, protect, move or mark for deletion. New rules only simulate; you can test them on existing messages, see their history, and export or import them.
- **Import** of accounts and rules from PopMan, and of accounts from Thunderbird. Passwords are never imported.
- **Windows integration:** tray icon, start with Windows, installer for the current user without administrator rights, and a portable ZIP. Uninstalling keeps accounts and settings.
- English and Czech, light and dark theme.
- Open source under the MIT licence.

### Security

- No unencrypted connections, and no way to accept an invalid server certificate.
- Passwords and sign-in tokens are kept only in protected Windows storage, never in settings or log files. Without that storage nothing is saved.
- Messages are shown as plain text: no scripts, no remote images; links open only after you confirm them.

### Known limitations

- In daily use with IMAP, POP3 and Gmail (IMAP with an app password). Sign-in with Microsoft and Google has not been tried with real accounts yet.
- No update check: install a newer version over the old one.
- No native Windows notifications and no notification sounds.
- No sending of mail, and messages are not shown as HTML.
- Linux and macOS are not supported.
