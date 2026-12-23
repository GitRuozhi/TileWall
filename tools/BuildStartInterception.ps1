param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateSet('x64', 'arm64')][string]$Architecture = 'x64'
)

$ErrorActionPreference = 'Stop'
$targetArchitecture = $Architecture.ToLowerInvariant()
. (Join-Path $PSScriptRoot 'SafeGeneratedPaths.ps1')
. (Join-Path $PSScriptRoot 'FindNativeToolchain.ps1')

$repository = Split-Path $PSScriptRoot -Parent
$artifactsRoot = Join-Path $repository 'artifacts'
$output = Assert-ContainedPath $OutputDirectory $artifactsRoot
$sourceRoot = Join-Path $repository 'src/TileWall.StartInterception'
$detours = Join-Path $sourceRoot 'Detours'
# Microsoft Detours 4.0.1. Only the in-process transaction dependency is linked.
$sources = @((Join-Path $sourceRoot 'StartInterception.cpp')) + @(
    'detours.cpp', 'disasm.cpp', 'modules.cpp' | ForEach-Object { Join-Path $detours $_ }
)

$tc = Find-NativeToolchain -Architecture $targetArchitecture -RequiredUmLib 'advapi32.lib'
$machine = if ($targetArchitecture -eq 'arm64') { 'ARM64' } else { 'X64' }
$image = Join-Path $output 'TileWall.StartInterception.dll'
$importLibrary = Join-Path $output 'TileWall.StartInterception.lib'

$savedInclude = $env:INCLUDE
$savedLib = $env:LIB
try {
    $env:INCLUDE = $tc.Include
    $env:LIB = $tc.Lib
    New-Item -ItemType Directory -Path $output -Force | Out-Null
    [string[]]$extraClFlags = @(if ($targetArchitecture -eq 'x64') { '/guard:ehcont' })
    [string[]]$extraLinkFlags = @('/DEPENDENTLOADFLAG:0x800') + @(if ($targetArchitecture -eq 'x64') { '/CETCOMPAT', '/guard:ehcont' })
    $objects = @()
    foreach ($source in $sources) {
        $name = [IO.Path]::GetFileNameWithoutExtension($source)
        $object = Join-Path $output "$name.obj"
        & $tc.Cl /nologo /std:c++17 /EHsc /W4 /WX /O1 /GS /guard:cf @extraClFlags /MT /utf-8 /Gy "/I$detours" /c $source "/Fo:$object"
        if ($LASTEXITCODE -ne 0) { throw "Start interception compilation failed for ${name}: $LASTEXITCODE" }
        $objects += $object
    }
    & $tc.Link /DLL /NOLOGO /WX "/MACHINE:$machine" /INCREMENTAL:NO /OPT:REF /guard:cf /DYNAMICBASE /NXCOMPAT /HIGHENTROPYVA @extraLinkFlags "/OUT:$image" "/IMPLIB:$importLibrary" @objects kernel32.lib user32.lib advapi32.lib comctl32.lib
    if ($LASTEXITCODE -ne 0) { throw "Start interception linking failed: $LASTEXITCODE" }
}
finally { $env:INCLUDE = $savedInclude; $env:LIB = $savedLib }
