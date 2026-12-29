# Comparison of the Rust and the .NET version

Measured on 2026-12-29 on one PC: Windows 11 Pro 26200, x64, 8 logical processors, 32 GB RAM. Rust version 0.1.0-rust.1 against the
.NET version of the same branch (self-contained Release build); package sizes of .NET are those of the published 0.1.0-beta.6. Both
programs used their demo accounts, which make no network connections.

## Targets

| Target | Result | Met |
|---|---|---|
| At least 50 % less private memory when idle | 158.3 MB to 15.0 MB (-91 %) | Yes |
| 20 to 40 MB private memory in the tray | 15.0 MB | Yes, below the range |
| Installer for x64 below 25 MB | 25.4 MB (24.2 MiB) | Only when counted in MiB |
| Start below one second | 0.17 s with a warm file cache; the first start after a restart was not measured | Partly |
| Almost no processor time when idle | Nothing measurable | Yes |

## Program

Median of three rounds; the programs took turns.

| | .NET | Rust |
|---|---|---|
| Start until the window is visible | 2790 ms | 166 ms |
| Window open: private memory / working set | 170.0 / 221.5 MB | 20.4 / 49.1 MB |
| In the tray: private memory / working set | 158.3 / 209.6 MB | 15.0 / 4.0 MB |
| In the tray: processor time per minute | 31 ms | 0 ms |
| In the tray: context switches per second | 84.7 | 0 |

- Idle values cover 30 seconds without new mail. A check of the demo mailbox with a new message costs the Rust version about 0.1 s
  of processor time. With real accounts, open connections and checks add to this in both versions.
- Windows counts processor time in steps of about 16 ms, so 0 means "less than one step".
- The working set in the tray is small because Windows takes unused pages away; private memory is the better number to compare.
- Memory of the browser processes of the formatted view (WebView2) is not included. They run only after that view was opened.

## Sizes

| | .NET | Rust |
|---|---|---|
| Installer x64 | 67.2 MB | 25.4 MB |
| Portable ZIP x64 | 57.3 MB | 14.8 MB |
| Installer ARM64 | 63.2 MB | 21.5 MB |
| Portable ZIP ARM64 | 54.9 MB | 12.7 MB |
| Unpacked x64 | 295 files, 236.7 MB | 3 files, 38.5 MB |

Here MB = 1,000,000 bytes; for memory it is 1,048,576 bytes. About 10 MB of the Rust installer is the updater and
setup program of Velopack.

## Reading and storing messages

| | .NET | Rust |
|---|---|---|
| Read a plain message (2 KB) | 0.249 ms | 0.051 ms |
| Read an HTML message (89 KB), including the check of its links | 11.8 ms | 14.4 ms |
| Read a message with an attachment (990 KB) | 0.729 ms | 0.035 ms |
| Store 20,000 messages in pages of 500 | 880 ms | 436 ms |
| List 5,000 of 20,000 messages | 69.2 ms | 46.5 ms |
| Search in 20,000 messages | 8.3 ms | 8.1 ms |

Large HTML messages are the one case where the Rust version is slower.

## Stability

The Rust version ran for 30 minutes in the tray with the demo accounts, sampled every two minutes. Private memory rose once, from
14.5 MB to about 18.5 MB between minutes 6 and 10, and then stayed between 17.2 and 18.7 MB. Handles stayed between 279 and 353.
With its regular checks it used 781 ms of processor time in 30 minutes. No errors were logged. The .NET version was not run this way.

## Not measured

- The first start after a restart of Windows, ARM64, long runs over days
- Synchronization with a real or simulated mail server; only the storage part is compared above
- Response of the window under load, in numbers

## Repeating it

```powershell
# Close MailMonitor first and leave the PC alone meanwhile (about 11 minutes with three rounds).
./rust/bench/Measure-App.ps1 -Programs @{ Net = '<publish folder>'; Rust = '<publish folder>' } -WorkDirectory <new folder> -Rounds 3

# Reading and storing: first Rust, which creates the test messages, then .NET with the same folder.
cargo run --release --manifest-path rust/Cargo.toml -p mailmonitor-infrastructure --example compare -- <empty folder>
dotnet run -c Release --project rust/bench/dotnet/Compare.csproj -- <the same folder>
```
