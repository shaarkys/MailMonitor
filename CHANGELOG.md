# Changelog

All notable changes to this project are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project intends to use [Semantic Versioning](https://semver.org/spec/v2.0.0.html) from its first release on.

## [Unreleased]

## [0.2.0-beta.9] - 2027-01-02

### Added

- "Apply rules to selected messages" also hands the messages over to the agent of a rule, including messages that are not new or were handed over before. It shows the agent and the number of messages and asks first.

### Known limitations

- Handing over selected messages is covered by automated tests, but was not yet tried with a real agent.

## [0.2.0-beta.8] - 2027-01-02

### Added

- The test of a rule can cover the accounts of the rule. This is the default; all accounts and single accounts can still be chosen.
- The rule editor shows "and" or "or" between conditions and groups.

## [0.2.0-beta.7] - 2027-01-01

### Changed

- After a message is marked for deletion, the next message in the list is selected.
- The button that marks messages for deletion is called "To delete" and has its own icon. The trash can is only on commands that delete.

## [0.2.0-beta.6] - 2027-01-01

### Added

- Rules can also act on messages that are already in the list: on new messages only (as before), on new and all unread messages, or on all messages. The wider choices work after the next check for mail and then about once an hour.
- Rule action "Delete permanently", with its own authorization and warning. A rule that deletes permanently, or that moves messages you already have, asks once more before it starts to work.
- "Apply rules to selected messages" in the context menu and the Message menu. It shows how many messages would be moved or deleted and asks first.
- A search field above the list of rules. Pointing at a rule shows all its conditions and actions.

### Changed

- Gmail over IMAP: Shift+Delete deletes permanently. MailMonitor moves the messages to the Trash of Gmail and deletes exactly these messages there, because elsewhere Gmail may only archive them.
- A rule does not move or delete a message while an earlier rule that might protect it, stop the processing or move it cannot be decided, because the text of the message is unavailable or a regular expression took too long.

### Fixed

- The choice "Show all rules" in the rule history is remembered.

### Known limitations

- Permanent deletion at Gmail and the new choices of the rules were tested with simulated servers and demo mail, not with a real account.
- Gmail over POP3 still cannot delete permanently.

## [0.2.0-beta.5] - 2026-12-31

### Fixed

- Closing a message, the settings or another window returns to MailMonitor. Before, another program could come to the front instead.
- Deleted messages disappear from the list at once instead of after the next check for mail. Those that the server does not confirm come back with their state.
- "Delete marked" and "Unmark all" are available only when messages are marked.

### Known limitations

- The changes to deleting were tried with demo mail. A deletion that a real mail server refuses was not tried yet.

## [0.2.0-beta.4] - 2026-12-31

### Added

- Handing selected new messages over to ChatGPT Dots: a rule can notify a Dot, which then reads the sender, subject and time of receipt and does what you prepared in ChatGPT. A rule can also allow the text of the message and its attachments. The status bar shows whether ChatGPT is connected. It works only while the computer, MailMonitor and the tunnel run. Off by default, with permissions per account and per rule and a history. It needs the tunnel program of OpenAI, which you download and set up once (Tools > Handover to agents); MailMonitor then starts and ends it by itself. Guide: [English](https://github.com/shaarkys/MailMonitor/blob/main/docs/agents.md), [česky](https://github.com/shaarkys/MailMonitor/blob/main/docs/agents.cs.md).
- Export and import of all settings (File menu) for another computer or as a backup. The file contains no passwords, sign-ins or OpenAI key. The import only adds accounts, rules and agents, and copies the earlier settings first.

### Changed

- The message cache has a new format. An earlier version of the application cannot read it and downloads the message list again.

### Known limitations

- The handover was tried with a real Dot and demo mail, with sender, subject and time only. Text and attachments with a real Dot, and running for more than a day, were not tried yet.
- Moving the settings to a second computer was not tried yet; export and import were tried on one.

## [0.2.0-beta.3] - 2026-12-30

### Added

- German, Spanish, French, Italian, Dutch, Polish and Russian (Settings > Appearance > Language, or automatically from Windows). The texts were translated by AI; corrections are welcome.

## [0.2.0-beta.2] - 2026-12-30

### Added

- "Open mail program" in the toolbar, the File menu and the tray menu (Ctrl+M) starts the default mail program of Windows. Settings > Reading can name another program.

### Changed

- The search box becomes narrower in small windows, so that all toolbar buttons stay visible.

### Fixed

- A click on the new-mail popup or the tray icon brings the main window to the front, also after it was minimized into the tray. It could stay behind the windows of other programs.

### Known limitations

- Google sign-in is tested only with simulated servers. POP3 sign-in and receiving were confirmed with a real server; deleting over POP3 was not.

## [0.2.0-beta.1] - 2026-12-29

### Added

- "Sign in with Microsoft" works without registering a client ID yourself: the download now contains the application's own one. Microsoft shows the application as "unverified", and a company or school may require its administrator's approval first.

### Changed

- MailMonitor is now a native program written in Rust. Compared with 0.1.0-beta.6 on the same computer, it needs about 15 MB of memory in the tray instead of 158 MB and starts in 0.2 instead of 2.8 seconds; the installer has 25 MB instead of 67 MB ([measurements](docs/benchmarks.md)). It has the same functions and uses the same accounts, rules, settings and stored messages: install it over the old version.
- Some Microsoft accounts ask for one new sign-in after the update: those signed in through the browser, and probably personal ones.
- Rules with regular expressions that use balancing groups or conditionals, two rare .NET features, are shown as invalid and never match.
- "Group by folder" for All accounts shows the account behind the folder, such as "Inbox (Work)".
- Sharper icons in the menus. The separators between the buttons are visible in the dark theme too.

### Known limitations

- New in this version and tested only with simulated servers: POP3 and Google sign-in. IMAP and Microsoft sign-in were tried with real accounts. If something fails, the previous version can be installed over this one.

## [0.1.0-beta.6] - 2026-12-24

### Changed

- A click on a message in the new-mail popup opens the main window with that message selected in the list, instead of a separate message window. The other new messages are in the same list; if they belong to several accounts, All accounts is shown.

## [0.1.0-beta.5] - 2026-12-24

### Added

- "Group by account" and "Group by folder" for All accounts, in its right-click menu. With both on, every account heading contains its folders.
- Settings > Reading has an option to show messages formatted (HTML). It is the same choice as the switch in the preview, which is now called "Formatted (HTML)".
- Pictures from the internet in formatted messages: "Load pictures" in the message, or automatically with an option in Settings > Reading. Off by default, because the sender can see that you opened the message. Never automatic in junk folders.
- Buttons for the most used message commands above the preview. View > "Message actions above the preview" hides them.

### Fixed

- Messages of IMAP accounts (Gmail, Outlook and others) could often not be moved to the Trash ("The account does not support this operation"), and the application signed in to the server far more often than needed. Both came with beta 4.
- The text view of newsletters and shop messages started with a large empty area. Runs of empty lines are now shown as one.

## [0.1.0-beta.4] - 2026-12-24

### Added

- Formatted view of messages: the "Formatted" switch in the preview and in the message window shows colours, tables and the pictures contained in the message. Pictures from the internet stay blocked and scripts never run. Text remains the default, and the choice is remembered. Needs WebView2, which is part of Windows 11.
- Folders can be excluded when an account monitors all folders: right-click a folder or one of its messages, or use Accounts > Folders, where it can also be undone.
- "Group by folder" for an account, in its right-click menu and in Accounts.
- "Check now" in the right-click menu of an account, a folder and All accounts.

### Changed

- Accounts are easier to tell apart: a gap and a band in the account colour in the account list, and coloured tabs. Turning account colours off in the settings also removes the bands.
- With account tabs, the Folder column appears by itself when an account shows messages of several folders.

### Fixed

- In a small window the preview covered the message list. The preview and the account list now become smaller, and get their size back when the window grows.
- With all folders monitored, a second trash folder, such as "Trash" next to the server's own "Deleted Items", was shown although Trash was turned off. The same applied to junk, sent and drafts folders and to subfolders of the trash.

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
