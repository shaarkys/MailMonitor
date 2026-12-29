# Building the Rust version

## Requirements

- Windows 10 or 11, Visual Studio 2022 (or its Build Tools) with the C++ tools and a Windows SDK
- `rustup`; the version of Rust comes from `rust/rust-toolchain.toml`
- For packages: the .NET SDK (only for the packaging tool `vpk`), PowerShell 7.4, `cargo-about` and `cargo-cyclonedx`
- For ARM64: the ARM64 C++ tools of Visual Studio and `clang` on `PATH`. Without them `-Toolchain gnullvm` with
  [llvm-mingw](https://github.com/mstorsjo/llvm-mingw) works as well.

## Development

```powershell
cd rust
cargo build                       # target/debug/MailMonitor.exe
cargo test --workspace
cargo clippy --workspace --all-targets -- -D warnings
cargo fmt --all --check
cargo deny check                  # advisories, licences, sources
cargo audit
```

Test the program with a copy that cannot touch your own data: put `MailMonitor.exe` into an empty folder together with an empty file
`portable.flag` and start it with `--demo`. It uses the same single-instance name as the .NET version, so close that one first.

## Packages

```powershell
./rust/build/Build-RustPackages.ps1 -Version 0.1.0-rust.1 -Runtime win-x64 -OutputDirectory ./artifacts/rust
```

This creates in `artifacts/rust/assets`: the installer, the portable ZIP, the SBOM (CycloneDX) and the checksums. The installer uses
the package id of the .NET version: installing one replaces the other, with the same settings and database. The packages are not signed.

The workflow `.github/workflows/rust.yml` checks every change of the `rust` folder. Started by hand, it also builds the packages as
artifacts of the run. It never creates a release.
