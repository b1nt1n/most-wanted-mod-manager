# Build on Windows x64

Use PowerShell 7.3 or later, the .NET SDK (tested with 11.0.100), .NET 10 Desktop Runtime x64 and .NET Framework 4.8. Restore NuGet packages on the first build.

From the repository root, with the official x64 build of [7-Zip 26.06](https://github.com/ip7z/7zip/releases/tag/26.06) installed in its default folder, run

```powershell
$zip = './dist/MWMM-0.1.0-beta.1-win-x64.zip'
./package-portable.ps1 -PublicBeta -OutputArchive $zip
./qa/run-portable-regressions.ps1 -Archive $zip
```

Use `-SevenZipDirectory` to point to another folder containing `7z.exe`, `7z.dll` and `License.txt`. The beta build verifies both binaries and refuses to overwrite an existing ZIP. Keep the [7-Zip source archive](THIRD-PARTY.md) with the release assets.

## Local tests

```powershell
dotnet build NfsMwModTool -c Release
dotnet run --project NfsMwModTool.NewGui.RegressionTests -c Release
./qa/run-transaction-regressions.ps1
```

These tests use fixtures. A game installation, Binary and NFS-VltEd are unnecessary for these commands.
