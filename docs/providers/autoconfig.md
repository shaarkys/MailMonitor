# Account autoconfiguration (detection pipeline)

> Written for the earlier .NET version. The rules and behavior described here also apply to the current program; names of .NET libraries, types
> and source files refer to the branch [`dotnet`](https://github.com/shaarkys/MailMonitor/tree/dotnet). Current libraries: [dependencies](../architecture/dependencies.md).

Status: design for "enter e-mail address → proposed account settings". Verified on 2026-12-09. Thunderbird's account-creation code is used as a **technical reference only** (comm-central `mail/components/accountcreation/modules/*.sys.mjs`, MPL-2.0). No code is copied.

Goals:

- Find correct, secure settings for a mailbox from the address alone.
- Pick the best provider type (Graph / Gmail API / IMAP / POP3).
- **Never** downgrade security automatically.
- **Never** let discovered data redirect credentials or tokens.
- Show the user what was found and where it came from.

---

## 1. Reference: how Thunderbird does it (verified from source, 2026-12-09)

| Step | Thunderbird behaviour | Source |
| --- | --- | --- |
| Order | `["fromDisk", "fromISP", "fromDB", "forMX"]` run in parallel. The first successful result wins in priority order. Exchange Autodiscover runs separately in parallel. | `FindConfig.sys.mjs` |
| fromISP | URLs in priority order: `https://autoconfig.<domain>/mail/config-v1.1.xml`, `https://<domain>/.well-known/autoconfig/mail/config-v1.1.xml`, then **the same two over `http://`** unless pref `mailnews.auto_config.fetchFromISP.sslOnly` is true. The default is **false**. Query parameter `emailaddress=<full address>` is sent by default (`mailnews.auto_config.fetchFromISP.sendEmailAddress = true`). The code comment admits: "we rely on insecure DNS and http, which means the results may be forged when under attack." | `FetchConfig.sys.mjs`; defaults in `mailnews/mailnews.js` |
| fromDB (ISPDB) | `mailnews.auto_config_url = "https://live.thunderbird.net/autoconfig/v1.1/"` + domain (domain only, no address). `https://autoconfig.thunderbird.net/v1.1/<domain>` also serves the same data (fetched successfully 2026-12-09). | `mailnews/mailnews.js` |
| forMX | DNS MX → base domain of the MX host (eTLD+1, e.g. `mx1.incoming.hoster.com` → `hoster.com`), plus the next sub-domain. Then ISPDB/ISP lookup for those. Comment: "DNS is unprotected, meaning the results could be forged." | `FetchConfig.sys.mjs` |
| Guess | Probe `imap.`, `pop.`, `pop3.`, `smtp.`, `mail.` hosts. Defaults: `guess.sslOnly = false`, `guess.requireGoodCert = true`, timeout 10 s. | `mailnews/mailnews.js`, `GuessConfig.sys.mjs` |
| Exchange | Autodiscover XML (`https://autodiscover.<domain>/autodiscover/autodiscover.xml`, `https://<domain>/autodiscover/autodiscover.xml`, then `http://autodiscover.<domain>/…`), `_autodiscover._tcp` SRV. Redirects are only followed silently to `office365.com`/`outlook.com` (`AUTODISCOVERY_SAFE_DOMAINS`); other redirect domains are "untrusted". | `ExchangeAutoDiscover.sys.mjs` |

Source URLs: https://hg-edge.mozilla.org/comm-central/raw-file/tip/mail/components/accountcreation/modules/FetchConfig.sys.mjs, …/FindConfig.sys.mjs, …/ExchangeAutoDiscover.sys.mjs, https://hg-edge.mozilla.org/comm-central/raw-file/tip/mailnews/mailnews.js. Historic design page: https://wiki.mozilla.org/Thunderbird:Autoconfiguration (a 2008-era proposal and partly outdated).

**Where MailMonitor deliberately differs:** HTTPS-only autoconfig, no automatic cleartext guessing, the full address is not sent by default, and OAuth endpoints are never taken from discovered data.

---

## 2. MailMonitor pipeline

```
input: address  local@domain   (validate: IDN -> punycode via System.Globalization.IdnMapping; reject IP literals)
Stage 0  Shipped presets: exact domain match                         -> trust: Verified
Stage 1  DNS MX (parallel with Stage 2/3)
         - MX suffix matches preset.mxSuffixes                       -> trust: Verified (hosted)
         - Microsoft / Google detection (section 3)                    -> provider type proposal
Stage 2  ISP autoconfig, HTTPS only, in parallel:
           https://autoconfig.<domain>/mail/config-v1.1.xml
           https://<domain>/.well-known/autoconfig/mail/config-v1.1.xml   -> trust: Domain-asserted
Stage 3  RFC 6186 SRV: _imaps._tcp, _pop3s._tcp (then _imap._tcp, _pop3._tcp for STARTTLS)
                                                                     -> trust: DNS-asserted
Stage 4  Optional ISPDB lookup (domain only; also for MX base domain) -> trust: Third-party DB  [decision needed, section 7]
Stage 5  Probe (only if nothing above): imap.<domain>:993, mail.<domain>:993, pop.<domain>:995, pop3.<domain>:995
         TLS with valid certificate required; read CAPABILITY / CAPA; no cleartext, no STARTTLS probing unless user opts in
                                                                     -> trust: Probed
Stage 6  Present result, user confirms; manual edit always possible
```

All network stages have their own timeouts (HTTP 10 s, DNS 5 s, TLS probe 10 s) and share a `CancellationToken` tied to the dialog. Precedence: Stage 0 > MX preset > Stage 2 > Stage 3 > Stage 4 > Stage 5. Conflicting results are shown, never merged silently.

### 2.1 Autoconfig XML handling

- Format: Thunderbird `clientConfig version="1.1"` (`emailProvider/domain`, `incomingServer type="imap|pop3"`, `hostname`, `port`, `socketType` SSL|STARTTLS|plain, `authentication`, `username` with `%EMAILADDRESS%`/`%EMAILLOCALPART%`, optional `oAuth2`). Example of a real provider-hosted file: https://autoconfig.seznam.cz/mail/config-v1.1.xml.
- Parse with `XmlReader` with `DtdProcessing = Prohibit`, `XmlResolver = null`, `MaxCharactersInDocument` = 256 KiB. The HTTP response limit is 256 KiB, `Content-Type` must be XML, and parsing is UTF-8 only.
- `socketType=plain` entries are **dropped**. `STARTTLS` entries are kept but never preferred over `SSL`.
- Authentication mapping: `password-cleartext` → password over TLS. `password-encrypted` → CRAM-MD5 family; we would not choose it over TLS PLAIN/SCRAM (**UNVERIFIED** whether MailKit supports CRAM-MD5 here; irrelevant if we use TLS). `OAuth2` → only usable if the domain or hostname maps to an OAuth registry entry (section 4). `NTLM`/`GSSAPI` are unsupported in v1 and shown as such.
- Redirects: follow at most 3, HTTPS→HTTPS only. Cross-domain redirects are allowed only if the target is the same registrable domain (eTLD+1). Otherwise stop and show the result as untrusted.
- Privacy: by default do **not** append `?emailaddress=`. Some ISPs personalise the config, so the UI offers "Send my full address to <domain> to get personalised settings" as an explicit opt-in (decision needed, section 7).

### 2.2 SRV (RFC 6186)

- Service labels: `_imaps._tcp` (implicit TLS), `_imap._tcp` (STARTTLS-capable), `_pop3s._tcp`, `_pop3._tcp`. Target `.` = service explicitly not offered. Lower priority = preferred; equal priorities follow RFC 2782 weighting. https://www.rfc-editor.org/rfc/rfc6186.html
- Security (RFC 6186 §6): without DNSSEC, the client "SHOULD check that the target FQDN returned in the SRV record matches the original service domain". If the target is outside the queried domain, confirm with the user. TLS certificate validation follows RFC 6125.
- MailMonitor rule: SRV targets outside the address's registrable domain and outside known provider suffixes need explicit user confirmation. TLS validates against the **target host** name, and the account stores the target host. This is permitted by RFC 7817 §3 (https://www.rfc-editor.org/rfc/rfc7817#section-3): for DNS-ID/CN-ID the client MUST use one or more of "(a) the domain portion of the user's email address, (b) the hostname it used to open the connection (without CNAME canonicalization)"; we use (b). RFC 7817 §3 also says that when RFC 6186 discovery is used, the client "MUST also use the domain portion of the user's email address as another 'reference identifier' to compare against an SRV-ID identifier", and SRV-ID support is REQUIRED for clients that support RFC 6186. RFC 6186 §6 (https://www.rfc-editor.org/rfc/rfc6186#section-6) requires RFC 6125 §6 verification when TLS is used, and says MUAs SHOULD ask the user when the SRV target is outside the queried domain. Implementation consequence: .NET's default validation checks only DNS-ID/CN-ID against the SNI host; SRV-ID (`subjectAltName` otherName SRVName, RFC 4985) matching is not built in (**UNVERIFIED**; no .NET API found), so for SRV-discovered targets outside the address's domain the user confirmation above is mandatory, not optional.
- Observed 2026-12-09: `_imaps._tcp.gmail.com` → `imap.gmail.com:993`, `_imaps._tcp.fastmail.com` → `imap.fastmail.com:993`, `_imaps._tcp.icloud.com` → `imap.mail.me.com:993`. None for seznam.cz or gmx.net.

---

## 3. Microsoft and Google detection

### 3.1 Signals evaluated (tests run 2026-12-09)

| Signal | Result | Verdict |
| --- | --- | --- |
| MX = `<token>.mail.protection.outlook.com` | Microsoft documents this as the Exchange Online MX target (https://learn.microsoft.com/en-us/microsoft-365/enterprise/external-domain-name-system-records, updated 2026-12-05). DNSSEC-capable tenants use sub-domains under `mx.microsoft` (Exchange team blog, https://techcommunity.microsoft.com/blog/exchange/implementing-inbound-smtp-dane-with-dnssec-for-exchange-online-mail-flow/3939694) | **Primary M365 signal.** Suffixes: `.mail.protection.outlook.com`, `.mx.microsoft` |
| MX = `*.olc.protection.outlook.com` | Observed for outlook.com and hotmail.com | Consumer Outlook.com signal (along with the static consumer domain list) |
| Autodiscover CNAME `autodiscover.<domain>` → `autodiscover.outlook.com` | Documented M365 DNS record (same Learn page) | Secondary signal (CNAME lookup via DNS library) |
| Autodiscover v2 JSON `https://outlook.office365.com/autodiscover/autodiscover.json/v1.0/<addr>?Protocol=<p>` | Supported protocols returned: "ActiveSync, AutodiscoverV1, EWS, REST, Substrate, SubstrateSearchService". `Protocol=IMAP` → 404 `Protocol_UnsupportedProtocol`. Probes for `someone@gmail.com` and `someone@seznam.cz` **also returned Microsoft endpoints** (HTTP 200, EWS URL). A non-existent domain returned 302 to `autodiscover.<domain>` | **Not a discriminator.** It also sends the full address to Microsoft. **Do not use.** No official reference page for v2 JSON was found (**UNVERIFIED** documentation status) |
| Entra OIDC discovery `https://login.microsoftonline.com/<domain>/v2.0/.well-known/openid-configuration` | Returns a tenant for `gmail.com`, `seznam.cz` and `contoso.com` too (unmanaged/viral tenants) | **Not a discriminator.** Do not use |
| MX = `smtp.google.com` | Current Google Workspace MX. "legacy MX record values are still supported" (values starting with `aspmx`) (https://knowledge.workspace.google.com/admin/domains/set-up-mx-records-for-google-workspace) | **Primary Google Workspace signal.** Suffixes: `smtp.google.com`, `aspmx.l.google.com`, `*.aspmx.l.google.com`. Legacy `aspmx2/3.googlemail.com` (**UNVERIFIED**, include as weak signal) |
| MX = `gmail-smtp-in.l.google.com` | Observed for gmail.com/googlemail.com | Consumer Gmail (static domain list is primary) |

Limits: domains behind third-party mail gateways (Proofpoint, Mimecast, etc.) hide the mailbox host in MX. For those, show "Could not determine provider" and offer explicit "Microsoft 365", "Google Workspace", "Other (IMAP/POP3)" buttons. Never guess silently.

### 3.2 Resulting proposal

| Detected | Proposed provider order (user can change) |
| --- | --- |
| Microsoft 365 / Outlook.com | 1. Microsoft Graph + OAuth, 2. IMAP + OAuth (`outlook.office365.com:993`), 3. POP3 + OAuth (`:995`) |
| Gmail / Google Workspace | 1. Gmail API + OAuth, 2. IMAP + OAuth, 3. IMAP + app password, 4. POP3 variants |
| Preset provider | preset `incoming[]` order |
| Other | discovered IMAP, then discovered POP3 |

---

## 4. Security rules (normative)

1. **HTTPS only** for every HTTP-based lookup. No `http://` autoconfig, ever. (Thunderbird's default allows http; we don't.)
2. **No automatic downgrade.** Discovered `STARTTLS` is never chosen over discovered `SSL`/TLS. `plain` is never offered. A probe failure on 993 never auto-falls back to 143.
3. **Discovered OAuth metadata is never trusted in standard mode.** The `oAuth2` element of autoconfig XML (issuer, authURL, tokenURL, scope) is ignored. OAuth is offered only when the provider resolves (by domain, MX suffix, or hostname suffix) to an entry of the built-in OAuth provider registry. That entry owns the endpoints, client ID, scopes and the list of hosts allowed to receive tokens. Advanced mode may *import* autoconfig OAuth values into a user-defined registry entry, and only after showing them to the user with a warning.
4. **Hostname allow-listing for tokens and credentials.** A token or password for an account is sent only to the confirmed host. Changing the host after setup clears the stored secret binding and requires re-confirmation.
5. **DNS is untrusted.** MX/SRV results can only *select among* pre-verified presets automatically. Hosts derived from DNS outside a preset or the address's registrable domain need user confirmation.
6. **Show provenance.** The confirmation screen shows host, port, security, auth method, and the source with its trust level (Verified preset, Domain-asserted autoconfig, DNS SRV, Third-party DB, Probed, Manual). Untrusted levels get a warning icon.
7. **Certificate validation** during probes uses the same strict policy as runtime (`imap-pop3.md` §2.2). Invalid certificates fail the probe; they are never auto-accepted.
8. **Minimal data disclosure.** Only the domain is sent to third parties (ISPDB) and to the domain's own autoconfig host by default. All lookups are logged (domain, stage, outcome, duration) without the local part.
9. **Integrity of shipped presets**: see `presets.md` §4 (embedded resource + optional ECDSA-signed updates + anti-downgrade).

---

## 5. DNS implementation in .NET

| Option | Facts | Verdict |
| --- | --- | --- |
| `System.Net.Dns` on .NET 10 | Only A/AAAA/host resolution (`GetHostAddresses*`, `GetHostEntry*`). No MX/SRV. | Insufficient |
| `System.Net.Dns.ResolveMxAsync` / `ResolveSrvAsync` / `ResolveTxtAsync` / `ResolveCNameAsync` | New in **.NET 11** only (Learn moniker `net-11.0`; returns `Task<DnsResult<MxRecord>>`; `[UnsupportedOSPlatform("android")]`, `("wasi")`). https://learn.microsoft.com/en-us/dotnet/api/system.net.dns.resolvemxasync?view=net-11.0 | Not available on our .NET 10 LTS target. Revisit when we move to a .NET version that ships it |
| **DnsClient** (DnsClient.NET) NuGet | Latest stable **1.8.0**, published 2024-07-01. License **Apache-2.0**. Targets net472, net6.0, net8.0, netstandard2.0/2.1. No deps on net8.0. Repo `MichaCo/DnsClient.NET` not archived; last push 2026-11-01. MX, SRV, TXT, CNAME supported. https://api.nuget.org/v3-flatcontainer/dnsclient/index.json , https://github.com/MichaCo/DnsClient.NET | **Recommended** for .NET 10. Uses the OS-configured name servers. Wrap it behind `IDnsResolver` so we can switch to the BCL API on .NET 11+. DNSSEC validation by DnsClient: **UNVERIFIED**; assume none |
| DNS-over-HTTPS (Cloudflare/Google JSON) | Encrypts the query, but sends the domain to a third party and bypasses corporate DNS (split-horizon breaks) | Optional advanced setting only. Not the default |

Registrable-domain (eTLD+1) computation for MX base domains needs the Public Suffix List (https://publicsuffix.org/list/). Embed a snapshot as a resource (license MPL-2.0, verified 2026-12-09 from the file header: "This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0", https://publicsuffix.org/list/public_suffix_list.dat) and refresh it with app releases. Do not fetch it at runtime.

---

## 6. UX contract (summary for UI team)

- One field: e-mail address → "Find settings". A progress list shows the stages.
- Result card: provider name, detected type, proposed protocol order, security badge, auth method, provenance + trust level, and provider-specific required user actions (`presets.md` §1.1).
- Buttons: "Use these settings", "Edit manually", "Choose provider manually" (Microsoft / Google / Other).
- Never store a password before the user confirms the final host.

## 7. Decisions needed

1. **ISPDB at runtime**: query `https://live.thunderbird.net/autoconfig/v1.1/<domain>` as a third-party DB (domain-only disclosure, depends on Mozilla service availability and terms; the ISPDB data license is **UNVERIFIED**), or not at all, or only via an advanced toggle. Recommendation: advanced toggle, default off. Our presets plus ISP autoconfig plus SRV cover the listed providers.
2. **`emailaddress=` parameter** to ISP autoconfig: default off (recommended) vs. Thunderbird-compatible on.
3. **Probing (Stage 5)**: on by default with TLS-only, valid-certificate probing (recommended), or off.

---

## 8. Implementation status (Phase 2, 2026-12-10)

Implemented in `src/MailMonitor.Infrastructure/AccountDiscovery/` against the contracts in `src/MailMonitor.Core/AccountSetup/` (`IAccountDiscoveryService`, `AccountDiscoveryOptions`, `AccountDiscoveryResult`, `DiscoveredConfiguration`, `DiscoveryStep`). Registered with `services.AddAccountDiscovery()` (needs `AddMailMonitorInfrastructure` for the OAuth registry). Tested with a fake `HttpMessageHandler` and a fake `IMxResolver` (`tests/MailMonitor.Infrastructure.Tests/AccountDiscovery/`); no real network, DNS or provider was contacted by tests, so behaviour against real autoconfig servers is **not yet tested**.

| Pipeline item | State |
| --- | --- |
| Address validation, IDN → punycode (`IdnMapping`, `UseStd3AsciiRules`), IP literals and quoted local parts rejected | Implemented (`EmailAddressNormalizer`) |
| Stage 0 presets by exact domain; OAuth registry `EmailDomains` | Implemented. A **verified** domain preset ends discovery without any network request |
| Stage 1 MX (DnsClient 1.8.0, OS resolver, 5 s) | Implemented. MX hosts may only select a shipped preset (`mxSuffixes`); Microsoft 365 and Google Workspace are presets with MX suffixes only |
| Stage 2 HTTPS autoconfig (`autoconfig.<domain>`, then `.well-known`) | Implemented, in parallel with MX. 10 s per request, overall budget `AccountDiscoveryOptions.Timeout` (default 20 s, max 2 min); on timeout partial results are returned and unfinished steps are marked `TimedOut` |
| Stage 3 SRV (RFC 6186) | **Not implemented** in Phase 2 (`DiscoverySource.SrvRecord` reserved) |
| Stage 4 ISPDB | Implemented, opt-in (`AllowIspdbLookup`, default off); only queried when MX and domain autoconfig found nothing; sends the domain only (`https://autoconfig.thunderbird.net/v1.1/<domain>`) |
| Stage 5 probing | **Not implemented.** Instead, when nothing else was found, `imap.<domain>:993` and `pop.<domain>:995` (implicit TLS only) are returned as `DiscoverySource.Guess`, never recommended, with note `GuessRequiresConnectionTest`; the wizard must connection-test them |

Decisions taken in the implementation (owner approval of ADR 0015 still pending):

- `emailaddress=` is sent only with `SendEmailAddressToAutoconfig` (default off) and never to the ISPDB. Step targets and logs never contain the query string or the address; log lines contain the domain, stage and outcome only. The named HTTP client has the factory's request logging removed.
- Redirects: handled manually (`AllowAutoRedirect=false`), at most 3, https only, no user info, and only to the e-mail domain or its sub-domains (stricter than the eTLD+1 rule above, so no Public Suffix List is needed yet). ISPDB redirects must stay on `autoconfig.thunderbird.net`.
- Responses: status 200, `Content-Type` `application/xml`, `text/xml` or `*+xml`, charset UTF-8/ASCII, at most 256 KiB, strict UTF-8 decoding. XML: `DtdProcessing.Prohibit`, `XmlResolver = null`, `MaxCharactersInDocument` 256 KiB, at most 32 `incomingServer` entries inspected, at most 16 candidates per result.
- `socketType` `SSL` → implicit TLS, `STARTTLS` → STARTTLS required (always ordered after implicit TLS entries, with note `StartTlsOnly`), `plain` → dropped with a `plain-socket-dropped` step. `password-cleartext` → Password; `OAuth2` → offered only if a registry entry's resource allows that exact host; the `oAuth2` element is ignored (`discovered-oauth-ignored`). Other mechanisms are dropped.
- Server host names from discovered documents must be DNS names (no IP literals, no user info, ports 1..65535). Hosts outside the e-mail domain that are not hosts of a verified preset are flagged `IsHostOutsideEmailDomain` and never recommended.
- `Recommended` marks at most one candidate: the first one that is not a guess, not outside the domain, verified if it comes from a preset/registry, and, if OAuth-only, backed by a configured registration that does not need a broad scope.
