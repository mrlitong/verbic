# Third-party notices

## NAudio 2.2.1

Audio capture and resampling on Windows use [NAudio](https://github.com/naudio/NAudio), released under the MIT license. Its license is reproduced in [licenses/NAudio.txt](licenses/NAudio.txt).

## Avalonia 12.1.5

Both clients draw their interface with [Avalonia](https://github.com/AvaloniaUI/Avalonia) (the Avalonia packages, including Avalonia.Win32, Avalonia.Native, Avalonia.Skia, Avalonia.HarfBuzz and Avalonia.Themes.Fluent), released under the MIT license. Its license is reproduced in [licenses/Avalonia.txt](licenses/Avalonia.txt). Avalonia brings these components, which ship with the clients:

- [SkiaSharp](https://github.com/mono/SkiaSharp) 3.119.4, MIT license, [licenses/SkiaSharp.txt](licenses/SkiaSharp.txt). Its native library (`libSkiaSharp`) contains Google's [Skia](https://skia.org/) graphics engine, BSD 3-Clause license.
- [HarfBuzzSharp](https://github.com/mono/SkiaSharp) 8.3.1.3, MIT license, [licenses/HarfBuzzSharp.txt](licenses/HarfBuzzSharp.txt). Its native library (`libHarfBuzzSharp`) contains the [HarfBuzz](https://github.com/harfbuzz/harfbuzz) text shaping engine, MIT ("Old MIT") license.
- [ANGLE](https://chromium.googlesource.com/angle/angle) (`av_libglesv2.dll`, package Avalonia.Angle.Windows.Natives, Windows only), BSD 3-Clause license, [licenses/ANGLE.txt](licenses/ANGLE.txt).
- [MicroCom.Runtime](https://github.com/kekekeks/MicroCom) 0.11.6, MIT license, [licenses/MicroCom.Runtime.txt](licenses/MicroCom.Runtime.txt).
- [Tmds.DBus.Protocol](https://github.com/tmds/Tmds.DBus) 0.94.1 (used by Avalonia's Linux support, shipped as part of Avalonia.Desktop), MIT license, [licenses/Tmds.DBus.Protocol.txt](licenses/Tmds.DBus.Protocol.txt).
- The [Inter](https://github.com/rsms/inter) typeface 3.19 by The Inter Project Authors, embedded in Avalonia.Fonts.Inter (a dependency of Avalonia.Headless, which the offscreen previews and self-tests use; the clients do not select it), SIL Open Font License 1.1, [licenses/Inter.txt](licenses/Inter.txt).

The copyright notices and full license texts for Skia, HarfBuzz and their bundled third-party components are reproduced in [the upstream native library notices](licenses/SkiaSharp-HarfBuzzSharp-NOTICES.txt). This is the common `THIRD-PARTY-NOTICES.txt` from the Windows and macOS NativeAssets packages for the versions above.

## .NET

The clients use Microsoft's .NET; the Windows platform layer also uses the Windows Desktop runtime (WPF and Windows Forms components for UI Automation, the keyboard hook thread and the clipboard). Self-contained distributions include runtime components and their accompanying third-party notices. Preserve the license and notice files included by `dotnet publish` when packaging a release.

## Cloud service

The client implements the publicly documented Alibaba Cloud DashScope protocol. Model weights and cloud services are not distributed with the project; API use and billing are governed by the provider's terms.

## Unicode Unihan 17.0.0

Chinese pronunciation recall uses a compressed, derived subset of the [Unicode 17.0.0 Unihan database](https://www.unicode.org/Public/17.0.0/ucd/Unihan.zip), under the Unicode License V3, reproduced in [licenses/Unicode.txt](licenses/Unicode.txt). Copyright © 2025 Unicode, Inc. The derived data retains the `kMandarin`, `kHanyuPinyin`, `kXHC1983` and `kTGHZ2013` readings, removes tone marks, preserves ü as `v`, and groups characters with identical reading sets. It contains no definitions or user dictionary entries.

[tools/build-correction-readings.py](tools/build-correction-readings.py) verifies the upstream archive SHA-256 and reproducibly generates `desktop/Verbic.Core/Data/CorrectionReadings.txt.gz`; the original archive is not distributed.

- Bouncy Castle Cryptography 2.7.0 用于验证 Ed25519 发布签名，许可见 [BouncyCastle.txt](licenses/BouncyCastle.txt)。
- macOS 正式版使用 Sparkle 2.10.1 框架和同版本命令行驱动，许可与内含组件声明见 [Sparkle.txt](licenses/Sparkle.txt)。Windows MSI 由 WiX Toolset 5.0.2 在构建时生成。
