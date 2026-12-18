# Third-party notices

The [MIT license](LICENSE) covers MWMM's own code. The following components retain their licenses.

| Component | Terms | Where to find the notice in the ZIP |
| --- | --- | --- |
| [7-Zip 26.06](https://github.com/ip7z/7zip/releases/tag/26.06) | [GNU LGPL, BSD and unRAR restriction](https://www.7-zip.org/license.txt) | `data/tools/7zip/License.txt` |
| [SVG.NET 3.4.8](https://www.nuget.org/packages/Svg/3.4.8) | [Ms-PL](third-party/SVG-3.4.8.txt) | `data/licenses/SVG-3.4.8.txt` |
| [ExCSS 4.2.3](https://www.nuget.org/packages/ExCSS/4.2.3) | [MIT](third-party/ExCSS-4.2.3.txt) | `data/licenses/ExCSS-4.2.3.txt` |
| [Lucide](https://lucide.dev/license) and Feather icons | [ISC and MIT](src/NfsMwModTool.NewGui/Assets/LUCIDE-LICENSE.txt) | `data/licenses/LUCIDE-LICENSE.txt` |
| [Onest](https://github.com/google/fonts/tree/main/ofl/onest) | [SIL OFL 1.1](third-party/Onest-OFL.txt) | `data/PACKAGE-README.md` |
| [.NET 10.0.16 x86 runtime](https://github.com/dotnet/runtime) for the Binary adapter | MIT and third-party notices | `data/licenses/dotnet/` |

MWMM runs the unmodified 7-Zip command line tool as a separate process. Distribute the [matching source archive](https://github.com/ip7z/7zip/releases/download/26.06/7z2606-src.7z) alongside the Windows ZIP.

## Separate downloads

[Binary 2.8.3](https://github.com/SpeedReflect/Binary/releases/tag/v2.8.3) and [NFS-VltEd 4.6](https://nfs-tools.blogspot.com/2019/02/nfs-vlted-v46-released.html) come from their authors. MWMM ships the adapters and downloads the editors on request. The adapters load the editors' assemblies into their own processes. Binary 2.8.3 includes a [GPLv3 license](https://github.com/SpeedReflect/Binary/blob/v2.8.3/LICENSE). The authors' terms apply to these downloads and to any mods you choose to install.

The [dark](src/NfsMwModTool.NewGui/Assets/logo.png) and [light](src/NfsMwModTool.NewGui/Assets/logo-light.png) logos, [application icon](src/NfsMwModTool.NewGui/Assets/app.ico) and garage illustrations were created for MWMM. Game names and trademarks belong to their respective owners.
