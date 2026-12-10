# ADR 0015: Account autoconfiguration

- **Status:** Proposed — owner approval required (including the open choices in [autoconfig.md §7](../providers/autoconfig.md#7-decisions-needed))
- **Date:** 2026-12-09
- **Related spec sections:** `Instructions.MD` §7.5 (presets, integrity, no downgrades), §8.1 (account wizard), §10; authentication amendment (automatic provider detection, verified presets, autoconfiguration)
- **Related decisions:** [ADR 0006](0006-authentication-architecture.md), [ADR 0016](0016-no-plaintext-protocols.md)

## Context

The amendment requires automatic provider detection from the e-mail address, verified presets and autoconfiguration.
Thunderbird's pipeline is a useful reference but by default also tries `http://` autoconfig, sends the full address to
the ISP, and guesses hosts including cleartext ([autoconfig.md §1](../providers/autoconfig.md#1-reference-how-thunderbird-does-it-verified-from-source-2026-12-09)).
Microsoft Autodiscover v2 and Entra OIDC discovery are not reliable discriminators (they answer for any domain) and
Autodiscover sends the full address to Microsoft ([autoconfig.md §3.1](../providers/autoconfig.md#31-signals-evaluated-tests-run-2026-12-09)).

## Decision (proposed)

Detection order and rules:

1. **Built-in verified presets and OAuth-registry e-mail domains first** (exact domain match;
   `IOAuthProviderRegistry.FindByEmailDomain`, preset bundle domains).
2. **MX-based provider detection** for hosted domains: Microsoft 365 (`*.mail.protection.outlook.com`,
   `*.mx.microsoft`), Google Workspace (`smtp.google.com`, `aspmx.l.google.com` family), and preset `mxSuffixes`. DNS
   results may only *select among* pre-verified presets/registry entries automatically.
3. **HTTPS-only domain autoconfig** (`https://autoconfig.<domain>/mail/config-v1.1.xml`,
   `https://<domain>/.well-known/autoconfig/mail/config-v1.1.xml`), hardened XML parsing, size limits, `plain` entries
   dropped, OAuth metadata in discovered files ignored in standard mode.
4. **RFC 6186 SRV** lookups optional; targets outside the address's registrable domain require user confirmation.
5. **Mozilla ISPDB lookup is opt-in** (advanced toggle, default off), because it sends the domain to a third party.
6. **Never send the full e-mail address** to any lookup by default (no `emailaddress=` parameter; no Autodiscover v2).
7. **Never auto-downgrade security:** implicit TLS is preferred over STARTTLS, plaintext is never offered, a failed
   993/995 probe never falls back to 143/110.
8. **Always show discovered settings** with provenance and trust level (verified preset, domain-asserted autoconfig,
   DNS SRV, third-party DB, probed, manual) and require user confirmation before any credential is entered or sent.
9. Discovered data can never redirect credentials or tokens: OAuth endpoints, client IDs and token-allowed hosts come
   only from the OAuth registry ([ADR 0006](0006-authentication-architecture.md)).
10. Where detection fails (for example behind third-party mail gateways), the user chooses "Microsoft 365", "Google
    Workspace" or "Other (IMAP/POP3)" explicitly; nothing is guessed silently.

## Consequences

- Fewer automatic hits than Thunderbird for small ISPs; manual entry remains available.
- Requires an MX/SRV-capable DNS library on .NET 10 (DnsClient recommended in autoconfig.md §5; not yet added to
  `Directory.Packages.props` — a dependency decision for Phase 2) and an embedded Public Suffix List snapshot.
- Presets ship embedded and may later receive signed, anti-downgrade updates
  ([presets.md §4](../providers/presets.md#4-integrity-and-update-policy)).

## Alternatives considered

| Alternative | Why not chosen |
|---|---|
| Thunderbird defaults (http fallback, full address, cleartext guessing) | Spoofable and privacy-invasive; violates no-downgrade rule. |
| Autodiscover v2 / Entra discovery for detection | Not discriminating; leaks the full address. |
| ISPDB always on | Third-party disclosure of the domain by default. |

## References

- [Account autoconfiguration](../providers/autoconfig.md)
- [Provider presets](../providers/presets.md)
- [Threat model §2.4](../security/threat-model.md)
