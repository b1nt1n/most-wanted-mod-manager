param(
    [Parameter(Mandatory)][string]$OutputArchive,
    [string]$SevenZipDirectory = (Join-Path $env:ProgramFiles '7-Zip'),
    [string]$Version = '0.1.0-beta.1',
    [switch]$PublicBeta
)

$ErrorActionPreference = 'Stop'
$OutputArchive = [IO.Path]::GetFullPath($OutputArchive)
if (Test-Path -LiteralPath $OutputArchive) { throw "Archive already exists: $OutputArchive" }

$binaryRuntimeVersion = '10.0.16'
foreach ($project in 'NfsMwModTool', 'NfsMwModTool.NewGui') {
    dotnet publish (Join-Path $PSScriptRoot $project) -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true --nologo -p:DebugType=none -p:DebugSymbols=false "-p:Version=$Version"
    if ($LASTEXITCODE -ne 0) { throw "Build failed: $project" }
}
dotnet build (Join-Path $PSScriptRoot 'NfsMwVltHost.Net48') -c Release --no-incremental --nologo -p:DebugType=none -p:DebugSymbols=false "-p:Version=$Version"
if ($LASTEXITCODE -ne 0) { throw 'VLT adapter build failed' }
dotnet publish (Join-Path $PSScriptRoot 'NfsMwBinaryHost') -c Release --self-contained true `
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true "-p:RuntimeFrameworkVersion=$binaryRuntimeVersion" `
    -p:DebugType=none -p:DebugSymbols=false "-p:Version=$Version" --nologo
if ($LASTEXITCODE -ne 0) { throw 'Binary adapter build failed' }
$runtimePackages = dotnet msbuild (Join-Path $PSScriptRoot 'NfsMwBinaryHost') -getProperty:NuGetPackageRoot -nologo
if ($LASTEXITCODE -ne 0) { throw 'Could not locate runtime notices' }
$binaryRuntime = Join-Path ($runtimePackages.Trim()) "microsoft.netcore.app.runtime.win-x86\$binaryRuntimeVersion"

$staging = Join-Path ([IO.Path]::GetTempPath()) ('mwmm-portable-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $staging | Out-Null
$staging = (Resolve-Path -LiteralPath $staging).ProviderPath
$partialArchive = $OutputArchive + '.tmp-' + [Guid]::NewGuid().ToString('N')
try {
    function Copy-Payload([string]$Source, [string]$Destination, [string[]]$Files) {
        New-Item -ItemType Directory -Path $Destination -Force | Out-Null
        foreach ($file in $Files) {
            Copy-Item -LiteralPath (Join-Path $Source $file) -Destination $Destination -Recurse
        }
    }

    $data = Join-Path $staging 'data'
    Copy-Payload (Join-Path $PSScriptRoot 'NfsMwModTool.NewGui\bin\Release\net10.0-windows\win-x64\publish') $staging @('MWMM.exe')
    Copy-Payload (Join-Path $PSScriptRoot 'NfsMwModTool\bin\Release\net10.0\win-x64\publish') $data @('NfsMwModTool.exe')
    Copy-Payload (Join-Path $PSScriptRoot 'NfsMwModTool.NewGui\Assets') (Join-Path $data 'licenses') @('LUCIDE-LICENSE.txt')
    Copy-Payload (Join-Path $PSScriptRoot 'NfsMwVltHost.Net48\bin\Release\net48') (Join-Path $data 'tools\vlt') @(
        'NfsMwVltHost.Net48.exe', 'NfsMwVltHost.Net48.exe.config'
    )
    Copy-Payload (Join-Path $PSScriptRoot 'NfsMwBinaryHost\bin\Release\net10.0\win-x86\publish') `
        (Join-Path $data 'tools\binary-host') @('NfsMwBinaryHost.exe')
    $sevenZip = Join-Path $data 'tools\7zip'
    Copy-Payload $SevenZipDirectory $sevenZip @('7z.exe', '7z.dll', 'License.txt')
    $sevenZipVersion = (Get-Item -LiteralPath (Join-Path $sevenZip '7z.exe')).VersionInfo.ProductVersion
    if ($PublicBeta) {
        $verified = @{
            '7z.exe' = 'DC0493429FE28136FCB177A0E77C9875CBB3B0BFF5F2F8EEBA4DF302E98CEF76'
            '7z.dll' = '500DB9EB17F3C21B729BA41DD02ECFE1823DA05028C7E4BA129084CC74CC364E'
        }
        foreach ($file in $verified.Keys) {
            if ((Get-FileHash -LiteralPath (Join-Path $sevenZip $file) -Algorithm SHA256).Hash -ne $verified[$file]) {
                throw "Public beta requires the verified 7-Zip 26.06 files: $file failed verification"
            }
        }
    }
    Copy-Payload (Join-Path $PSScriptRoot 'third-party') (Join-Path $data 'licenses') @('SVG-3.4.8.txt', 'ExCSS-4.2.3.txt')
    Copy-Payload $binaryRuntime (Join-Path $data 'licenses\dotnet') @('LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT')

    $heading = if ($PublicBeta) { "Public beta $Version." } else { "Local release candidate $Version." }
    $onestLicense = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'third-party\Onest-OFL.txt') -Raw -Encoding utf8
    $projectLicense = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'LICENSE') -Raw -Encoding utf8
    @"
# Most Wanted Mod Manager

$heading

Unofficial mod manager for Need for Speed: Most Wanted (2005), version 1.3.
This project is not endorsed by or affiliated with EA or its licensors.

1. Extract the entire ZIP and open MWMM.exe. Keep the data folder next to it.
2. Choose your language, game folder and mod. If prompted, click **Download and set up**.
   MWMM downloads only the missing tools from their authors' links, verifies the archives,
   unpacks them for your Windows account and checks the selected mod again. Confirm installation separately.
3. Optional tools are available in Settings > Mod tools. The … menu lets you choose an archive or open the author's page.
   The tools are distributed separately by their authors. See [Binary 2.8.3](https://github.com/SpeedReflect/Binary/releases/tag/v2.8.3)
   and [NFS-VltEd 4.6](https://nfs-tools.blogspot.com/2019/02/nfs-vlted-v46-released.html).
4. Open Mods > Recommended for the widescreen and crash fixes. Choose the game folder first,
   then use Download and install on the fix you need.
   MWMM sets SkipIntro to 0 when installing Widescreen Fix to avoid a startup crash.
5. To uninstall a mod, close the game, open Mods > My mods, and choose Remove and restore files.
6. MWMM backs up your profiles and car presets before installing or updating a mod.
   Close the game and open Settings > Game saves > View backups to back up manually or
   restore one profile or all profiles. MWMM keeps the current saves before restoring.
   Backups belong to the active save folder. Settings.ini and unrelated files stay untouched.
   Keep the same car mods when loading an existing profile. If it looks damaged, avoid saving
   over it and restore the original mods first. New backups record the mods managed by MWMM.
7. For SunSet, use Install TexWizard when prompted. MWMM verifies the author's Most Wanted
   archive and checks SunSet again. Review the texture pack update before you confirm it.
8. For supported Ed The Car Dealer add-ons, choose the archive and install the complete car.
   MWMM uses Binary and NFS-VltEd to register it automatically. If Unlimiter is missing,
   choose Set up Unlimiter, review its options and return to your selected car. With existing
   saves, use the regular installation and follow the prompts to save each profile.
   For missing ASI support, MWMM can offer Widescreen Fix with its loader.
   The mod sets the career unlock requirement. Incomplete or unsupported packages are blocked.

Windows prerequisites: [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)
and .NET Framework 4.8 for VLT scripts.

This package uses 7-Zip $sevenZipVersion to read archives. 7-Zip uses the GNU LGPL, BSD licenses and the unRAR restriction.
See [7-Zip](https://www.7-zip.org/) and tools/7zip/License.txt.
[Source for 7-Zip 26.06](https://github.com/ip7z/7zip/releases/download/26.06/7z2606-src.7z).
Notices for SVG.NET, ExCSS, the .NET x86 runtime, and Lucide are in the licenses folder.

## По-русски

Распакуйте весь архив и запустите MWMM.exe. Оставьте папку data рядом с MWMM.exe.
Выберите язык и папку игры.
На вкладке «Моды → Рекомендуемые» можно установить два базовых исправления. Для удаления
закройте игру и откройте «Моды → Мои моды → Подробнее → Удалить и восстановить файлы».
Если моду нужны дополнительные программы, нажмите «Скачать и настроить». Менеджер скачает
их по ссылкам авторов, проверит архивы, распакует и снова проверит мод. Установка мода
потребует отдельного подтверждения. Если архив уже есть, откройте «Настройки → Программы для модов →
Управление» и в меню «…» выберите «Выбрать архив».

Перед установкой или обновлением мода менеджер сохраняет профили и настройки машин.
Закройте игру и откройте «Настройки → Сохранения игры → Открыть копии». Здесь можно
создать копию вручную или восстановить один профиль либо все сразу. Перед восстановлением
менеджер сохранит текущий прогресс. У каждой папки сохранений своя история копий.
Settings.ini и посторонние файлы останутся на месте.

Новые копии запоминают состав модов, установленных через менеджер. Если после удаления
машины игра считает профиль повреждённым, не перезаписывайте его. Сначала верните
прежние версии модов. Для машин в поддерживаемом формате Ed The Car Dealer выберите
архив машины. Если нужен Unlimiter, нажмите «Настроить Unlimiter», проверьте параметры
и подтвердите установку. Если уже есть сохранения, выберите обычную установку
и следуйте подсказкам для каждого профиля. Затем вернитесь к выбранной машине.
Если нужен загрузчик ASI, менеджер может предложить Widescreen Fix вместе с загрузчиком.
Менеджер зарегистрирует машину через Binary и NFS-VltEd. Когда она откроется в карьере,
зависит от мода.

Если при выборе SunSet нужна программа TexWizard, нажмите «Установить TexWizard».
Менеджер проверит архив автора и снова проверит SunSet. Перед установкой подтвердите
добавление текстур в настройки TexWizard. Остальные наборы останутся подключёнными.

## MWMM

$projectLicense

## Onest

$onestLicense
"@ | Set-Content -LiteralPath (Join-Path $data 'PACKAGE-README.md') -Encoding utf8

    $files = @(Get-ChildItem -LiteralPath $staging -File -Recurse | Sort-Object FullName | ForEach-Object {
        @{
            path = [IO.Path]::GetRelativePath($staging, $_.FullName).Replace('\', '/')
            length = $_.Length
            sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    })
    @{
        formatVersion = 1
        product = 'Most Wanted Mod Manager'
        version = $Version
        releaseReady = [bool]$PublicBeta
        userProvidedComponents = @('Binary 2.8.3', 'NFS-VltEd 4.6')
        files = $files
    } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $data 'package-manifest.json') -Encoding utf8

    New-Item -ItemType Directory -Path (Split-Path -Parent $OutputArchive) -Force | Out-Null
    [IO.Compression.ZipFile]::CreateFromDirectory($staging, $partialArchive)
    Move-Item -LiteralPath $partialArchive -Destination $OutputArchive
    Write-Output $OutputArchive
}
finally {
    if (Test-Path -LiteralPath $partialArchive) { Remove-Item -LiteralPath $partialArchive }
    if ((Resolve-Path -LiteralPath $staging).ProviderPath -eq $staging) {
        Remove-Item -LiteralPath $staging -Recurse
    }
}
