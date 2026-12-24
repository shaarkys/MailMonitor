# ADR 0017: Formatted message view

- **Status:** Accepted; remote pictures are now possible on request ([ADR 0018](0018-remote-pictures.md))
- **Date:** 2026-12-24
- **Related spec sections:** `Instructions.MD` §8.6
- **Related threats:** T-MAIL-1, T-MAIL-2, T-MAIL-3, T-MAIL-8 ([threat-model.md](../security/threat-model.md))

## Context

Messages were shown as text only. Many messages (newsletters, invoices, notifications) are hard to read that way, and the owner
asked for a formatted view. The specification allows an optional HTML view if rendering is isolated, scripts are off, network
access is impossible and a restrictive allowlist sanitizer is used. Remote pictures stay excluded.

## Decision

1. **Text stays the default.** The "Formatted" switch in the preview turns the view on; the choice is stored
   (`showFormattedMessages`).
2. **Rebuild, do not filter.** `HtmlMessageSanitizer` tokenizes the HTML and writes a new page from an allowlist of elements,
   attributes and picture types. Text and values are decoded and encoded again. Pictures are embedded only when they are part of
   the message; remote ones become a placeholder. Styles lose every resource reference and every property that adds text.
3. **Render in WebView2** (`FormattedMessageView`, package `Avalonia.Controls.WebView`), which runs in separate sandboxed
   processes, with these independent restrictions:
   - a content security policy in the page (`default-src 'none'`, only `data:` pictures and inline styles);
   - scripts, web messages, dialogs, developer tools, context menu and host objects off;
   - every host name unresolvable and every address, including this computer, sent to a proxy that does not exist;
   - private mode, with a working folder of its own;
   - every navigation and new window cancelled.
4. **Links hold only an index** with a random part per message. A click goes through the same link check and question as the link
   list. The tooltip shows the real address; tooltips of the sender are removed.
5. **Fail closed.** If the component is missing, a restriction cannot be applied or the component crashes, the text is shown. The
   old EdgeHTML engine is never used. Creating the page has a time limit of its own, so a hostile message cannot cost the text.

## Verification

- Local test server, WebView2 159, 2026-12-24: a page with remote pictures, styles, frame, refresh and script made 6 requests
  without restrictions, and none with the network restriction alone, with the policy alone, or with all of them. The view as
  shipped made none for an uncleaned page either, and no script ran.
- `FormattedMessageTests`, `FormattedPreviewTests`.
- Two security reviews on 2026-12-24; their findings (ways to show another text than the checked one in a link, repeated decoding
  of one picture, invisible characters in styles, late clicks) are fixed and have tests.

## Alternatives

- **Own renderer on Avalonia controls:** no browser, but it would show most real messages wrongly.
- **Open the message in the default mail program:** possible in addition; it gives up control over remote content.
- **Microsoft's WebView2 .NET package:** needs built-in COM support, which the application turns off.

## Consequences

- Windows only. Elsewhere, or without WebView2 (part of Windows 11, usually present on Windows 10), there is no switch.
- Messages over about 1.4 MB as a page are shown as text; pictures that do not fit are left out and counted in a notice.
- Remaining risk: weaknesses of the browser engine itself (updated by Windows, sandboxed), a crash dump of the component could
  contain parts of a message, and the warning about a misleading link is a help, not a guarantee: a picture can show any address,
  and styles can place a link over unrelated text. The tooltip and the question show the real
  address; whoever turned the question off for links without a warning relies on the tooltip.
