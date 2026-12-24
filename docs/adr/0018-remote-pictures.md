# ADR 0018: Pictures from the internet in formatted messages

- **Status:** Accepted
- **Date:** 2026-12-24
- **Related spec sections:** `Instructions.MD` §8.6
- **Related threats:** T-MAIL-2, T-MAIL-8, T-MAIL-9 ([threat-model.md](../security/threat-model.md))
- **Changes:** [ADR 0017](0017-formatted-message-view.md), which excluded remote pictures

## Context

Many newsletters and shop messages consist mostly of pictures stored on the internet. The specification says not to load them,
because a download tells the sender that, when and from which address a message was opened. The owner asked for the choice, with
a warning, in the settings and in the message.

## Decision

1. **Off by default.** A formatted message shows placeholders. Pictures are loaded only after "Load pictures" in that message, or
   automatically when the user turns that on (`loadRemotePictures`). Both places say what the sender learns.
2. **Never automatic in junk folders**, in folders below them, nor when the kind of the folder cannot be found out. The button still works there.
3. **The application downloads, the view stays offline.** `RemotePictureLoader` loads the files; the view of ADR 0017 keeps all its
   restrictions and gets each picture as embedded data in place of its placeholder. Placeholder names are random for every message.
4. **Limits of a download:**
   - https on the standard port only; http addresses are changed to https; addresses with credentials are refused; at most
     5 redirects, each checked the same way;
   - only public internet addresses. The application resolves the name itself and connects to the checked address, so a message
     cannot reach this computer, a router or a company server;
   - addresses inside a server's certificate (missing issuers, revocation lists) are not followed: Windows would request them
     itself, past the address check. The certificate is validated without them;
   - no cookies, referrer, credentials or application name;
   - PNG, JPEG, GIF and WebP, recognized by content;
   - 5 MB and 15 seconds per picture; 20 MB (every use of a picture counts) and 100 different pictures per message.
5. **Pictures only.** Styles, fonts, backgrounds and frames are still never loaded, and neither are pictures declared as hidden or
   as 3 pixels or smaller in their own attributes or style. Text view loads nothing.
6. Pictures are kept in memory while the message is shown and are not written to disk.

## Verification

- `RemotePictureLoaderTests`, `FormattedMessageTests`, `FormattedPreviewTests`.
- By hand with WebView2 159 on 2026-12-24: real downloads of PNG and WebP; a web page and a server with an expired certificate were
  refused; pictures of 5 MB and 100 pictures were shown; after fast switching no picture appeared in another message; the view
  made no request to a local test server.

- A security review on 2026-12-24 found certificate addresses, the total size of repeated pictures, subfolders of junk folders and
  other spellings of small sizes; all are fixed and have tests.

## Alternatives

- **Let the browser component load them:** it would need network access, and with it every other way to call out of a message.
- **A proxy that hides the user's address:** needs a server of the project, which the application does without.

## Consequences

- A junk folder that the server does not mark, and whose name is not recognized (English and Czech), counts as a normal folder.
- A tracking picture without a declared size, or hidden in an unusual way, is loaded like any other one. Loading pictures always tells the sender something.
- Networks that reach the internet only through a proxy show no pictures: a proxy would resolve names itself and defeat the
  address check.
- Pictures on servers without https, with an incomplete or revoked certificate chain that needs a download to be judged, or in other formats (SVG, AVIF), stay placeholders.
