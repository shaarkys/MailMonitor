# ADR 0020: Slint for the user interface of the Rust version

- **Status:** Accepted (owner, 2026-12-29), implemented on the branch
- **Date:** 2026-12-29

## Context

A native desktop interface is required: no browser-based main window. Candidates were Slint and Iced. A prototype of the main window
was built with each: a list with 10,000 messages, release build, default fonts, measured on the same PC (Windows 11, x64).

| | Slint 1.19.1 (software renderer) | Iced 0.14.0 |
|---|---|---|
| Private memory | 9.6 MB | 215.9 MB |
| Working set | 33.4 MB | 226.4 MB |
| Time to window | 407 ms | 192 ms |
| Idle CPU | 0 ms | 0 ms |
| Program size | 8.34 MB | 2.4 MB |
| Virtualized list | built in | none; the prototype used a plain column |
| Screen readers (AccessKit) | yes | no |
| Native menu bar | yes | no |
| Licence | GPL-3.0, royalty-free 2.0 or commercial | MIT |

The Iced figure includes the missing virtualization, so it overstates the difference. The missing accessibility alone rules it out.

## Decision

Slint with the winit backend and its software renderer. The GPU renderers cost memory and start time and bring nothing for lists and
text.

Windows features that Slint does not have are small, documented calls through windows-rs: owner and modal windows, activation, session
end, popup without focus, tray, coverage of the main window.

Slint is used under the **Royalty-free Desktop, Mobile, and Web Applications License 2.0**. It allows use in a desktop application of any
licence on the condition that the About window shows the `AboutSlint` widget. The licence text is part of every package. It does not
allow embedded systems or publishing Slint itself alone. Someone who builds from this repository gets Slint from crates.io under the
same choice of licences.

## Consequences

- The attribution widget must not be removed from the About window.
- The main window exists only while it is open. In the tray only its state stays in memory.
- Column widths shrink in proportion when the window is narrow; there is no horizontal scrolling in the message list.
- Slint has no accessibility role for tree items. The account tree uses list items with their level in the name.
