# ADR 0024: ChatGPT Dots as a target of the handover

- **Status:** Accepted (owner, 2026-12-30). Implemented. Tried on 2026-12-30 with the demo mode: a real Dot was notified through the automatic tunnel and read the messages. Not verified: running for more than a day
- **Date:** 2026-12-30
- **Related:** [ADR 0023](0023-handing-messages-to-agents.md), [Privacy](../privacy.md), [Threat model](../security/threat-model.md)

## Context

[ADR 0023](0023-handing-messages-to-agents.md) defines which messages may be handed over. A Dot cannot be called from outside: it watches an
event of an MCP server and then uses the tools of that server. A trial with invented data showed that a Dot wakes up on such an event and
reads the matching case.

## Decision

1. **One entry per Dot.** Every Dot is a target of its own (kind `chatgpt-dot`). Its random ID is the profile that the Dot watches.
2. **Local endpoint.** The application offers an MCP endpoint at `127.0.0.1` (port 8791 or the next free one). It listens only while the handover is
   turned on and a Dot is set up. Every request needs a random password of 256 bits; requests of browser pages and with foreign host
   names are refused. The size and time of requests and the number of connections are limited.
3. **Tunnel started by the application** (owner, 2026-12-30; before, the user had to start it by hand with key and password). ChatGPT
   reaches the endpoint through the tunnel client of OpenAI, which the user downloads and chooses once. It is not part of the application.
   - Only this one program is started, never by a rule or a message. A fingerprint (SHA-256) of it and of the `cloudflared` next to it is
     stored; a changed file is not started until the user chooses it again. Programs on network paths are refused.
   - The OpenAI key is kept in the secret store. Key and password reach the program only through its environment, never through the
     command line, and are not shown again. A key limited to the permissions Tunnels: Read + Use is enough.
   - It runs without a window, only while the endpoint is open, and ends with the application, also when that is killed (job object). After
     it ended by itself it is started again after 5 seconds, 30 seconds, 2 minutes and then every 10 minutes.
   - The window shows the state that the program reports on this computer. Its output is not read or logged.
4. **Notification without data.** The event contains only random IDs. It is signed and sent over HTTPS to the address that ChatGPT gave when it
   subscribed. The address must be public, have a valid certificate and answer a challenge; redirects are not followed.
5. **Reading.** `get_case` returns sender, subject and time of receipt of one case, marked as untrusted, and with the choices of the rule also
   its text and a list of attachments; `get_attachment` returns one of them. Every read checks all conditions of ADR 0023 again, also after
   the download. A message can be read for at most 24 hours, and repeatedly only within 30 minutes of the first time (10 minutes
   before attachments were added).
   - The message is downloaded for each read, one at a time, only from its own account and without marking it as read. Limits: 25 MiB per message, 45 seconds, 30
     downloads per case, 100 000 characters of text, 50 attachments of up to 5 MiB.
   - Text without a file name is never treated as an attachment, so that it does not leave without the choice for the text. Before anything
     is passed, the message is compared with the queued one (Message-ID, sender and subject). A message without a Message-ID cannot be
     compared fully.
   - Attachments of dangerous types, by name or as Windows programs by content, are only listed. When the message cannot be downloaded, the agent gets the other data and a note.
6. **Repeating is allowed here.** An event that was not confirmed is sent again with the same ID, so that the receiver recognizes it. The
   user can have the Dot notified again of a message it did not read; that is a new event.
7. **Ending.** Turning the handover off, removing the last Dot or creating a new connection ends the tunnel, closes the endpoint at once,
   together with open connections, and deletes the subscriptions. Password and subscriptions are kept in the secret store only. Removing the
   last Dot also deletes the OpenAI key; a new connection keeps the tunnel and its key.

## Dependencies

| Package | Reason |
| --- | --- |
| `rmcp` (exact version) | Official Rust SDK of MCP. The event extension is young, so an update needs a new trial |
| `axum`, `hyper`, `hyper-util` | HTTP server for the endpoint; `hyper` also sends the events |
| `webpki-roots` | Certificates of public authorities for the event addresses, independent of additions to the Windows store |
| `hmac`, `subtle` | Signature of events; comparison of secrets in constant time |

## Consequences

- An accepted event does not prove that the Dot acted. The history therefore distinguishes "notified" and "read". What the Dot did with the
  message is visible only in ChatGPT.
- It works only while the computer and the application run. The tunnel must not be limited to IP
  addresses: in the trial the Dot was then notified, but its reading was refused. The reading comes from
  changing addresses of OpenAI, not from the address of the user.
- All Dots use one password, because the tunnel has one. The random IDs of profiles and cases keep them apart.
- The tunnel runs only next to the open endpoint, so another program that takes the port does not get the password from it. This does not hold
  for a tunnel that the user starts besides the application.
- The tunnel client is not signed with a Windows certificate. The application cannot tell whether the chosen file is genuine; the user
  downloads it from OpenAI, which publishes checksums. It runs with the rights of the user. A program that already runs with these
  rights could read the key and the password; this is outside of what the application can prevent.
