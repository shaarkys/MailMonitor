# Thunderbird to MailMonitor account import

> Written for the earlier .NET version. The rules and behavior described here also apply to the current program; names of .NET libraries, types
> and source files refer to the branch [`dotnet`](https://github.com/shaarkys/MailMonitor/tree/dotnet). Current libraries: [dependencies](../architecture/dependencies.md).

Status: implemented (Phase 5, settings import) on 2026-12-13. Static and unit-test verified with synthetic fixtures only.
It has **not** been checked against profiles written by a real Thunderbird installation. The desktop import wizard
is not built yet; the API is described in section 7.

Binding rules: spec sections 10 (no plaintext), 11 (credential storage), 12 (migration principles, applied to
Thunderbird as well) and 18 (synthetic fixtures only). The policy defaults of
[ADR 0012](../adr/0012-popman-migration-policy.md) apply to Thunderbird too. The importer brings over settings only,
never passwords or tokens, and always requires TLS.

Format facts come from Mozilla's public source and documentation (`modules/libpref` grammar, `mailnews.js` defaults,
`nsMsgSocketType` / `nsMsgAuthMethod` constants, `profiles.ini` / `installs.ini` layout). No Thunderbird code is copied.

---

## 1. Principles

1. One-way and **read-only**. Profile files are opened with `FileAccess.Read` and permissive sharing, so Thunderbird
   can keep running. Nothing in the profile is written, locked or copied.
2. **Only three files are ever opened:** `profiles.ini`, `installs.ini` (discovery) and the chosen profile's
   `prefs.js` (read). Tests check this through the `IImportFileSystem` abstraction.
3. Every byte is untrusted input (threat model T-IMPORT-1). Reads are size-capped, parsing is tolerant, values are
   validated, and nothing is evaluated.
4. Anything without a verified equivalent is reported. Nothing is silently reinterpreted.

## 2. Discovery

Only the current user's per-user folder is checked. Drives are never scanned.

| Platform | Folder holding `profiles.ini` |
|---|---|
| Windows | `%APPDATA%\Thunderbird` |
| macOS | `~/Library/Thunderbird` |
| Linux | `~/.thunderbird` |

- `profiles.ini`: `[ProfileN]` sections with `Name`, `IsRelative`, `Path` and `Default`. `IsRelative` is assumed
  to be `1` when it is absent.
- The installation default comes from `[Install<hash>] Default=` in `profiles.ini` or in `installs.ini`. It takes
  precedence over the legacy `Default=1` flag. The default profile is listed first.
- A profile is offered only when its folder contains `prefs.js`.
- **Path safety:** a relative path must not be rooted or contain `..`. An absolute path must be fully qualified. UNC
  and `//` paths are rejected, as are control characters and paths over 1024 characters. A crafted `profiles.ini`
  therefore cannot point the importer at a network share or outside the profile root.
- Limits: `profiles.ini` / `installs.ini` 256 KiB each, at most 100 profiles.
- The user can also choose a profile folder directly (`ImportSourceLocation.ForThunderbirdProfile`).

## 3. `prefs.js` parsing

`prefs.js` is JavaScript-looking, but it is parsed as **data**, never executed. It goes through a strict tokenizer
that follows the libpref grammar:

- Statements: `user_pref(name, value);`, `pref(...)` and `sticky_pref(...)`, with an optional trailing `sticky` /
  `locked` attribute. The last assignment wins.
- Values: strings in single or double quotes (escapes `\" \' \\ \n \r \xNN \uNNNN`), 32-bit integers (optionally
  signed) and `true` / `false`.
- Comments: `#`, `//` and `/* */`.
- On a syntax error, the parser skips to the next `;` as libpref does and counts the error. If the count is non-zero,
  the plan gets a `SourceParseErrors` notice. The parser never throws for the file as a whole.
- Limits: file size 16 MiB and at most 200,000 preferences (beyond that the plan gets a `SourceLimitExceeded`
  notice). The file must be valid UTF-8, with an optional BOM. Otherwise the read fails with `SourceBinaryContent`.

## 4. Account mapping

| Preference | Use |
|---|---|
| `mail.accountmanager.accounts` | Comma-separated account keys, in order. Keys must be short ASCII identifiers. |
| `mail.accountmanager.defaultaccount` | The default account is listed first and gets an `AccountIsDefault` notice. |
| `mail.account.<acc>.server` | Server key. Accounts with no server (identity-only) are skipped. |
| `mail.account.<acc>.identities` | The first identity's `mail.identity.<id>.useremail` becomes the e-mail address. |
| `mail.server.<srv>.type` | Only `imap` and `pop3` are imported. `none` (Local Folders) is skipped with one info notice. Any other type, such as `rss`, `nntp` or extension types, is listed as unsupported. |
| `.hostname` | Validated by the shared account builder. A `host:port` value with exactly one colon is split, as Thunderbird does. |
| `.port` | If it is missing, the protocol's default for the chosen security is used. Out-of-range values fall back to the default and mark the account for review. |
| `.socketType` | `3` becomes implicit TLS. `2` becomes STARTTLS required. `0` (plaintext, the default in `mailnews.js`), the removed `1` ("STARTTLS if available") and unknown values become **STARTTLS required**, marked `SecurityUpgraded`. If the port is the protocol's implicit-TLS port (993/995), it becomes implicit TLS instead. When an upgrade results in STARTTLS, the draft also offers an implicit-TLS `Alternative` on the standard port. |
| `.authMethod` | `3` (cleartext password, which is safe inside TLS) and `4` (encrypted password) become a password account with "password required". `10` (OAuth2) becomes an OAuth binding (section 5). Any other value (Kerberos/GSSAPI, NTLM, TLS certificate, ...) becomes a password account marked for review, with an `AccountAuthMethodUnsupported` notice. |
| `.userName` | Login name. It is also used as the e-mail address when it is a valid address and the identity has none. |
| `.name` | Display name. Control and bidi characters are removed and the length is bounded. |
| `.check_time` | Poll interval in minutes (default 10), clamped to MailMonitor's supported range with a notice. |
| `.check_new_mail` = `false` | `AccountAutoCheckDisabled` info notice. The account is still imported. |
| `.check_all_folders_for_new` = `true` (IMAP) | Not mapped: MailMonitor monitors the Inbox (spec default). An `AccountAllFoldersCheckNotMapped` notice tells the user to choose folders after import. |
| `.deferred_to_account` (POP3 "global inbox") | `AccountDeferredToOtherAccount` info notice. The account is still imported as an independent POP3 account. |

All imported accounts are `AccessMode.ReadOnly` and are imported enabled. At most 500 accounts are read.

## 5. Provider binding (shared with the PopMan importer)

`ImportAccountBuilder` handles both sources the same way:

- **Microsoft** hosts (`*.office365.com`, `*.outlook.com`, `*.hotmail.com`, `*.live.com`, or any host the preset
  catalog marks as OAuth-only) become an OAuth account. It is bound to the application's `microsoft` registration
  with `Kind = OAuth2` and `ProviderAccountId = null` (sign-in required). The preset is `outlook-com` for consumer
  domains and `microsoft-365` otherwise. Password login is never offered for these hosts.
- **Gmail** (hosts ending in `gmail.com` or `googlemail.com`) becomes, per [ADR 0007](../adr/0007-gmail-imap-pop-oauth-scope.md)
  Standard mode, a **Gmail API** account bound to the `google` registration (sign-in required). An IMAP/POP3
  app-password variant is offered as the `Alternative`. If there is no e-mail address, only the app-password variant
  is possible.
- When the registry is known and lacks the required registration, the account is marked for review and the plan says
  so. (`docs/authentication/developer-setup.md` explains how to provide one.)
- Thunderbird OAuth2 (`authMethod = 10`) on any other host cannot be honoured, because MailMonitor has no
  registration for it. The account is imported as a password account and marked for review.
- Thunderbird's own OAuth tokens and client registration are never read or reused.

## 6. What is never read, and why

- **`logins.json` and `key4.db`** (saved passwords and OAuth refresh tokens) are **never opened**. Decrypting them
  would make MailMonitor a credential-extraction tool (threat model T-IMPORT-2). It would also require Thunderbird's
  NSS key store and, if one is set, its primary password. Refresh tokens are bound to Thunderbird's own client ID,
  and spec 12 forbids reusing them. Every imported account therefore starts with "password required" or "sign-in
  required". The plan always carries a `SourcePasswordsNotImported` notice. `SourceHadSavedPassword` is `null`
  (unknown) for Thunderbird.
- No other profile file is read: no mail stores (`Mail/`, `ImapMail/`), `msgFilterRules.dat`, address books,
  `cert9.db`, `extensions` or `user.js`. Thunderbird message filters are **not imported**. The format is not
  documented as a stable interface, and its semantics differ from MailMonitor rules.
- Global Thunderbird preferences such as notifications and UI language are not mapped (no `GeneralSettings`
  proposal).

## 7. API (for the desktop wizard)

Contracts are in `src/MailMonitor.Core/Import`. The implementation is in `src/MailMonitor.Infrastructure/Import` and
is registered by `services.AddMailMonitorImport()`.

1. Call `IImportService.DiscoverAsync` to get candidate locations (PopMan and Thunderbird) and source-level notices.
2. Call `IImportService.ReadAsync(location, options)` to get an `ImportPlan`: account drafts with notices, status
   (`Ready` / `NeedsReview` / `Duplicate`), `RequiresPassword` / `RequiresSignIn`, an optional `Alternative`,
   unsupported items and source fingerprints. It writes nothing.
3. Call `IImportService.ApplyAsync(plan, selection)`. `ImportSelection.Defaults(plan)` selects all non-duplicates.
   The source is re-read and its SHA-256 fingerprint compared; a change raises `ImportSourceChangedException`.
   Everything is committed in one configuration save through `IImportTarget` (`ConfigurationImportTarget`). The
   desktop composition root must supply the shared configuration write gate and the application account validator.
4. Notices carry stable codes (`ImportNoticeCodes`) and non-secret arguments for localized presentation.

## 8. Duplicates and idempotence

- An account's identity is its protocol, host (trimmed, trailing dot removed, lower-case) and login (`ImportAccountIdentity`).
  Drafts that match an existing account or an earlier draft in the same plan get the `Duplicate` status and are
  skipped by default. `ImportDuplicateAction.AddAsNew` imports one anyway on explicit request.
- Provenance is kept in a separate ledger, `import-ledger.json`, next to the configuration. It stores only SHA-256
  hashes of identities, the target IDs and timestamps. It never stores hosts, user names, addresses or rule text.
  The configuration schema and `AccountSettings` are **unchanged**. Ledger entries whose target account was deleted
  are ignored. A corrupt or unreadable ledger is treated as empty, and identity matching still prevents duplicates.

## 9. Tests

The tests are in `tests/MailMonitor.Infrastructure.Tests/Import/ThunderbirdImportTests.cs` and
`ImportServiceTests.cs`. They use synthetic `profiles.ini`, `installs.ini` and `prefs.js` only, with reserved
domains and no secrets. They cover:

- literal and escape parsing, comments, malformed statements and garbage;
- relative, absolute, UNC and traversal profile paths, and the installs.ini default;
- the platform folders;
- the plaintext-to-TLS upgrade, including the implicit-TLS port case;
- Microsoft and Google OAuth binding, and OAuth on an unknown host;
- unsupported server types;
- missing, invalid-UTF-8 and oversized `prefs.js`;
- the files opened (only `prefs.js`, even when `logins.json` and `key4.db` exist);
- logs containing counts only;
- an end-to-end apply into the JSON configuration store.

## 10. Open items

- Runtime check against profiles written by current Thunderbird releases (ESR 128/140) on a disposable machine.
- The desktop import wizard (UI, localization) is owned by the desktop work.
