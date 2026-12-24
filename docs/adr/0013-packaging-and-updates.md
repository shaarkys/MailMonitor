# ADR 0013: Packaging and updates

- **Status:** Accepted for the Windows installer and the portable ZIP (owner, 2026-12-23). Signing through SignPath
  Foundation was planned; it declined the project on 2026-12-24 and the owner does not pursue it.
  The in-app updater (item 4) is **not implemented** and waits for code signing. Since 2026-12-24 the application can
  check for a newer release and open its download page; it downloads and installs nothing.
- **Date:** 2026-12-09, accepted 2026-12-23
- **Related spec sections:** `Instructions.MD` §16 (installer, portable ZIP, self-contained x64/ARM64, per-user, signed updates), §21 (updater only after core stability)
- **Related decisions:** D7 in [dependencies.md §5](../architecture/dependencies.md#5-decisions-required)

## Context

Windows distribution needs a standard installer, a portable ZIP and self-contained x64 and ARM64 builds, without
administrator rights for routine operation, plus native packaging for Linux and macOS later. Any updater must use
HTTPS, validate signed metadata and artifacts, prevent downgrades and recover from failed updates; a simplistic
download-and-execute updater is forbidden, and updates come only after core functionality is stable.

Verified facts ([dependencies.md §2.10](../architecture/dependencies.md#210-packaging-installers-and-updates)):
Velopack 1.2.161 (MIT) installs per user to `%LocalAppData%` without admin rights, ships ARM64 setup/update binaries
(explicit win-arm64 documentation **UNVERIFIED**), supports signing hooks, delta updates, macOS bundles and Linux
AppImage, and has an optional MSI path. Inno Setup is a classic installer without an updater. WiX v6+ binaries
require the OSMF EULA. MSIX requires a trusted signing certificate and changes paths, notification identity and file
locations.

## Decision

1. **Windows installer:** Velopack per-user `Setup.exe` for `win-x64` and `win-arm64`, self-contained.
2. **Portable ZIP:** self-contained `win-x64`/`win-arm64` archives that run in portable mode
   ([configuration.md §2.2](../architecture/configuration.md#22-portable-mode)).
3. **Code signing: open.** SignPath Foundation declined the project (too little public visibility yet); the owner will not
   apply again. A stable version is never published unsigned; prereleases may be, marked "UNSIGNED PREVIEW"
   ([code signing](../code-signing-policy.md)). Possible later ways: the Microsoft Store (MSIX, signed by Microsoft) or a
   purchased certificate.
4. **Updater:** not enabled before Phase 9 / after core stability. When enabled it uses Velopack's signed-package
   update flow over HTTPS with downgrade protection; no custom download-and-execute code.
5. **Fallback:** if Velopack proves unsuitable (for example on win-arm64), Inno Setup per-user installer without
   auto-update.
6. Linux (AppImage or distribution packages) and macOS (signed, notarized app bundle) packaging is prepared in Phase 8.
7. The installer never modifies unrelated OS settings; autostart is an in-app user choice (`IAutoStartService`).
   The uninstaller removes the autostart entry of the installed copy.
8. **Package ID `<ProductName>.App`.** Velopack deletes `%LocalAppData%\<package ID>` on uninstall, and the application
   keeps its data in `%LocalAppData%\<ProductName>`. The two names must never be equal; the build enforces it.
9. **Releases** are built only by GitHub Actions from a tag ([releasing.md](../deployment/releasing.md)). One Velopack channel
   per architecture. The update feed files are published now, so that a later updater can use them.

## Consequences

- One tool covers installer, ARM64, signing hooks and the later updater.
- Without code signing Windows warns about the installer, and there is no stable release.
- Velopack's `Update.exe` and launcher are unsigned upstream binaries.
- Portable mode stores data next to the executable and has weaker credential guarantees
  ([ADR 0005](0005-secret-storage.md)).

## Alternatives considered

| Alternative | Why not chosen |
|---|---|
| Inno Setup | No updater; kept as fallback. |
| WiX directly | OSMF EULA on binary releases. |
| MSIX as primary | Needs a trusted certificate; sandbox changes notification identity and paths; possible later Store channel. |
| Custom updater | Forbidden by spec §16. |

## References

- [Technology and dependency assessment §2.10, §5 (D7)](../architecture/dependencies.md)
- [Threat model §2.8 update supply chain](../security/threat-model.md)
