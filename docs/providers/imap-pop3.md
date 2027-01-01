# IMAP and POP3 providers (MailKit)

> Written for the earlier .NET version. The rules and behavior described here also apply to the current program; names of .NET libraries, types
> and source files refer to the branch [`dotnet`](https://github.com/shaarkys/MailMonitor/tree/dotnet). Current libraries: [dependencies](../architecture/dependencies.md).

Status: design reference, implemented in Phase 2 by `MailMonitor.Providers.MailKit` (IMAP and POP3 in one project, ADR 0002). See [§10](#10-implementation-status-phase-2) for the implementation status and the decisions taken during implementation.
Verified against primary sources on 2026-12-09. Anything marked **UNVERIFIED** must be checked before you rely on it.

Related documents: `docs/providers/presets.md` (server settings), `docs/providers/autoconfig.md` (discovery), `docs/providers/gmail.md` and `docs/providers/microsoft-graph.md` (API providers, owned elsewhere). The OAuth token acquisition lives in the auth subsystem. This document only covers how an IMAP or POP3 provider *consumes* a token.

---

## 1. Package baseline

| Package | Version to use | Published | License | Source |
| --- | --- | --- | --- | --- |
| `MailKit` | **5.1.0** (pinned since 2026-12-13; was 5.0.0). Newest version on NuGet when re-checked 2026-12-13 (registration: published 2026-12-09T15:47:40Z, listed). | 2026-12-09 | MIT | https://api.nuget.org/v3-flatcontainer/mailkit/index.json, https://github.com/jstedfast/MailKit/blob/master/ReleaseNotes.md |
| `MimeKit.Core` (pinned directly; MailKit 5.1.0 depends on `MimeKit.Core >= 5.1.0`) | 5.1.0 | 5.1.0 published 2026-12-09 | MIT | https://api.nuget.org/v3-flatcontainer/mimekit.core/index.json |
| `MimeKit` (meta-package incl. S/MIME/PGP/DKIM) | not needed unless we verify DKIM/S/MIME | — | MIT | MimeKit ReleaseNotes 5.0.0 |

MailKit 5.0.0 and 5.1.0 ship a `net10.0` target (nupkg `lib/net10.0/MailKit.dll`). On `net10.0`, the only extra dependency besides `MimeKit.Core` is `System.Formats.Asn1 >= 10.0.0` (NuGet catalog entries for mailkit 5.0.0 and 5.1.0). Several MailKit source references below still point at tag 5.0.0; the behaviour they describe was not re-read line by line for 5.1.0 except where this section says so.

### 1.1 MailKit 5.0 breaking changes that affect this design

Source: https://github.com/jstedfast/MailKit/blob/master/ReleaseNotes.md, section "MailKit 5.0.0 (2026-11-10)". The NuGet package also contains `docs/PortingGuide.md`.

| Change in 5.0 | Consequence for us |
| --- | --- |
| `ImapCapabilities`/`Pop3Capabilities` are now **sealed set classes**. The flag enums were renamed `ImapCapability`/`Pop3Capability` and lost their `[Flags]` attribute. | Use `client.Capabilities.Contains(ImapCapability.Move)`, not `HasFlag`. Raw names: `client.Capabilities.Names`, `Contains(string)`, `GetValues("AUTH")`. To suppress an extension: `client.Capabilities.Disable(ImapCapability.X)`. |
| `EnableQuickResync()`/`EnableUTF8()` were replaced by `ImapClient.Enable(ImapFeatures)` / `EnableAsync`. | Use `client.Enable(ImapFeatures.QuickResync)`. Flags: `None`, `QuickResync`, `UTF8Accept`, `IMAP4rev2`. |
| `IMessageSummary.Size` is now `long?`. `Pop3Client.GetMessageSizes()` returns `IList<long>`. | Use 64-bit sizes everywhere in the domain model. |
| `MoveTo`/`CopyTo`/`Expunge(uids)`/`Store` now take request objects (`IMoveRequest`, `IExpungeRequest`, `IStoreFlagsRequest`). The old overloads are now extension methods in `IMailFolderExtensions`. | Either form compiles. Use the request objects when we need the `OnCompleted` callbacks, which report exactly what the server applied. |
| New `ImapClient.CreateIdleSession(ImapIdleOptions?)` returns an `ImapIdleSession`. | This is the preferred IDLE primitive (section 5.4). |
| `IMessageSummary.Folder` was removed. | Track the folder identity ourselves next to every summary. |
| `SaslMechanism.Create()` now throws `NotSupportedException`. `TryCreate()` was added. | Use `TryCreate` when building mechanisms dynamically. |
| `CommandException.ErrorType` / `IsTransient` were added. `ProtocolException.ErrorType` was added. `Pop3CommandException.ResponseCode` (RFC 2449/3206) was added. | Classify errors for retry and backoff without string matching. |
| `MailService` implements `IAsyncDisposable`. `DisposeAsync()` does **not** send LOGOUT/QUIT. | Always `await DisconnectAsync(true)` explicitly before disposing. This matters for POP3 commit (section 6). |

MailKit 5.1.0 (published on NuGet 2026-12-09T15:47:40Z, https://api.nuget.org/v3/registration5-gz-semver2/mailkit/5.1.0.json) is the pinned version since 2026-12-13. Before the move, advisories (GitHub Advisory Database: only GHSA-9j88-vvj5-vhgr, `< 4.16.0`), dependencies (`MimeKit.Core >= 5.1.0`, already pinned) and the release notes were re-checked; the provider suite passed 5 of 5 runs on 5.1.0. Changes relevant to us:

- "After STARTTLS, IMAP and SMTP now require a successful `CAPABILITY` … exchange … Authentication uses the capabilities received over TLS." Verified in the 5.1.0 source (`ImapClient.cs` and `AsyncImapClient.cs` at tag 5.1.0): after the handshake MailKit resets the capabilities, sends `CAPABILITY` and throws `ImapProtocolException` ("did not provide capabilities after STARTTLS") unless it is answered `OK`. Regression test: `ConnectionSecurityTests.Imap_CapabilityRefusedAfterStartTls_FailsAndSendsNoCredentials`. For POP3, 5.1.0 re-issues `CAPA` after `STLS` (`Pop3Client.cs` at tag 5.1.0) but does not require it to succeed (CAPA is optional, RFC 2449). The providers keep their own check after connecting (`IsSecure`, `IsEncrypted`, TLS 1.2/1.3) as defence in depth; it no longer depends on MailKit internals (section 2.1).
- **Behaviour change:** client-side `OrderBy.Arrival`/`ReverseArrival` now sort by `IMessageSummary.InternalDate` and throw `ArgumentException` if the summaries were fetched without `MessageSummaryItems.InternalDate`. `OrderBy.Index`/`ReverseIndex` keep the 5.0 order. The providers do not use client-side `OrderBy` (checked 2026-12-13); if local sorting by arrival is added, always fetch `InternalDate`.
- UIDVALIDITY truncation and header-name validation (see 5.2 and 5.3).

---

## 2. Connection and TLS policy (mandatory)

### 2.1 `SecureSocketOptions`

API: `ImapClient.Connect(string host, int port, SecureSocketOptions options, CancellationToken)` and `ConnectAsync`. `Pop3Client` has the same signatures. The semantics below are from the MailKit 5.0.0 XML docs (`lib/net10.0/MailKit.xml`).

| Value | MailKit semantics (quoted/condensed) | MailMonitor rule |
| --- | --- | --- |
| `SslOnConnect` | "The connection should use SSL or TLS encryption immediately." | **Default.** Use with 993 (IMAPS) and 995 (POP3S). RFC 8314 prefers implicit TLS. |
| `StartTls` | "Elevates the connection to use TLS … If the server does not support the STARTTLS extension, then the connection will fail" | Allowed only when the account/preset explicitly says STARTTLS (143/110). |
| `StartTlsWhenAvailable` | "…but only if the server supports the STARTTLS extension." | **Forbidden.** An active attacker can strip `STARTTLS` from CAPABILITY and force cleartext. |
| `Auto` | "If the server does not support SSL or TLS, then the connection will continue without any encryption." This is the default. | **Forbidden.** Never pass `Auto`, and never use the overloads that default to it. |
| `None` | No TLS. | **Forbidden** for real accounts. A developer-only build flag may allow `None` for `localhost` test servers only. |

Enforce this in one place, a `TransportSecurity` value object mapped to `SslOnConnect | StartTls` only. Validation rejects every other value at preset, autoconfig and UI level. Never downgrade automatically from `SslOnConnect` to `StartTls`, or from TLS to plaintext, after a failure. The user must change it explicitly, and the UI shows a warning.

STARTTLS capability re-check: MailKit 5.1.0 (pinned) re-reads IMAP `CAPABILITY` over TLS and fails the connect when that fails (section 1.1). The providers still check after `Connect(..., StartTls)` that `client.IsSecure` and `IsEncrypted` are true and that TLS 1.2 or 1.3 was negotiated before authenticating (defence in depth, kept deliberately).

### 2.2 TLS parameters

| Property (`MailService`) | Default (MailKit 5.0.0 source / XML doc) | MailMonitor rule |
| --- | --- | --- |
| `SslProtocols` | `SslProtocols.None`, which "allows the operating system to choose the best protocol to use and to block protocols that are not secure." | Leave as `None` (OS policy, TLS 1.2/1.3). GMX documents TLS 1.2/1.3 only (https://support.gmx.com/pop-imap/imap/server.html). Never enable TLS 1.0/1.1. |
| `CheckCertificateRevocation` | `true`. Maps to `SslClientAuthenticationOptions.CertificateRevocationCheckMode = X509RevocationMode.Online`. | Keep `true`. If revocation is unreachable, `SslHandshakeException` is thrown (MailKit FAQ "ssl-handshake-exception" #3). Show the actionable error. Never silently set it to `false`. A per-account user override is allowed, with a warning, and is logged. |
| `ServerCertificateValidationCallback` | `null`. If it is null, the **net10.0** build of `Pop3Client`/`ImapClient` calls `DefaultServerCertificateValidationCallback` directly, which returns `sslPolicyErrors == SslPolicyErrors.None`. The `ServicePointManager.ServerCertificateValidationCallback` fallback is compiled only under `#if NETFRAMEWORK`, so it has no effect on our target (verified in `MailKit/Net/Imap/ImapClient.cs` and `MailKit/Net/Pop3/Pop3Client.cs` at tag 5.0.0, https://raw.githubusercontent.com/jstedfast/MailKit/5.0.0/MailKit/Net/Imap/ImapClient.cs). | Do not set the global `ServicePointManager` callback anyway (hygiene only; on net10.0 it is not a control and nothing may rely on it). Always set a per-client callback that (1) accepts only `SslPolicyErrors.None`, or (2) a user-approved exception: pinned SHA-256 of the leaf cert for that exact host and port, stored with the account and shown with its fingerprint and expiry. Log subject, issuer, thumbprint and policy errors (no secrets). |
| `SslCipherSuitesPolicy` | not set | Do not set. It is not supported on Windows SChannel. (General .NET knowledge, **UNVERIFIED** here.) |

Removed in the net10.0 build: `SslCipherAlgorithm`, `SslHashAlgorithm`, etc. Use `SslCipherSuite` for diagnostics (5.0.0 release notes).

### 2.3 Diagnostics

Use `ProtocolLogger` only behind an explicit diagnostic switch. Set `ProtocolLogger.RedactSecrets = true` (property verified in the 5.0.0 XML docs; MailKit detects secrets through `IAuthenticationSecretDetector`, exposed as `ProtocolLogger.AuthenticationSecretDetector`). Even with redaction on, treat protocol logs as sensitive: they contain addresses and subjects. Keep them local, opt-in, and time-limited.

### 2.4 Timeouts, cancellation, proxy, local endpoint

Verified in `MailService.cs`, `Net/Imap/ImapClient.cs`, `Net/Pop3/Pop3Client.cs`, `Net/Imap/ImapCommand.cs` at tag 5.0.0 (https://raw.githubusercontent.com/jstedfast/MailKit/5.0.0/MailKit/MailService.cs).

| Property / mechanism | MailKit 5.0.0 behaviour | MailMonitor rule |
| --- | --- | --- |
| `MailService.Timeout` (int, ms) | Sets the socket stream's `ReadTimeout`/`WriteTimeout`. Default `2 * 60 * 1000` (2 min) in both `ImapClient` and `Pop3Client`. Also passed as the connect timeout to `SocketUtils.Connect` and `ProxyClient.Connect`. | Keep 2 min as default (per-account advanced override 30 s–10 min). An elapsed timeout surfaces as an I/O error; treat the connection as dead: disconnect, never reuse, reconnect with backoff (section 8). For POP3 this means nothing was deleted (6.4). |
| Timeout during IDLE | While the engine is in IDLE state, `ImapCommand` temporarily sets `ReadTimeout = Timeout.Infinite` and restores it afterwards (`ImapCommand.cs`). | `Timeout` does **not** detect a dead IDLE connection. The watchdog in 5.4 is mandatory. |
| `CancellationToken` | Cooperative user/app cancellation. For IDLE, cancel `doneToken` before `cancellationToken` under TLS (5.4). Cancelling a command mid-response leaves the connection in an undefined state. | Use cancellation for shutdown/user abort, `Timeout` for stalled sockets. After a cancelled non-IDLE command, disconnect and reconnect instead of reusing the client. (The "undefined state" statement is our conservative assumption; **UNVERIFIED** per command.) |
| `MailService.ProxyClient` (`IProxyClient?`) | When set, `Connect` goes through it. Implementations in `MailKit.Net.Proxy` at 5.0.0: `HttpProxyClient`, `HttpsProxyClient`, `Socks4Client`, `Socks4aClient`, `Socks5Client`, `WebProxyClient` (https://github.com/jstedfast/MailKit/tree/5.0.0/MailKit/Net/Proxy). | Corporate networks: per-account or global proxy setting (none / system / HTTP CONNECT / SOCKS5). TLS to the mail server is still end-to-end through the tunnel, so section 2 rules and the token host binding (section 3) are unchanged: the check uses the configured mail host, never the proxy host. Proxy credentials are secrets (secure store, never logged). Whether `WebProxyClient` honours the OS/PAC proxy configuration is **UNVERIFIED**; test before offering "system proxy". |
| `MailService.LocalEndPoint` (`IPEndPoint?`) | Passed to `SocketUtils.Connect` to bind the local socket. | Not exposed in v1. Leave `null`. |

---

## 3. Authentication

| Mode | MailKit API | Preconditions |
| --- | --- | --- |
| OAuth 2.0, XOAUTH2 (Google, Microsoft, Yahoo, Seznam) | `await client.AuthenticateAsync(new SaslMechanismOAuth2(userName, accessToken), ct)` | `client.AuthenticationMechanisms.Contains("XOAUTH2")`. Microsoft wire format: `base64("user=" + userName + "^Aauth=Bearer " + accessToken + "^A^A")` (https://learn.microsoft.com/en-us/exchange/client-developer/legacy-protocols/how-to-authenticate-an-imap-pop-smtp-application-by-using-oauth). Google: same format (https://developers.google.com/workspace/gmail/imap/xoauth2-protocol). |
| OAuth 2.0, OAUTHBEARER (RFC 7628) | `new SaslMechanismOAuthBearer(userName, accessToken)` | `AuthenticationMechanisms.Contains("OAUTHBEARER")`. Use it only if the preset or registry says the provider supports it. Google's and Microsoft's docs name only XOAUTH2. |
| Password / app password | Build the mechanism explicitly: `SaslMechanism.TryCreate(name, new NetworkCredential(user, pwd), out var mech)`, then `AuthenticateAsync(mech)`. Preference: `SCRAM-SHA-256(-PLUS)` > `SCRAM-SHA-1` > `PLAIN` > `LOGIN`. POP3 without SASL: send `USER/PASS` only (see the warning below). | TLS is already established (section 2). Do not use auto-negotiation that could pick an OAuth mechanism with a password. Remove `APOP` from consideration (`client.Capabilities.Disable(Pop3Capability.Apop)`); it relies on MD5 and adds nothing under TLS. |

**Warning: `Pop3Client.Authenticate(ICredentials)` is auto-negotiation.** In 5.0.0 (https://raw.githubusercontent.com/jstedfast/MailKit/5.0.0/MailKit/Net/Pop3/Pop3Client.cs) it (1) tries APOP if advertised, (2) then, if `SASL` is advertised, iterates every mechanism in `SaslMechanism.Rank(engine.AuthenticationMechanisms)` for which `TryCreate` succeeds and **continues to the next one after each rejection**, (3) finally falls back to `USER`/`PASS`. The same password can therefore be sent through several mechanisms in one session. Rule: always call `AuthenticateAsync(SaslMechanism)` with one explicitly constructed mechanism. If a server has no usable SASL mechanism and we must use `USER/PASS` via `Authenticate(ICredentials)`, first `client.Capabilities.Disable(Pop3Capability.Apop)` and remove all entries from `client.AuthenticationMechanisms` (a mutable `HashSet<string>`), so only `USER/PASS` remains. Apply the same rule to `ImapClient.Authenticate(ICredentials)` (not analysed line by line here; treat it as auto-negotiation too).

**Protocol-level facts observed on 2026-12-09** (live pre-auth `CAPABILITY`/`CAPA` over implicit TLS, no login):

| Server | Pre-auth advertisement (relevant part) | Consequence |
| --- | --- | --- |
| `outlook.office365.com:993` (Exchange Online IMAP) | `IMAP4 IMAP4rev1 AUTH=XOAUTH2 LOGINDISABLED SASL-IR UIDPLUS MOVE ID UNSELECT CHILDREN IDLE NAMESPACE LITERAL+` | `LOGINDISABLED` and XOAUTH2 as the only SASL mechanism: password/app-password auth is impossible at protocol level. OAuth only. |
| `imap.gmail.com:993` | `IMAP4rev1 UNSELECT IDLE NAMESPACE QUOTA ID XLIST CHILDREN X-GM-EXT-1 XYZZY SASL-IR AUTH=XOAUTH2 AUTH=PLAIN AUTH=PLAIN-CLIENTTOKEN AUTH=OAUTHBEARER` | Gmail also advertises `OAUTHBEARER`, although Google's docs only describe XOAUTH2; keep XOAUTH2 as the documented default. `MOVE`, `UIDPLUS`, `SPECIAL-USE` are **not** in the pre-auth list. |
| `pop3.seznam.cz:995` | `TOP UIDL AUTH-RESP-CODE LOGIN-DELAY 300 USER SASL PLAIN LOGIN OAUTHBEARER XOAUTH2` | XOAUTH2/OAUTHBEARER advertised for POP3 (not tested with a token). `LOGIN-DELAY 300` (see 4 and 6.4). |

Therefore the deletion strategy (5.6) and POP3 checks (6.3) must use capabilities **re-read after authentication**. MailKit re-queries after login: `Pop3Client.OnAuthenticated` calls `engine.QueryCapabilities` (Pop3Client.cs 5.0.0). Whether Gmail's post-auth list contains `MOVE`/`UIDPLUS`/`SPECIAL-USE` was not observed here (**UNVERIFIED** without a login).

Binding rules (they implement the "never send tokens to the wrong audience" amendment):

1. The provider never asks the auth subsystem for "a token". It asks for a token for a key `(accountId, protocol = Imap|Pop3, providerId, expectedHost)`. The registry entry for `providerId` lists the hosts allowed to receive its tokens, for example Microsoft `outlook.office365.com`, Google `imap.gmail.com` and `pop.gmail.com`, Seznam `imap.seznam.cz`. If `client` connected to any other host, abort **before** `AuthenticateAsync`.
2. The hostname check uses the configured host, which is also the TLS SNI and validation name, never a host from a server referral.
3. On `AuthenticationException` with OAuth: refresh once through the auth subsystem, then fail to `NeedsReauth`. Never fall back from OAuth to password automatically.
4. `userName` in XOAUTH2 is the mailbox address. For an M365 shared mailbox it is the shared mailbox address with the delegate user's token (Microsoft Learn page above).
5. Required scopes (owned by the auth doc, listed for cross-checking): Microsoft IMAP `https://outlook.office.com/IMAP.AccessAsUser.All`, POP `https://outlook.office.com/POP.AccessAsUser.All`, plus `offline_access` (Microsoft Learn page above). Google IMAP/POP/SMTP: `https://mail.google.com/`, which is a *restricted* scope (https://developers.google.com/workspace/gmail/imap/xoauth2-protocol, https://developers.google.com/workspace/gmail/api/auth/scopes). Seznam: scope `email` for IMAP XOAUTH2 (https://vyvojari.seznam.cz/oauth/scopes).

---

## 4. Concurrency model

Sources: MailKit FAQ "What does 'The ImapClient is currently busy processing a command.' mean?" (`docs/FAQ.md` in the nupkg). XML docs for `MailService.SyncRoot` and `ImapClient.Idle`.

- An IMAP connection can have **one selected folder** and runs **one command at a time**. "Whenever you open a folder, you automatically close the previously opened folder" (FAQ).
- With the sync API you must `lock (client.SyncRoot)`. The FAQ says "All `Async()` method variants already do this locking for you". Concurrent async calls still serialize or throw `InvalidOperationException` ("busy"), and the `ImapIdleSession` rejects a second concurrent wait.
- **Design:** each `ImapClient`/`Pop3Client` instance is owned by exactly one `ConnectionWorker`, a single-consumer channel of commands (`System.Threading.Channels`). All operations for that connection are enqueued and processed sequentially with async APIs only. The worker is the only code that touches the client and its folders. No `lock` on `SyncRoot` is needed because async-only use combined with a single consumer is enforced.
- Per IMAP account: connection **A** = IDLE/watch on INBOX (optional), connection **B** = commands (scan other folders, move, delete, fetch bodies). To issue a command on A, first cancel the idle wait (section 5.4). Default max 2 connections per account. This default is configurable but not exposed in the basic UI. Known provider limits:

  | Provider | Documented limit | Source |
  | --- | --- | --- |
  | Gmail | "You can add Gmail to up to 15 email clients at a time per account"; too many concurrent clients produce "Too many simultaneous connections". The limit is shared with the user's other clients (phone, desktop). | https://support.google.com/mail/answer/7126229 |
  | Exchange Online / Outlook.com | No current per-user IMAP/POP concurrent-connection limit found in Exchange Online documentation (**UNVERIFIED**). On-premises Exchange defaults (IMAP `MaxConnectionsPerUser` 16) do not necessarily apply. Treat `[UNAVAILABLE]`/`BYE`/throttling responses as signals (section 8). | https://learn.microsoft.com/en-us/office365/servicedescriptions/exchange-online-service-description/exchange-online-limits (searched, no IMAP connection limit listed) |
  | Others | Not documented in the sources we checked. Keep the default of 2. | — |

- POP3: exactly **one** connection per maildrop at a time. Most servers lock the maildrop (`[IN-USE]` response code, RFC 2449 §8.1.2). Honour `Pop3Client.LoginDelay` (RFC 2449 LOGIN-DELAY): it is the minimum number of seconds between logins, so the effective POP3 poll interval is `max(account interval, LoginDelay)` and the preset's `minPop3PollSeconds` (presets.md). Read it after authentication (MailKit resets it to 0 before every CAPA and re-queries after login). Example: Seznam advertises `LOGIN-DELAY 300` (observed 2026-12-09).

---

## 5. IMAP provider design

### 5.1 Capability mapping

Read `client.Capabilities` after `Connect` and again after `Authenticate`, because servers may advertise more after login (observed: Gmail pre-auth lacks `MOVE`/`UIDPLUS`/`SPECIAL-USE`, section 3). Every deletion-strategy decision (5.6) uses the post-auth set.

**MailKit-implied capabilities (IMAP4rev2).** `ImapEngine.StandardizeCapabilities` (https://raw.githubusercontent.com/jstedfast/MailKit/5.0.0/MailKit/Net/Imap/ImapEngine.cs, 5.0.0) adds `Status`, `Namespace`, `Unselect`, `UidPlus`, `ESearch`, `SearchResults`, `Enable`, `Idle`, `SaslIR`, `ListExtended`, `ListStatus`, `Move`, `LiteralMinus`, `SpecialUse`, `StatusSize` to `Capabilities` whenever the server advertises `IMAP4rev2` without `IMAP4rev1`/`IMAP4`, or advertises `IMAP4rev2` and `IMAP4rev2` was enabled via `Enable(ImapFeatures.IMAP4rev2)`. These are RFC 9051 Appendix E implied capabilities, so `Capabilities.Contains(ImapCapability.UidPlus)`/`Move` may be `true` without the server listing them. Our deletion safety then depends on the server really implementing rev2. Mitigations and tests:

1. Keep a separate record of the **raw** advertised names (`client.Capabilities.Names`, or `Contains(string)` on the raw token; verify that `Names` reflects only server tokens and not implied ones, **UNVERIFIED**) and log both sets per session.
2. Do not call `Enable(ImapFeatures.IMAP4rev2)` in v1 unless a test matrix proves it is needed; a dual rev1+rev2 server then stays on rev1 semantics and no capabilities are implied.
3. Test plan (Dovecot ≥ 2.4 or another rev2 server in CI; plus a mock server advertising `IMAP4rev2` only): (a) assert which capabilities are implied; (b) run 5.6 `UID MOVE` and `UID EXPUNGE` and check that only our UIDs left the folder while a foreign `\Deleted` message remains; (c) a mock that advertises `IMAP4rev2` but answers `UID EXPUNGE`/`UID MOVE` with `BAD` must make us fall back to the "do not expunge" row, never to plain `EXPUNGE`.

| Capability (`ImapCapability.*`) | RFC | Used for | Fallback if absent |
| --- | --- | --- | --- |
| `IMAP4rev2` | 9051 | `client.Enable(ImapFeatures.IMAP4rev2)` optional. rev2 includes `UID EXPUNGE` in the base (RFC 9051 §6.4.9) | rev1 behaviour |
| `Idle` | 2177 | push for the watched folder | `ImapIdleSession` polls with NOOP. Otherwise STATUS polling |
| `CondStore` | 7162 | `HighestModSeq`, `CHANGEDSINCE` flag sync | full flag fetch of cached UIDs |
| `QuickResync` | 7162 | `Enable(ImapFeatures.QuickResync)` + `ImapFolder.Open(access, uidValidity, highestModSeq, uids)` gives VANISHED | CONDSTORE path or full UID diff |
| `Move` | 6851 | atomic `UID MOVE` to Trash | UIDPLUS path (5.6) |
| `UidPlus` | 4315 | `UID EXPUNGE` of exactly our UIDs, COPYUID mapping | **no expunge** (5.6) |
| `SpecialUse` / `XList` | 6154 / Gmail legacy | `client.GetFolder(SpecialFolder.Trash/Junk/Archive/…)` | name heuristics + user selection |
| `Namespace` | 2342 | `client.PersonalNamespaces` etc. for folder discovery | `""` root + `LIST "" "*"` |
| `ObjectID` | 8474 | `MessageSummaryItems.EmailId`/`ThreadId`, stable across moves | UID-only identity |
| `ESearch` | 4731 | compact SEARCH results | plain SEARCH |
| `Enable` | 5161 | prerequisite for `Enable(...)` | — |
| `LiteralMinus` | 7888 | transparent (MailKit) | — |

Gmail note: XOAUTH2 on Gmail IMAP behaves differently from a standard server (labels, `[Gmail]/All Mail`, auto-expunge). `docs/providers/gmail.md` owns Gmail-IMAP specifics. MailKit FAQ "gmail-hidden-messages" documents the Gmail web settings ("Auto-Expunge off", "Immediately delete the message forever") that make Gmail IMAP behave per spec. These are user-side settings we cannot change; tell the user about them in the UI.

### 5.2 Persistent identity

- Message key = `(accountId, folderFullName, UIDVALIDITY (uint), UID (uint))`. Store `EmailId` (OBJECTID) and `Message-Id` as secondary hints only. Never persist sequence numbers or indexes (spec §7.3).
- `MailFolder.UidValidity` (uint), `UidNext`, `HighestModSeq` (ulong; 0 means no CONDSTORE/NOMODSEQ).
- MailKit 5.1 note: oversized UIDVALIDITY values are truncated to the low 32 bits. With QRESYNC enabled they are rejected (5.1 ReleaseNotes). Treat a UIDVALIDITY parse failure as a resync trigger, not a crash.

### 5.3 Sync algorithm (per monitored folder)

```
Connect(SslOnConnect|StartTls) -> verify IsSecure -> Authenticate (section 3)
if caps.Contains(QuickResync): Enable(ImapFeatures.QuickResync)  // after auth, before any SELECT
folder = GetFolder(path) / GetFolder(SpecialFolder.X)

# Scanning uses READ-ONLY (EXAMINE): guarantees we never set \Seen or expunge by accident.
if QRESYNC enabled and cache.HighestModSeq > 0:
    subscribe folder.MessagesVanished, folder.MessageFlagsChanged
    folder.Open(FolderAccess.ReadOnly, cache.UidValidity, cache.HighestModSeq, cache.Uids)
else:
    folder.Open(FolderAccess.ReadOnly)

if folder.UidValidity != cache.UidValidity:
    log Warning "UIDVALIDITY changed" (folder, old, new)   # spec §11 diagnostics list
    mark all cached items of folder as stale (keep user-visible history, drop action eligibility)
    full rescan (below); cache.UidValidity = folder.UidValidity
elif QRESYNC: apply VANISHED + flag events; fetch new UIDs > cache.MaxUid
elif CONDSTORE and cache.HighestModSeq > 0:
    changed = folder.Fetch(cache.Uids, cache.HighestModSeq, MessageSummaryItems.UniqueId|Flags|ModSeq)  # CHANGEDSINCE
    present = folder.Search(SearchQuery.All)  -> remove cached UIDs not present (expunged)
    fetch new UIDs (UID > cache.MaxUid)
else:
    present = folder.Search(SearchQuery.All); diff against cache; fetch Flags for known; fetch new
cache.HighestModSeq = folder.HighestModSeq; cache.UidNext = folder.UidNext
```

New-message fetch for the monitor list (headers only, no bodies):

```csharp
var request = new FetchRequest(
    MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Flags |
    MessageSummaryItems.Size | MessageSummaryItems.InternalDate | MessageSummaryItems.BodyStructure |
    (caps.Contains(ImapCapability.CondStore) ? MessageSummaryItems.ModSeq : MessageSummaryItems.None) |
    (caps.Contains(ImapCapability.ObjectID) ? MessageSummaryItems.EmailId : MessageSummaryItems.None),
    new[] { HeaderId.From, HeaderId.ReplyTo, HeaderId.ReturnPath, HeaderId.To, HeaderId.Cc,
            HeaderId.Subject, HeaderId.Date, HeaderId.MessageId, HeaderId.ListId,
            HeaderId.AuthenticationResults, HeaderId.ContentType });
var summaries = await folder.FetchAsync(newUids, request, ct);   // ImapFolder.Fetch(IList<UniqueId>, IFetchRequest, CancellationToken)
```

`FetchRequest` constructors verified: `(MessageSummaryItems)`, `(MessageSummaryItems, IEnumerable<HeaderId>)`, `(MessageSummaryItems, IEnumerable<string>)`. Properties: `ChangedSince`, `Headers`, `Items`, `PartialRange`. Header names are now validated and encoded (5.1). Fetch in batches of at most 500 UIDs to bound response size. `MessageSummaryItems.PreviewText`: how MailKit obtains it without the PREVIEW extension (body sampling) is **UNVERIFIED**. Do not request it by default. Instead fetch a bounded text part explicitly when the user opens the preview pane.

`Size` = RFC822.SIZE (`long?`). Treat `null` as unknown and never as 0.

### 5.4 Push: IDLE and polling

Preferred (MailKit ≥ 5.0): `ImapIdleSession`.

```csharp
var session = client.CreateIdleSession(new ImapIdleOptions {
    RefreshInterval = TimeSpan.FromMinutes(9),   // default 9 min (ImapIdleOptions.DefaultRefreshInterval)
    PollInterval    = TimeSpan.FromMinutes(1),   // default 1 min, used only if server lacks IDLE
    CoalesceDelay   = TimeSpan.FromMilliseconds(250) });
await foreach (var changes in session.ReadChangesAsync(stopToken))   // IAsyncEnumerable<ImapIdleChanges>
    await worker.HandleAsync(changes);  // CountChangedIdleEvent, MessageExpungedIdleEvent, MessagesVanishedIdleEvent, MessageChangedIdleEvent, FolderStatusChangedIdleEvent
```

Semantics (XML docs, `T:MailKit.Net.Imap.ImapIdleSession`): it re-issues IDLE periodically, falls back to NOOP polling, and ends IDLE before returning a batch, so the caller may run commands. "Cancelling the cancellation token … ends the IDLE command gracefully … To abort a wait that the server never responds to, disconnect the client." A folder must be open. A second concurrent wait throws `InvalidOperationException`.

The low-level alternative is `ImapClient.IdleAsync(CancellationToken doneToken, CancellationToken cancellationToken)`. `doneToken` must be cancellable. Cancel `doneToken` **before** `cancellationToken` when using TLS (XML doc). The server must advertise IDLE, otherwise `NotSupportedException`. Use this only if `ImapIdleSession` proves unsuitable.

RFC 2177: servers may drop idle clients after 30 min inactivity; clients should re-issue IDLE at least every 29 min. The 9-minute default is safe behind NAT/firewalls.

Watchdog: if no IDLE response or keep-alive arrives within `RefreshInterval + 2 min`, disconnect (not cancel) and reconnect with exponential backoff (1 s → 5 min cap, jitter). The sleep/resume and network-change hooks from the platform layer force a reconnect.

Non-watched folders: poll with `folder.StatusAsync(StatusItems.Count | StatusItems.UidNext | StatusItems.UidValidity | StatusItems.HighestModSeq)` on connection B at the account's poll interval, and run 5.3 only when a value changed. `ImapFolder.Status(StatusItems, CancellationToken)` and these `StatusItems` members are verified in the 5.0.0 XML docs. Do not STATUS the currently selected folder: "The STATUS command MUST NOT be used as a 'check for new messages in the selected mailbox' operation" (RFC 3501 §6.3.10, https://www.rfc-editor.org/rfc/rfc3501#section-6.3.10; same MUST NOT in RFC 9051 §6.3.11, https://www.rfc-editor.org/rfc/rfc9051#section-6.3.11). For the selected folder use IDLE/NOOP responses.

### 5.5 Actions (ReadWrite)

Before any mutating action:

1. Re-open the folder `FolderAccess.ReadWrite`.
2. Assert `folder.UidValidity == storedUidValidity`. If it differs, abort the action and show "folder changed on server; rescan required".
3. Operate on **UIDs only**.
4. Use the `OnCompleted` callbacks of `StoreFlagsRequest`/`MoveRequest`/`ExpungeRequest` (5.0) to learn exactly which UIDs the server applied. Report per-UID success.

Flags: `folder.StoreAsync(uids, new StoreFlagsRequest(StoreAction.Add, MessageFlags.Seen) { Silent = true })` (`StoreFlagsRequest` properties verified: `Action`, `Flags`, `Keywords`, `Silent`, `UnchangedSince`), or the extension `IMailFolderExtensions.AddFlags(folder, uids, flags, silent, ct)`. With CONDSTORE, set `UnchangedSince` (or use the `modseq` overloads) for conflict-safe updates. Store returns the UIDs that were *not* updated (5.0 release notes).

### 5.6 Deletion: decision table (spec §7.3 "never expunge unrelated messages")

Plain `EXPUNGE` (`folder.Expunge()`) permanently removes **every** message in the folder that has `\Deleted`, including messages that another client (Outlook, phone, webmail) marked but deliberately did not expunge. Our user did not choose that loss. Therefore plain EXPUNGE is never issued implicitly.

MailKit's `Expunge(IList<UniqueId>)` without UIDPLUS is **also unsafe**. Per its XML docs it emulates by "searching for … messages … marked for deletion, unmarking the set … not within the specified list …, expunging the folder …, and finally restoring the deleted flag". The author advises "clients that wish to maintain state to implement this themselves". This races with other clients and loses `\Deleted` state if the connection drops mid-sequence. Likewise, `MoveTo` without MOVE uses COPY + `\Deleted` + subset-expunge, and without UIDPLUS "it cannot safely expunge just that subset … and so it stops there" (FAQ "imap-move-does-not-move").

| Server capabilities | Trash folder known | Action |
| --- | --- | --- |
| `Move` | yes | `folder.MoveToAsync(uids, new MoveRequest(trash))` = `UID MOVE`. Atomic. Done. |
| no `Move`, `UidPlus` (or IMAP4rev2 in effect; note MailKit then also implies `Move`, see 5.1) | yes | Our own sequence: `UID COPY` → verify COPYUID mapping (`UniqueIdMap`) → `UID STORE +FLAGS.SILENT (\Deleted)` → `UID EXPUNGE uids` (`folder.ExpungeAsync(uids, new ExpungeRequest())`). Run it only after confirming via `Capabilities.Contains(ImapCapability.UidPlus)`. On failure between steps, the message remains in the source with `\Deleted` and a copy is in Trash. Report "partially moved" and offer retry. |
| `UidPlus`, Trash unknown/user disabled Trash | n/a | `STORE \Deleted` + `UID EXPUNGE uids`. **Permanent deletion.** Requires explicit confirmation with the irreversible wording. |
| neither `Move` nor `UidPlus` | any | **Do not expunge.** Default: `COPY` to Trash (if known) + `STORE \Deleted` only; show "marked for deletion; your other mail client or server policy will purge it". Optional, behind an advanced per-account setting: plain `EXPUNGE`, allowed only if (a) `folder.Search(SearchQuery.Deleted)` returns exactly our UIDs immediately before, and (b) the user confirms in a dialog that states that all messages marked deleted in the folder will be purged. It remains racy and is documented as such. |
| Folder opened `ReadOnly` | — | No mutation is possible. Re-open ReadWrite. |

### 5.7 Special-use and folder discovery

- `client.GetFolder(SpecialFolder.Trash)` returns `null` if unavailable. It throws `NotSupportedException` if the server supports neither SPECIAL-USE nor XLIST (XML doc). Catch that and fall back to a name heuristic (`Trash`, `Deleted Items`, `Deleted Messages`, `[Gmail]/Trash`, localized names). Always let the user override, and persist the choice per account.
- Folder enumeration: `await client.GetFoldersAsync(client.PersonalNamespaces[0], StatusItems.None, subscribedOnly: false, ct)` (signature verified: `GetFolders(FolderNamespace, StatusItems, bool, CancellationToken)`). If `PersonalNamespaces` is empty (no NAMESPACE), use `client.GetFolder(SpecialFolder...)` and `client.Inbox` plus the root `""` namespace.

---

## 6. POP3 provider design

### 6.1 Protocol facts (RFC 1939 / RFC 2449)

- Message numbers are assigned when the maildrop is opened. They are valid **only for that session** (RFC 1939 §5). MailKit's `Pop3Client` methods are **0-based index** only (`DeleteMessage(int index)`, `GetMessageHeaders(int index)`, `GetStream(int index, bool headersOnly, …)`). There are no UID-taking delete overloads in 5.0.0 (XML member list).
- UIDL unique-ids persist across sessions, and the server "should never reuse an unique-id in a given maildrop" (RFC 1939 §7). `Pop3Client.SupportsUids`, `GetMessageUids()` (UIDL), `GetMessageUid(int)`.
- Deletion is transactional: `DELE` only marks a message. Messages are removed only when the client sends `QUIT` from TRANSACTION state and the server enters UPDATE. If the session ends any other way (drop, timeout, crash), the server "does NOT enter the UPDATE state and MUST not remove any messages" (RFC 1939 §6). `QUIT` may return `-ERR some deleted messages not removed`. `RSET` (`Pop3Client.Reset()`) unmarks all.
- TOP is an **optional** command (RFC 1939 §7). Servers advertise it in CAPA (`Pop3Capability.Top`) if they support RFC 2449, but CAPA itself is optional.
- `EXPIRE 0`: "the client is not permitted to leave mail on the server; when the session enters the UPDATE state the server MAY assume an implicit DELE for each message which was downloaded with RETR" (RFC 2449 §6.7). `Pop3Client.ExpirePolicy`: −1 = `EXPIRE NEVER`, 0 = `EXPIRE 0` **or no EXPIRE advertised at all**, >0 = minimum days. In 5.0.0 `Pop3Engine` sets `ExpirePolicy = 0` before every CAPA and overwrites it only if an `EXPIRE` capability is parsed (https://raw.githubusercontent.com/jstedfast/MailKit/5.0.0/MailKit/Net/Pop3/Pop3Engine.cs), so 0 alone is ambiguous; check `Capabilities.Contains(Pop3Capability.Expire)` too. RFC 2449 §6.7 allows a per-user value (`USER` suffix) that may differ after login, so read it after authentication.

### 6.2 MailKit specifics verified in source (tag 5.0.0)

- `GetMessageHeaders(int index)` / `GetMessageHeaders(int start, int count)` / `GetMessageHeaders(IList<int>)` send **`TOP n 0`** (`Pop3Client.cs`, `QueueCommand(index, headersOnly) => "TOP {0} 0"`; otherwise `RETR`). With `Pop3Capability.Pipelining`, batches are pipelined.
- `GetMessageSizes()` = LIST (`IList<long>`). `GetMessageUids()` = UIDL.
- **`Disconnect(true)` swallows QUIT failures.** Verified source:

  ```csharp
  if (quit) {
      try { SendCommand (cancellationToken, "QUIT\r\n"); }
      catch (OperationCanceledException) { } catch (Pop3ProtocolException) { }
      catch (Pop3CommandException) { } catch (IOException) { }
  }
  ```

  Consequence: **a returned `Disconnect(true)` does not prove that deletions were committed.**
- `DeleteMessage` XML doc: "Messages marked for deletion are not actually deleted until the session is cleanly disconnected".

### 6.3 Scan algorithm

```
Connect(SslOnConnect|StartTls) -> IsSecure -> Authenticate
caps = client.Capabilities
if !client.SupportsUids: account.DeletionAllowed = false (show reason); still list headers
n      = client.Count                       // STAT result after auth
uids   = client.GetMessageUids()            // index -> uid
sizes  = client.GetMessageSizes()           // index -> long
for new uids (not in cache):
    if topSupported(caps, cache): headers = client.GetMessageHeaders(indexesOfNew)  // TOP n 0, pipelined
    else if sizes[i] <= account.MaxDownloadBytesWithoutTop and user enabled fallback:
         // read after Authenticate (post-login CAPA)
         if caps.Contains(Pop3Capability.Expire) && client.ExpirePolicy == 0:
              refuse RETR fallback (would trigger implicit deletion) and warn
         else stream = client.GetStream(i, headersOnly:false); parse headers only
    else: show "size only, headers unavailable (server lacks TOP)"
Disconnect(true)
```

`topSupported`: `caps.Contains(Pop3Capability.Top)`. If the server sent no CAPA at all, probe `TOP 1 0` once. On `Pop3CommandException` cache `TopSupported=false` for the account and re-probe weekly.

Gmail POP: what Gmail does on `TOP` versus `RETR` with "When messages are accessed with POP" = delete/archive is **UNVERIFIED**. Until tested, document that Gmail's POP-access action applies to downloaded messages and recommend "keep Gmail's copy in the Inbox".

### 6.4 Deletion algorithm (spec §7.4)

```
request: set of UIDL strings U chosen by the user (never indexes)
1. Connect, Authenticate (fresh session; never reuse indexes from a previous session)
2. map = GetMessageUids()                   // index -> uid for THIS session
   if map has duplicate UIDs -> abort deletion for duplicates (server bug), log Error
3. for u in U: if u not in map -> mark "already gone"; else idx[u] = map.IndexOf(u)
   optional safety: compare LIST size of idx[u] with cached size; mismatch -> skip u, report
4. for each idx: try DeleteMessageAsync(idx) // one DELE per message
                catch Pop3CommandException -> that uid failed (-ERR); session still usable; continue
   any IOException/protocol error before step 5 -> session lost -> NOTHING deleted (RFC 1939 §6); report all as not deleted
   policy (per account, default "partial allowed"): if all-or-nothing was requested and any DELE failed -> Reset() (RSET) and QUIT; report none deleted
5. QUIT via Disconnect(true)                // MailKit ignores the QUIT response (6.2)
6. VERIFY: reconnect, Authenticate, GetMessageUids()
   deleted   = U ∩ map  − currentUids
   notDeleted = U ∩ map ∩ currentUids
   report per uid; only "deleted" may be shown as deleted (spec §7.4)
7. if LOGIN-DELAY is advertised, skip step 6 and report Pending; the application resolves it from the next
   synchronizations (UIDL gone → Confirmed, still listed → Failed; see section 10); UI shows "pending confirmation"
```

Do **not** use `DeleteMessages(IList<int>)` / `DeleteMessages(int, int)` in step 4. In 5.0.0 (https://raw.githubusercontent.com/jstedfast/MailKit/5.0.0/MailKit/Net/Pop3/Pop3Client.cs): without `PIPELINING` each DELE goes through `SendCommand` → `engine.Run(true, …)`, which throws `Pop3CommandException` on the first `-ERR`, so the remaining DELEs are never sent. With `PIPELINING` all DELEs are sent, then `Run(true)` throws for the first failed command without reporting which index failed. In both cases the DELEs that succeeded stay marked, and a following `Disconnect(true)` would commit a partial set the user never saw as such.

LOGIN-DELAY (step 7) also applies to the verify reconnect: with Seznam's 300 s, confirmation arrives ≥ 5 min after QUIT.

Optional optimization (**UNVERIFIED** feasibility): subclass `Pop3Client` or use a raw command to observe the QUIT `+OK`/`-ERR` directly. MailKit exposes no public QUIT-result API in 5.0.0, so step 6 is the authoritative confirmation.

UI rules: POP3 delete is labelled "Permanently delete from server (cannot be undone)". There is no Trash, no read flag and no folder concept for POP3 accounts (spec §7.4).

---

## 7. MimeKit parsing safety

Header-only and preview parsing uses `MimeParser`/`HeaderList.Load` with an explicit `ParserOptions` instance. Never use the static default after mutating it.

| `ParserOptions` property | Default (MimeKit 5.1.0 `ParserOptions.cs`) | MailMonitor value |
| --- | --- | --- |
| `MaxMimeDepth` | 1024 | 64 (the parser is non-recursive since 5.0, but `WriteTo` and our own walkers may not be) |
| `MaxHeaderLength` | 32 KiB (raised from 16 KiB in 5.1.0; added in 5.0.0) | 64 KiB. A header exceeding the limit throws `FormatException`; catch it and show "malformed message". |
| `MaxAddressGroupDepth` | 3 | 3 |
| `AddressParserComplianceMode`, `ParameterComplianceMode`, `Rfc2047ComplianceMode` | `Loose` | `Loose` (interoperability) |
| `AllowAddressesWithoutDomain` | false, obsolete since 5.1 | leave false |
| `CharsetEncoding` | fallback for 8-bit headers | default |

- `TextPart.Text` decodes using the Content-Type charset, then BOM, then UTF-8, then ISO-8859-1. `TextPart.GetText(out Encoding)` reports the encoding used.
- `MimeMessage.TextBody` / `HtmlBody` return the first non-attachment text/plain or text/html part.
- **`MimeKit.Text.HtmlToText` exists** (added in MimeKit 5.0.0): an HTML→plain-text converter that omits scripts, styles and hidden elements, with configurable input/output/nesting limits (MimeKit ReleaseNotes 5.0.0; `T:MimeKit.Text.HtmlToText` in MimeKit.Core 5.1.0 XML docs). Use it for previews. Never render remote HTML in the monitor. `HtmlTokenizer.MaxElementDepth` defaults to 4096.
- `FormatOptions` is only relevant if we re-serialize messages (export). Use `FormatOptions.Default.Clone()` and do not mutate the global default.

---

## 8. Error classification and logging

| Exception (MailKit 5.0) | Classification | Action |
| --- | --- | --- |
| `SslHandshakeException` | TLS/cert | No retry loop. Show the cert details and the revocation hint. |
| `AuthenticationException` | auth | OAuth: one refresh, then `NeedsReauth`. Password: `NeedsCredentials`. Never retry in a loop (lockout risk). |
| `CommandException.IsTransient == true` (`TemporaryFailure`, `InUse`) | transient | Backoff retry (max 5, cap 5 min). |
| `ImapCommandException.ResponseCodes` contains `[UNAVAILABLE]`/`[LIMIT]` | throttling | Backoff and reduce connections. |
| `ProtocolException.ErrorType = UnexpectedDisconnect / ServerDisconnected` | connection | Reconnect with backoff. For POP3 treat as "nothing committed". |
| `FolderNotFoundException` | config | Mark folder missing and ask the user. |
| `NotSupportedException` (capability) | capability | Disable the feature for the account and log once. |

Log fields: accountId (not address), host, port, security mode, negotiated TLS protocol/cipher (`SslProtocol`, `SslCipherSuite`), capabilities, folder, UIDVALIDITY changes, counts, durations, error type. Never log tokens, passwords, SASL payloads, message bodies, or full addresses at Info level (spec logging rules).

---

## 9. Verification checklist for implementers

- Unit tests with a scripted IMAP/POP3 server (MailKit's test suite pattern, or GreenMail/Dovecot in a container) for: STARTTLS stripping → connection must fail; `Auto` rejected by validation; UIDVALIDITY change; QRESYNC VANISHED; no-UIDPLUS server → no EXPUNGE sent; POP3 drop before QUIT → nothing reported deleted; POP3 QUIT `-ERR` → verify pass reports not deleted; missing TOP → fallback honours size limit and `EXPIRE 0`.
- Done 2026-12-13: moved to MailKit 5.1.0 (STARTTLS CAPABILITY re-read; `OrderBy.Arrival` not used, section 1.1). Before release, re-run `https://api.nuget.org/v3-flatcontainer/mailkit/index.json` for anything newer.
- Run the IMAP4rev2 implied-capability tests in 5.1 and the POP3 per-index DELE failure test (mock server returning `-ERR` for one DELE, with and without `PIPELINING`).

## 10. Implementation status (Phase 2)

Implemented in `src/MailMonitor.Providers.MailKit` (`ImapMailProvider`, `Pop3MailProvider`, `MailKitProviderFactory`,
DI: `AddMailKitProviders(Action<MailKitProviderOptions>?)`). Tests: `tests/MailMonitor.Provider.Tests`, which run against
in-process fake IMAP and POP3 servers (loopback, TLS with a certificate generated at test time). The fake servers implement
only the protocol subset MailKit uses; behaviour against real servers (Gmail, Outlook, Dovecot, Exchange) is **not yet
verified** (no Docker/GreenMail on the development machine, no internet tests).

Connection and TLS:

- `SslOnConnect` for implicit TLS, mandatory `StartTls` for STARTTLS; `IsSecure && IsEncrypted` are asserted after connect,
  before any credential is sent. STARTTLS not offered → `TlsFailure` (test asserts that the server never saw
  LOGIN/USER/PASS).
- Certificates: OS validation with revocation checking (`CheckCertificateRevocation`, default on). Extra roots via
  `MailKitProviderOptions.AdditionalTrustedRoots` (custom-root chain policy, still checking the host name). A rejected
  certificate gives `TlsFailure` whose detail contains the policy errors, SHA-256 fingerprint, validity, issuer and
  subject, in that order (`CertificateRejectionText` in `MailMonitor.Security`). The server-chosen names come last and
  have `;` escaped, and the parser anchors on the fixed-format fingerprint and dates, so a certificate whose CN contains
  "; Issuer: … SHA-256: …" cannot fake the fingerprint, issuer or validity shown to the user (regression test with such
  a certificate). Expired and not-yet-valid leaves are rejected even when issued by an extra trusted root (tested).
  Invalid certificates are never accepted.
- A connect or handshake that exceeds `ConnectTimeout` is reported as `Network` ("timed out"), not as a TLS failure.

Authentication:

- Password/app password from `ISecretStore` (UTF-8 buffer cleared after use); `SecretStoreException` →
  `CredentialStoreUnavailable`. OAuth2 through `IAccessTokenProvider` with the token-audience guard before sending;
  without a token provider → `Configuration`.
- `PolicyBlocked` detection: MailKit's IMAP `AuthenticationException` carries no server text, so the provider captures
  `[ALERT]` texts (`MailStore.Alert`) during authentication and matches them, together with the exception message,
  against the policy markers of §3 (e.g. "IMAP is disabled", `BasicAuthBlocked`). Other authentication failures →
  `AuthenticationFailed`.

IMAP decisions:

- Push: `IPushNotifyingMailProvider.WaitForChangesAsync` uses a second connection with `ImapIdleSession`; IDLE is
  re-issued every `IdleRefreshInterval` (capped at 25 minutes). Each wait is split into rounds of at most one refresh
  interval, and each round has its own watchdog (`round + 2 min`, §5.4): a connection that stops answering (NAT drop,
  sleep/resume) is detected within one refresh interval, not only at the next poll. If the server never answers DONE,
  the wait gives up after a bounded grace and the connection is discarded (`Network`).
- Initial and recovery listings (first sync, UIDVALIDITY change, cursor reset) are always a `CompleteSnapshot` whose
  `CompleteIdSet` holds every UID from `UID SEARCH ALL`; only the headers are limited to the newest
  `InitialMessageLimit`. Cached messages under an old UIDVALIDITY are therefore pruned even on large QRESYNC folders.
- Flag window without CONDSTORE: the in-memory flag window is updated when the provider returns a snapshot. If the
  cache then fails to commit, a flag change made in that window is not re-reported until the next full snapshot or
  restart (accepted risk, provider-contract §4.5); new and removed messages are not affected. The watched folder is the first monitored folder, else the
  inbox. Without IDLE the call returns `false` immediately. The `SyncCoordinator` uses it only while the account has no
  consecutive failures; push-triggered cycles are coalesced to at least 5 s after the previous attempt.
- Moves need MOVE or UIDPLUS (COPY + `\Deleted` + `UID EXPUNGE`); with neither, MoveToTrash/Archive/ReportSpam/MoveToFolder
  are not offered and plain `EXPUNGE` is never used. `PermanentDelete` requires UIDPLUS; at Gmail
  the messages are moved to the Trash first and deleted there.
- A dropped connection after a destructive command was sent → `Ambiguous`; keys with a stale UIDVALIDITY → `Failed`
  without touching other messages.

POP3 decisions:

- Every call uses a fresh session. Sessions that used `RETR` close **without** `QUIT`, so a server that deletes retrieved
  messages on UPDATE never enters that state; with `EXPIRE 0` no `RETR` is sent at all (`RawMime` is withdrawn and the
  no-TOP header fallback is disabled).
- Without `TOP`, headers come from a full `RETR` up to `Pop3HeaderFallbackMaxBytes` (default 256 KiB); larger messages keep
  only UIDL and size. `RETR` (header fallback and download) is read with a byte limit: a server that sends more than
  the limit is cut off (session discarded without `QUIT`, `LimitExceeded`), and after such a lie the header fallback
  is disabled for that provider instance.
- `TOP n 0` is read with a byte limit too (`Pop3HeaderMaxBytes`, default 512 KiB; MailKit buffers the response in memory):
  a header block larger than that (a hostile server, or one that ignores the line count and sends the whole message)
  is cut off and the session discarded without `QUIT`. During synchronization the message is remembered (by UIDL;
  without UIDL by message number and size) and listed with UIDL and size only; the same call repeats the listing in a
  new session, at most 3 times, unless the server advertises `LOGIN-DELAY` (then the call fails with `LimitExceeded`
  and the next poll lists the message without headers). The same in-call repeat applies to the `RETR` fallback.
  Header retrieval for one message (`GetHeadersAsync`) fails with `LimitExceeded`.
- A header block that MimeKit cannot parse (for example a header over the 64 KiB `MaxHeaderLength`) is listed as a
  message without headers (keyed and sized normally) instead of failing the whole listing, as §7 requires.
- Listing state is committed only after the whole listing succeeded. New messages are re-offered as upserts until the
  coordinator hands back the cursor issued with them (`pop3-ack:{instance}:{generation}`), so a listing whose
  application failed (cache error, dropped connection during `TOP`) loses no message (provider-contract §4.2).
- **Servers without UIDL** (the Phase 2 decision of capabilities.md §3): listing still works; messages are keyed by
  `"hdr:"` + SHA-256 of the re-serialized header block (`#n` suffix for duplicates within one listing), a warning is
  logged, `PermanentDelete` is not offered, and headers/raw retrieval by key are refused. Keys are never derived from the
  Message-ID alone.
- Deletion: fresh `UIDL` in the deleting session, a per-message `UIDL n` re-check, one `DELE` per message, `QUIT`, then a
  new verifying session. Gone → `Confirmed`; still present → `Failed`; connection lost before `QUIT` → `Failed` (RFC 1939:
  nothing committed); `QUIT` sent but response lost and verification impossible → `Ambiguous`; verification blocked by
  `LOGIN-DELAY` → `Pending`. A `-ERR` on one `DELE` fails that message only; `RSET` is never sent.
- `Pending` deletions are resolved by the application without another login (`MessageOperationService` with the
  internal `PendingDeletionVerifier`): the outcome stays `Pending` in the cache, and after each successful
  synchronization cycle of the account the message is looked up in the cache. Gone (a complete UIDL listing no longer
  contained it) → `Confirmed`; still cached after 2 successful cycles that completed after the deletion → `Failed`
  (`DeletionNotApplied`, "still on the server"). Two cycles because the first may have listed the maildrop before the
  deleting session's `QUIT`. A later operation on the message supersedes the check; failed cycles do not count;
  nothing is ever re-sent. The state is persisted by the cache, so after a restart pending deletions of POP3 accounts
  are picked up again on the account's first successful cycle. Resolutions raise
  `MessageOperationService.PendingOperationResolved`. Accepted limitation: a POP3 listing that is `Partial` (duplicate
  or invalid UIDLs on the server) does not prune, so a deleted message can then be reported `Failed`.

Not done in Phase 2: OAuth sign-in UI for IMAP/POP3 (token acquisition is a later phase), GreenMail/real-server
integration tests.

## Sources

- MailKit 5.0.0 nupkg (XML docs, FAQ.md, PortingGuide.md): https://api.nuget.org/v3-flatcontainer/mailkit/5.0.0/mailkit.5.0.0.nupkg
- MailKit release notes: https://github.com/jstedfast/MailKit/blob/master/ReleaseNotes.md
- MailKit source at tag 5.0.0: https://github.com/jstedfast/MailKit/tree/5.0.0 (`MailKit/Net/Pop3/Pop3Client.cs`, `MailKit/Net/Pop3/Pop3Engine.cs`, `MailKit/Net/Imap/ImapClient.cs`, `MailKit/Net/Imap/ImapEngine.cs`, `MailKit/Net/Imap/ImapCommand.cs`, `MailKit/Net/Imap/ImapFolder.cs`, `MailKit/MailService.cs`)
- MimeKit release notes and source: https://github.com/jstedfast/MimeKit/blob/master/ReleaseNotes.md, https://github.com/jstedfast/MimeKit/blob/5.1.0/MimeKit/ParserOptions.cs
- RFC 1939 (POP3), RFC 2449 (POP3 extensions), RFC 2177 (IDLE), RFC 4315 (UIDPLUS), RFC 6851 (MOVE), RFC 7162 (CONDSTORE/QRESYNC), RFC 6154 (SPECIAL-USE), RFC 8474 (OBJECTID), RFC 9051 (IMAP4rev2), RFC 8314 (implicit TLS), RFC 7628 (OAUTHBEARER): https://www.rfc-editor.org/
- Microsoft OAuth for IMAP/POP/SMTP: https://learn.microsoft.com/en-us/exchange/client-developer/legacy-protocols/how-to-authenticate-an-imap-pop-smtp-application-by-using-oauth
- Google IMAP/POP/SMTP: https://developers.google.com/workspace/gmail/imap/imap-smtp, https://developers.google.com/workspace/gmail/imap/xoauth2-protocol
- RFC 3501 §6.3.10 and RFC 9051 §6.3.11 (STATUS MUST NOT on selected mailbox): https://www.rfc-editor.org/rfc/rfc3501, https://www.rfc-editor.org/rfc/rfc9051
- Gmail client limit: https://support.google.com/mail/answer/7126229
- Live pre-auth capability observations (2026-12-09, `openssl s_client`, no login): `outlook.office365.com:993`, `imap.gmail.com:993`, `pop3.seznam.cz:995`
