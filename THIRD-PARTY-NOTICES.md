# Third-party notices

The program contains the libraries listed in [docs/architecture/dependencies.md](docs/architecture/dependencies.md) and the crates they
need. The build writes the complete list with all licence texts into the file `THIRD-PARTY-NOTICES.md` of every package
(`build/Build-Installer.ps1`, `cargo about`); Help > About opens it. Each release also has an SBOM for each architecture.

Two components have licence texts that are not part of their crates; they are in [rust/licenses](rust/licenses):

- [Slint](https://slint.dev) 1.19.1, used under the Slint Royalty-free Desktop, Mobile, and Web Applications License 2.0
- Microsoft Edge WebView2 loader

The application icon (envelope with a monitoring badge) is an original design. No PopMan or other proprietary artwork is used.

## Fluent UI System Icons

- Source: <https://github.com/microsoft/fluentui-system-icons>, package `@fluentui/svg-icons`.
- Use: SVG files in `rust/crates/desktop/ui/icons`; three of the small ones are scaled from the 20 px size.
- License: MIT.

```text
MIT License

Copyright (c) 2020 Microsoft Corporation

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Velopack

The setup program and `Update.exe` come from [Velopack](https://github.com/velopack/velopack) (MIT License, Copyright © Velopack Ltd. All rights reserved.).
