param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [switch]$Tests,
    [ValidateSet('x64', 'arm64')][string]$Architecture = 'x64',
    [string]$PortableManifest,
    [switch]$RuntimeCheck,
    [string]$DotNetHostDirectory,
    [string]$WindowsAppRuntimeIncludeDirectory
)

$ErrorActionPreference = 'Stop'
$Architecture = $Architecture.ToLowerInvariant()
. (Join-Path $PSScriptRoot 'SafeGeneratedPaths.ps1')
. (Join-Path $PSScriptRoot 'FindNativeToolchain.ps1')

$repository = Split-Path $PSScriptRoot -Parent
$artifactsRoot = Join-Path $repository 'artifacts'
$output = Assert-ContainedPath $OutputDirectory $artifactsRoot
$source = Join-Path $repository 'src/TileWall.UninstallBroker'
if ($Tests -and $PortableManifest) { throw 'PortableManifest is only used for a distributable portable uninstaller.' }
if ($RuntimeCheck) {
    if ($Tests -or $PortableManifest) { throw 'RuntimeCheck requires its own build invocation.' }
    if (-not $DotNetHostDirectory -or -not $WindowsAppRuntimeIncludeDirectory) {
        throw 'RuntimeCheck requires the resolved .NET apphost and Windows App Runtime include directories.'
    }
    foreach ($file in @(
        (Join-Path $DotNetHostDirectory 'nethost.h'),
        (Join-Path $DotNetHostDirectory 'hostfxr.h'),
        (Join-Path $DotNetHostDirectory 'libnethost.lib'),
        (Join-Path $WindowsAppRuntimeIncludeDirectory 'WindowsAppSDK-VersionInfo.h')
    )) {
        if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing runtime probe build input: $file" }
    }
}

$tc = Find-NativeToolchain -Architecture $Architecture -RequireRc
$savedInclude = $env:INCLUDE
$savedLib = $env:LIB
$savedNativePath = $env:PATH
try {
    $env:INCLUDE = $tc.Include
    $env:LIB = $tc.Lib
    # link /MANIFEST:EMBED invokes the matching SDK resource compiler itself.
    $env:PATH = $tc.SdkBinDir + ';' + $savedNativePath
    New-Item -ItemType Directory -Path $output -Force | Out-Null
    [string[]]$extraClFlags = @(if ($Architecture -eq 'x64') { '/guard:ehcont' })
    [string[]]$extraLinkFlags = @('/DEPENDENTLOADFLAG:0x800') + @(if ($Architecture -eq 'x64') { '/CETCOMPAT', '/guard:ehcont' })
    if ($RuntimeCheck) {
        $inputSource = Join-Path $PSScriptRoot 'package/installer/RuntimeCheck.cpp'
        $manifestFile = Join-Path $PSScriptRoot 'package/installer/RuntimeCheck.manifest'
        $objectFile = Join-Path $output 'RuntimeCheck.obj'
        $imagePath = Join-Path $output 'TileWall.RuntimeCheck.exe'
        & $tc.Cl /nologo /TP /std:c++20 /utf-8 /EHsc /W4 /WX /O1 /GS /guard:cf @extraClFlags /MT /DUNICODE /D_UNICODE /D_WIN32_WINNT=0x0A00 /DNETHOST_USE_AS_STATIC "/I$DotNetHostDirectory" "/I$WindowsAppRuntimeIncludeDirectory" /c $inputSource "/Fo:$objectFile"
        if ($LASTEXITCODE -ne 0) { throw "Installer runtime probe compilation failed: $LASTEXITCODE" }
        & $tc.Link /SUBSYSTEM:WINDOWS /NOLOGO /WX "/MACHINE:$Architecture" /guard:cf /DYNAMICBASE /NXCOMPAT /HIGHENTROPYVA @extraLinkFlags /MANIFEST:EMBED "/MANIFESTINPUT:$manifestFile" "/MANIFESTUAC:level='asInvoker' uiAccess='false'" "/OUT:$imagePath" $objectFile (Join-Path $DotNetHostDirectory 'libnethost.lib') kernel32.lib user32.lib shell32.lib ole32.lib advapi32.lib wintrust.lib crypt32.lib
        if ($LASTEXITCODE -ne 0) { throw "Installer runtime probe linking failed: $LASTEXITCODE" }
        return
    }
    $portableFlags = @()
    if ($PortableManifest) {
        $manifest = Assert-ContainedPath $PortableManifest $artifactsRoot
        $digest = (Get-FileHash -LiteralPath $manifest -Algorithm SHA256).Hash
        $languages = [ordered]@{
            English = @{ Id = 'LANG_ENGLISH'; Cancel = 'Cancel' }
            ChineseSimplified = @{ Id = 'MAKELANGID(LANG_CHINESE, SUBLANG_CHINESE_SIMPLIFIED)'; Cancel = '取消' }
            ChineseTraditional = @{ Id = 'MAKELANGID(LANG_CHINESE, SUBLANG_CHINESE_TRADITIONAL)'; Cancel = '取消' }
            Japanese = @{ Id = 'LANG_JAPANESE'; Cancel = 'キャンセル' }
            Korean = @{ Id = 'LANG_KOREAN'; Cancel = '취소' }
            German = @{ Id = 'LANG_GERMAN'; Cancel = 'Abbrechen' }
            French = @{ Id = 'LANG_FRENCH'; Cancel = 'Annuler' }
            Spanish = @{ Id = 'LANG_SPANISH'; Cancel = 'Cancelar' }
            BrazilianPortuguese = @{ Id = 'LANG_PORTUGUESE'; Cancel = 'Cancelar' }
            Russian = @{ Id = 'LANG_RUSSIAN'; Cancel = 'Отмена' }
            Polish = @{ Id = 'LANG_POLISH'; Cancel = 'Anuluj' }
            Italian = @{ Id = 'LANG_ITALIAN'; Cancel = 'Annulla' }
            Turkish = @{ Id = 'LANG_TURKISH'; Cancel = 'İptal' }
            Vietnamese = @{ Id = 'LANG_VIETNAMESE'; Cancel = 'Hủy' }
            Indonesian = @{ Id = 'LANG_INDONESIAN'; Cancel = 'Batal' }
            Thai = @{ Id = 'LANG_THAI'; Cancel = 'ยกเลิก' }
            Malay = @{ Id = 'LANG_MALAY'; Cancel = 'Batal' }
            Filipino = @{ Id = 'LANG_FILIPINO'; Cancel = 'Kanselahin' }
        }
        $keys = @('UninstallOptionsTitle', 'UninstallDataOption', 'UninstallRegistryOption', 'UninstallDataWarning',
            'UninstallRegistryExplanation', 'UninstallContinue', 'UninstallApplicationStillRunning',
            'CurrentUserUninstallCleanupFailed', 'UninstallDataRemoved', 'UninstallDataAbsent', 'UninstallDataBlocked',
            'UninstallDataIncomplete', 'UninstallRegistryRollbackIncomplete', 'PortablePayloadUnsafe',
            'PortablePayloadIncomplete', 'PortablePayloadRemoved')
        $rows = foreach ($language in $languages.Keys) {
            $localePath = Join-Path $PSScriptRoot "package/installer/Languages/$language.isl"
            $locale = [IO.File]::ReadAllText($localePath)
            $values = foreach ($key in $keys) {
                $matchesByKey = [regex]::Matches($locale, "(?m)^$key=([^\r\n]*)")
                if ($matchesByKey.Count -ne 1) { throw "Missing or duplicated $key in $localePath." }
                'L"' + $matchesByKey[0].Groups[1].Value.Replace('\', '\\').Replace('"', '\"') + '"'
            }
            '    { ' + $languages[$language].Id + ', { ' + ($values -join ', ') + ', L"' + $languages[$language].Cancel + '" } },'
        }
        $header = @(('static constexpr wchar_t PortableManifestDigest[] = L"' + $digest + '";'),
            'static constexpr PortableLocale PortableMessages[] = {') + @($rows) + '};'
        [IO.File]::WriteAllLines((Join-Path $output 'PortableUninstallBuild.h'), $header, [Text.UTF8Encoding]::new($false))
        $portableFlags = @('/DTILEWALL_PORTABLE_UNINSTALL', "/I$output")
    }
    Push-Location -LiteralPath $source
    try {
        $inputSource = if ($Tests) { Join-Path $repository 'tests/packaging/UninstallBroker.Tests.cpp' } else { 'UninstallBroker.cpp' }
        $imageName = if ($Tests) { 'TileWall.UninstallBroker.Tests.exe' }
            elseif ($PortableManifest) { 'TileWall.PortableUninstall.exe' }
            else { 'TileWall.UninstallBroker.exe' }
        $subsystem = if ($Tests) { '/SUBSYSTEM:CONSOLE' } else { '/SUBSYSTEM:WINDOWS' }
        & $tc.Cl /nologo /TP /std:c++20 /utf-8 /EHsc /W4 /WX /O1 /GS /guard:cf @extraClFlags /MT /DUNICODE /D_UNICODE /D_WIN32_WINNT=0x0A00 @portableFlags /c $inputSource "/Fo:$output/UninstallBroker.obj"
        if ($LASTEXITCODE -ne 0) { throw "Uninstall broker compilation failed: $LASTEXITCODE" }
        & $tc.Link $subsystem /NOLOGO /WX "/MACHINE:$Architecture" /guard:cf /DYNAMICBASE /NXCOMPAT /HIGHENTROPYVA @extraLinkFlags /MANIFEST:EMBED "/MANIFESTUAC:level='asInvoker' uiAccess='false'" "/OUT:$output/$imageName" "$output/UninstallBroker.obj" kernel32.lib user32.lib shell32.lib ole32.lib oleaut32.lib advapi32.lib bcrypt.lib secur32.lib wtsapi32.lib uuid.lib
        if ($LASTEXITCODE -ne 0) { throw "Uninstall broker linking failed: $LASTEXITCODE" }
    }
    finally { Pop-Location }
}
finally {
    $env:INCLUDE = $savedInclude
    $env:LIB = $savedLib
    $env:PATH = $savedNativePath
}
