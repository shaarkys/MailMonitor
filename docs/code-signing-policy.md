# Code signing

**MailMonitor is not digitally signed.** Windows SmartScreen therefore warns when you start the installer, and shows no
known publisher. A file that claims to be a signed MailMonitor is not from this project.

Only preview versions are published for now, marked **UNSIGNED PREVIEW**. A stable version will follow when the files can be signed.

## Check a download

1. Download only from the [releases page](https://github.com/shaarkys/MailMonitor/releases) of this project.
2. Compare the SHA-256 checksum with the file `MailMonitor-<version>-SHA256SUMS.txt` on the same page. In PowerShell:

   ```powershell
   Get-FileHash .\MailMonitor-<version>-win-x64-Setup.exe
   ```

The checksum shows that the download is complete and unchanged. Unlike a signature, it does not prove who published it.

## How the files are built

- The [release workflow](../.github/workflows/release.yml) builds them on GitHub's own computers from a tagged commit of the
  main branch. Files built on a private computer are never published.
- [shaarkys](https://github.com/shaarkys) reviews every change proposed by others and is the only one who publishes versions.
- Files of other projects, such as .NET and the installer framework Velopack, are shipped as their authors published them. Some
  have their authors' signature, some have none. The complete list with licence texts is in the `licenses` folder of the application.

What the application sends and to whom: [privacy](privacy.md).

## Reporting a problem

Report a suspicious file that uses the name of this project through
[private vulnerability reporting](https://github.com/shaarkys/MailMonitor/security/advisories/new).
