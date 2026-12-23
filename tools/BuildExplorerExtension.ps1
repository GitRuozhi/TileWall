param([Parameter(Mandatory)][string]$OutputDirectory, [ValidateSet('x64', 'arm64')][string]$Architecture = 'x64')

$ErrorActionPreference = 'Stop'
$Architecture = $Architecture.ToLowerInvariant()
. (Join-Path $PSScriptRoot 'SafeGeneratedPaths.ps1')
. (Join-Path $PSScriptRoot 'FindNativeToolchain.ps1')

$repository = Split-Path $PSScriptRoot -Parent
$output = Assert-ContainedPath $OutputDirectory (Join-Path $repository 'artifacts')
$source = Join-Path $repository 'src/TileWall.ExplorerExtension'
$tc = Find-NativeToolchain -Architecture $Architecture -RequireRc

$savedInclude = $env:INCLUDE
$savedLib = $env:LIB
try {
    $env:INCLUDE = $tc.Include
    $env:LIB = $tc.Lib
    New-Item -ItemType Directory -Path $output -Force | Out-Null
    Push-Location -LiteralPath $source
    try {
        [string[]]$extraClFlags = @(if ($Architecture -eq 'x64') { '/guard:ehcont' })
        [string[]]$extraLinkFlags = @('/DEPENDENTLOADFLAG:0x800') + @(if ($Architecture -eq 'x64') { '/CETCOMPAT', '/guard:ehcont' })
        & $tc.Cl /nologo /TC /std:c11 /W4 /WX /O1 /GS /guard:cf @extraClFlags /MT /DUNICODE /D_UNICODE /D_WIN32_WINNT=0x0A00 /c ExplorerCommand.c "/Fo:$output/ExplorerCommand.obj"
        if ($LASTEXITCODE -ne 0) { throw "Explorer extension compilation failed: $LASTEXITCODE" }
        & $tc.Rc /nologo /c65001 "/fo$output/ExplorerCommand.res" ExplorerCommand.rc
        if ($LASTEXITCODE -ne 0) { throw "Explorer extension resource compilation failed: $LASTEXITCODE" }
        & $tc.Link /DLL /NOLOGO /WX "/MACHINE:$Architecture" /guard:cf /DYNAMICBASE /NXCOMPAT /HIGHENTROPYVA @extraLinkFlags /DEF:ExplorerCommand.def "/OUT:$output/TileWall.ExplorerExtension.dll" "$output/ExplorerCommand.obj" "$output/ExplorerCommand.res" kernel32.lib user32.lib shell32.lib ole32.lib uuid.lib
        if ($LASTEXITCODE -ne 0) { throw "Explorer extension linking failed: $LASTEXITCODE" }
    }
    finally { Pop-Location }
}
finally { $env:INCLUDE = $savedInclude; $env:LIB = $savedLib }
