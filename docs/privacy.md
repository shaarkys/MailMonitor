# Privacy

Status: design baseline, 2026-12-09. IMAP, POP3 and OAuth sign-in are implemented since; Microsoft Graph and the Gmail API are not. This document describes the privacy design that all provider integrations must follow. Update it whenever data handling changes.

## 1. Principles

MailMonitor is **local-first** (spec §19):

- No application account and no registration.
- No telemetry, analytics, crash reporting or usage statistics. Any future telemetry must be explicit opt-in and documented here first.
- No advertising and no subscription infrastructure.
- No cloud backend: the app never sends your mail, metadata or credentials to servers run by the MailMonitor project. It talks directly to your mail providers.
- No automatic upload of diagnostics. Diagnostic reports are exported only when you ask, and they are sanitized.
- No AI-based processing of email in the app. A rule can hand selected new messages over to an agent you chose, but only after you allowed it ("Handing messages over to agents" below). ChatGPT Dots can be connected.
- Only the data needed for monitoring is stored, and you can delete it.

## 2. Data inventory

| Data | Where it is stored | Protection | Notes |
| --- | --- | --- | --- |
| Account configuration: display name, provider, email address, user name, server host and port, TLS mode, monitored folders, intervals, notification preferences, colour, rule assignments | Versioned JSON configuration file in the app data directory | File-system permissions of your user profile. Not encrypted. | Contains no passwords or tokens, only opaque secret references. |
| Rules, UI layout, general preferences | Same JSON configuration file | As above | Rules may contain addresses or keywords you entered. |
| Passwords, app passwords, OAuth refresh tokens | Files in the app data directory, encrypted by Windows (DPAPI) for your user account | Protected by the operating system | Never written to configuration, database or logs. See [security/credential-storage.md](security/credential-storage.md). |
| Microsoft sign-in | With the Windows account broker: held by Windows itself. With the browser: a refresh token, stored like passwords | OS protected | |
| Access tokens, authorization codes, PKCE verifiers | Process memory only | Short-lived | Never persisted by MailMonitor. |
| Message metadata: provider message ID, folder or label, subject, sender name and address, recipients where needed by rules, received time, size, read and flag state, attachment indicator | Local SQLite database in the app data directory | File-system permissions only. **The database is not encrypted.** | Needed for the message list, search, rules and change detection. |
| Synchronization cursors (delta links, history IDs, UIDVALIDITY/modseq) | SQLite | As above | Opaque provider state. |
| Notification ledger (which messages were already announced) | SQLite | As above | Prevents duplicate notifications after restarts. |
| Local annotations (highlight, categories, matched rules, last operation state) | SQLite | As above | Local only, never sent to the server. |
| Local read state and "new" flag of each cached message | SQLite | As above | Whether you read or marked a message in this app and whether it is still new. Sent to the server only when you use Mark read/unread on an account that allows it, or enabled "Also mark as read on the server" for viewing. |
| Rule history and executed-action ledger | SQLite | As above | Time, rule, account, message key, action, outcome and the subject truncated to 120 characters. Never bodies or addresses. At most 5000 history entries, kept 30 days. The ledger also stores a one-way SHA-256 hash of Message-ID, sender address and subject, so a rule does not act again on a message that returns under a new key. |
| Messages waiting for an agent, and the history of handovers | SQLite | As above | Only when you turned handing over on. While a message waits (at most 24 hours): name and address of the sender, subject with recognized codes masked, time of receipt. For a Dot they stay until it has read the message (then 30 more minutes), at most 24 hours. They are deleted when it was sent, failed, was cancelled or expired. Text and attachments are never stored. The password and the subscriptions of the connection to ChatGPT are in the credential store. The history keeps time, rule, account, agent and result for 30 days, never the content. |
| Account status (last attempt, last success, sanitized last error) | SQLite | As above | |
| Message bodies and attachments | **Not stored persistently by default.** Fetched on demand for preview and kept in memory. | | Saved to disk only when you explicitly export a message as `.eml` to a location you choose. |
| Log files | `logs` folder in the app data directory, rolling | File-system permissions | Never contain passwords, tokens, authorization codes or headers, or message bodies. Real email addresses are not logged unless an explicit diagnostic option allows it. See [security/data-retention.md](security/data-retention.md). |
| Configuration backups (previous version kept on each save; manual exports you create) | App data directory; exports wherever you save them | File-system permissions | Same content class as the configuration: no secrets. |

App data directory: the per-user application data folder of the operating system (on Windows under `%LOCALAPPDATA%`), named after the configured product name. In portable mode (the portable ZIP: a `portable.flag` file next to the executable) the data lives in the application folder instead. The exact paths of each build are shown in the diagnostics screen once it exists and are recorded in [implementation-status.md](implementation-status.md).

### Metadata is sensitive

Even without message bodies, the local cache and logs can reveal a lot: who writes to you, subjects (which often contain personal, financial or medical details), when you receive mail, and which accounts you own. Treat the app data directory as confidential:

- keep it inside your user profile, protected by your OS account and disk encryption (BitLocker, FileVault, LUKS);
- do not copy it to shared or synced locations;
- use the cache retention setting and "delete local data" when you stop using an account or the app.

Standard SQLite is **not encrypted**, and MailMonitor does not claim otherwise. An optional encrypted metadata database may be evaluated later (backlog D17).

### Rules that read message bodies

A rule condition on the message text (PopMan "Message") needs the body. MailMonitor downloads a body for this only when an enabled rule for that account has such a condition, and only for messages up to a size limit (default 256 KiB, at most 50 per run: a sync cycle, an on-demand rule run, or the check before a notification for messages whose sync was cancelled). Bodies are never downloaded from a disabled account, after a failed sync, during the background re-evaluation after a rule change, or by the rule test in the rules window. The download does not mark the message as read (IMAP `BODY.PEEK`, POP3 `RETR`). At most 64 KiB of plain text is extracted, kept in memory only and never written to disk, logs or the rule history. You can turn this off with `ruleExecution.allowBodyFetchForRules = false`; body conditions then never match. Details: [architecture/rules.md](architecture/rules.md).

### Handing messages over to agents

A rule can hand a new message over to an agent outside of the app ([ADR 0023](adr/0023-handing-messages-to-agents.md)). It is off by default and needs the main switch, your permission for the account and your permission for the rule. A changed rule or account needs a new permission. The agent gets the name and address of the sender, the subject with recognized codes and passwords masked, and the time of receipt. It gets the text of the message or attachments only if you chose that in the rule; they are downloaded when the agent asks for them and are not stored. The text is masked like the subject, attachments are passed unchanged. The masking cannot recognize everything. These data are then processed by the provider of the agent under its own terms.

**ChatGPT Dots** ([ADR 0024](adr/0024-chatgpt-dots.md)): ChatGPT subscribes through the OpenAI tunnel. You download its program and choose it; MailMonitor starts it while handing over is on. Your OpenAI key is in the secret store and is passed only to this program, which connects to OpenAI by itself. When a rule matches, the app sends an event with random IDs only to the address that ChatGPT gave, over HTTPS. The Dot then reads the sender, subject and time, and what else the rule allows, through the tunnel. OpenAI processes these data. Without a Dot, or while handing over is off, the app neither listens nor sends anything. The demo mode also has a demo agent, which sends nothing. Accounts that sign in at Google are excluded (section 5).

## 3. Network destinations

MailMonitor connects only to the following destinations. Every connection uses TLS with certificate and host-name validation.

| Destination | When | What is sent |
| --- | --- | --- |
| Your IMAP or POP3 servers (host and port you configured or confirmed) | Synchronization, connection tests, previews, operations you trigger | Your login and credentials or OAuth token (after TLS is established), protocol commands. Only metadata is fetched during background monitoring. |
| Microsoft Graph (`graph.microsoft.com`) and Outlook IMAP/POP (`outlook.office365.com`) | Microsoft accounts | OAuth access token for that resource only, API requests |
| Microsoft identity platform (`login.microsoftonline.com` and related Microsoft sign-in hosts), via the system browser or the Windows broker | Sign-in and token refresh | OAuth requests. You type your password only into Microsoft's own sign-in UI, never into MailMonitor. |
| Gmail API (`gmail.googleapis.com`) and, in advanced mode, Gmail IMAP/POP (`imap.gmail.com`, `pop.gmail.com`) | Google accounts | OAuth access token for that resource only, API requests |
| Google identity (`accounts.google.com`, `oauth2.googleapis.com`, `openidconnect.googleapis.com`) via the system browser | Sign-in, token refresh, token revocation when you remove an account | OAuth requests |
| User-configured OAuth endpoints (advanced mode) | Accounts you configure with your own registration | OAuth requests to the endpoints you entered (HTTPS only) |
| Account autoconfiguration (planned, Phase 2): your mail domain's autoconfig/autodiscover hosts and DNS SRV records | Only when you run "find settings" in the account wizard | Your email **domain**. The full address is sent only if you opt in. |
| Mozilla ISPDB (`live.thunderbird.net`) (planned) | Only if you enable the opt-in setting | Your email domain |
| GitHub (`api.github.com`), the public release list of MailMonitor | When you choose Help > Check for updates, or once a day if you turn that on (off by default) | An anonymous request with the product name. No version, account or identifier. GitHub sees your IP address, as any website does. |

The installer and the application contain the Velopack library, but it is used only for the uninstall step and makes no connection. An installed copy keeps a small technical log of it in `%LOCALAPPDATA%\velopack` (program paths and versions, no mail data); a portable copy does not.

The app makes no other network connections: no analytics, no crash reporting, and no remote content from email messages unless you ask for it (next paragraph). The optional formatted view uses the WebView2 component of Windows with its network access blocked and in private mode; its working files are in the `FormattedView` folder of the app data. Links in messages are opened in your browser only after you click them and confirm the shown destination.

**Pictures from the internet.** A formatted message can refer to pictures on servers chosen by its sender. They are loaded only when you click "Load pictures" in the message, or automatically if you turn that on in Settings > Reading (off by default, never in junk folders). The sender can then see that you opened the message, when, and your IP address. MailMonitor sends no cookies, account data or application name with these requests and does not save the pictures. Details: [ADR 0018](adr/0018-remote-pictures.md).

The system browser used for sign-in is a separate program with its own privacy settings. MailMonitor does not read browser data.

## 4. Your control over data

- **Remove an account:** stops monitoring, deletes the account's stored secrets, its Microsoft or Google sign-in, its cached metadata and status, and its configuration entry. For Google you can also revoke the grant. Details: [security/data-retention.md](security/data-retention.md) §6.
- **Clear or rebuild the cache:** deletes local metadata. The server mailbox is not changed.
- **Delete all local data:** removes configuration, cache, logs, backups and all secrets owned by the app.
- **Export settings (File menu):** produces a file without passwords, sign-ins, the OpenAI key, tunnel and permissions for agents. It contains your addresses, servers and rules, so keep it private.
- **Import settings (File menu):** adds accounts, rules and agents and changes no existing ones. The settings before the import are copied to `settings.json.before-import-<time>`, which also contains no secrets.
- **Diagnostic export:** sanitized. Review it before you share it.
- **Notifications:** you can hide subject and sender on the lock screen.

## 5. Obligations for public distribution

These obligations apply to the project when it ships application-owned OAuth registrations ("standard mode"). They do not change what the app does on your device, but they bind how the project may use Google and Microsoft user data. Developers who build with their own registrations take on the same obligations for their registrations.

### Google API Services User Data Policy and Limited Use

The Gmail scopes the app uses (`gmail.readonly`, `gmail.modify`) are **restricted scopes**. Before public release the project must (see [authentication/google.md](authentication/google.md) §5.3):

- publish a privacy policy on the verified homepage domain that discloses how the application accesses, uses, stores and shares Google user data, and keep it consistent with this document;
- comply with the [Google API Services User Data Policy](https://developers.google.com/terms/api-services-user-data-policy), including the **Limited Use** requirements:
  - use Gmail data only to provide user-facing features of the app (monitoring, preview, management, rules);
  - do not transfer the data to others, except as the policy allows (for example to comply with law, or as part of a merger with user notice);
  - do not use the data for advertising, including retargeting or personalized ads;
  - do not let humans read the data, except with the user's affirmative consent for specific messages, for security purposes, to comply with law, or for internal operations on aggregated and anonymized data;
  - do not use the data to determine creditworthiness or for lending;
- include the Limited Use disclosure statement required by Google in the privacy policy or on the homepage;
- request only the minimum scopes and justify each one; complete brand and restricted-scope verification; plan for the annual security assessment (CASA) unless Google confirms it does not apply to a backend-less desktop client (UNVERIFIED).

Handing messages over to agents therefore refuses every account that signs in with OAuth anywhere except at Microsoft. Any future feature that sends Gmail data off the device (cloud sync, telemetry with content, AI services) would bring the app into stricter scope and is excluded by the local-first principle.

### Microsoft APIs

For Microsoft accounts the project must:

- comply with the [Microsoft APIs Terms of Use](https://learn.microsoft.com/legal/microsoft-apis/terms-of-use) and the Microsoft identity platform terms accepted when registering and verifying the app;
- publish a privacy statement URL and terms of service URL in the app registration (Branding & properties) and complete publisher verification before public release ([authentication/microsoft.md](authentication/microsoft.md) §3 and §6.1);
- use only delegated permissions (`Mail.Read`, `Mail.ReadWrite`, and the IMAP/POP scopes only where used), never application permissions or send permissions;
- respect tenant administrators' decisions (consent policies, Conditional Access) and never work around them.

The exact wording of both providers' terms must be re-checked at release time; this section is a summary, not legal advice.
