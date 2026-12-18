#requires -Version 7.3
param([Parameter(Mandatory)][string]$Archive)
$ErrorActionPreference = 'Stop'
$path = (Get-Item -LiteralPath $Archive).FullName
$zip = [IO.Compression.ZipFile]::OpenRead($path)
try {
    $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($entry in $zip.Entries) {
        $name = $entry.FullName
        if (($name -cne 'MWMM.exe' -and !$name.StartsWith('data/', [StringComparison]::Ordinal)) -or
            $name -match '(^|/)(\.\.?|Assets|speed\.exe|Binary\.exe|NFS-VltEd\.exe)(/|$)|[:\\]|\.pdb$' -or !$names.Add($name)) {
            throw "Unexpected archive entry: $name"
        }
    }
    foreach ($file in 'MWMM.exe','data/NfsMwModTool.exe','data/PACKAGE-README.md','data/package-manifest.json',
        'data/tools/7zip/7z.exe','data/tools/7zip/7z.dll','data/tools/7zip/License.txt',
        'data/tools/binary-host/NfsMwBinaryHost.exe','data/tools/vlt/NfsMwVltHost.Net48.exe',
        'data/tools/vlt/NfsMwVltHost.Net48.exe.config','data/licenses/LUCIDE-LICENSE.txt',
        'data/licenses/ExCSS-4.2.3.txt','data/licenses/SVG-3.4.8.txt','data/licenses/dotnet/LICENSE.TXT',
        'data/licenses/dotnet/THIRD-PARTY-NOTICES.TXT') {
        if (!$names.Contains($file)) { throw "Missing $file" }
    }
    if ($names.Count -ne 15) { throw "Expected 15 files, got $($names.Count)" }
    'PASS only MWMM.exe and data at top level, all tools and notices present'
    $reader = [IO.StreamReader]::new($zip.GetEntry('data/package-manifest.json').Open())
    try { $manifest = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
    [void]$names.Remove('data/package-manifest.json')
    foreach ($file in $manifest.files) {
        $entry = $zip.GetEntry($file.path)
        if (!$entry -or !$names.Remove($file.path) -or $entry.Length -ne $file.length) { throw "Bad record for $($file.path)" }
        $stream = $entry.Open()
        try { $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
        finally { $stream.Dispose() }
        if ($hash -ne $file.sha256) { throw "Hash mismatch for $($file.path)" }
    }
    if ($names.Count) { throw 'Incomplete manifest' }
    "PASS verified lengths and hashes of all $($manifest.files.Count) payload files"
} finally { $zip.Dispose() }
