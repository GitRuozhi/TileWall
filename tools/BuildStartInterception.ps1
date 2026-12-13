param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateSet('x64', 'arm64')][string]$Architecture = 'x64'
)

$ErrorActionPreference = 'Stop'
$hostArchitecture = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
if ($hostArchitecture -notin @('x64', 'arm64')) { throw 'Native builds require an x64 or ARM64 host.' }
$hostTools = if ($hostArchitecture -eq 'arm64') { 'Hostarm64' } else { 'Hostx64' }
$targetArchitecture = $Architecture.ToLowerInvariant()
$requiredComponent = if ($targetArchitecture -eq 'arm64') { 'Microsoft.VisualStudio.Component.VC.Tools.ARM64' } else { 'Microsoft.VisualStudio.Component.VC.Tools.x86.x64' }

. (Join-Path $PSScriptRoot 'SafeGeneratedPaths.ps1')
$repository = Split-Path $PSScriptRoot -Parent
$artifactsRoot = Join-Path $repository 'artifacts'
$output = Assert-ContainedPath $OutputDirectory $artifactsRoot
$sourceRoot = Join-Path $repository 'src/TileWall.StartInterception'
$detours = Join-Path $sourceRoot 'Detours'
# Microsoft Detours 4.0.1. Only the in-process transaction dependency is linked.
$sources = @((Join-Path $sourceRoot 'StartInterception.cpp')) + @(
    'detours.cpp', 'disasm.cpp', 'modules.cpp' | ForEach-Object { Join-Path $detours $_ }
)

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
if (-not (Test-Path -LiteralPath $vswhere -PathType Leaf)) { throw "Start interception requires the Visual Studio C++ $targetArchitecture build tools." }
$installations = @(& $vswhere -latest -products '*' -requires $requiredComponent -property installationPath)
if ($LASTEXITCODE -ne 0 -or $installations.Count -ne 1) { throw "Start interception requires the Visual Studio C++ $targetArchitecture build tools." }
$vcRoot = Join-Path $installations[0] 'VC/Tools/MSVC'
$vc = Get-ChildItem -LiteralPath $vcRoot -Directory | Where-Object { $_.Name -match '^\d+\.\d+\.\d+$' -and
        (Test-Path -LiteralPath (Join-Path $_.FullName "bin/$hostTools/$targetArchitecture/cl.exe") -PathType Leaf) -and
        (Test-Path -LiteralPath (Join-Path $_.FullName "bin/$hostTools/$targetArchitecture/link.exe") -PathType Leaf) -and
        (Test-Path -LiteralPath (Join-Path $_.FullName "lib/$targetArchitecture/libcmt.lib") -PathType Leaf) } |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
if (-not $vc) { throw "No installed MSVC toolset has the $hostArchitecture host tools and $targetArchitecture target libraries." }

$kits = Get-ItemPropertyValue -LiteralPath 'HKLM:/SOFTWARE/Microsoft/Windows Kits/Installed Roots' -Name KitsRoot10
$sdk = Get-ChildItem -LiteralPath (Join-Path $kits 'Include') -Directory |
    Where-Object { $_.Name -match '^10\.0\.\d+\.0$' -and
        (Test-Path -LiteralPath (Join-Path $kits "Lib/$($_.Name)/um/$targetArchitecture/advapi32.lib") -PathType Leaf) -and
        (Test-Path -LiteralPath (Join-Path $kits "Lib/$($_.Name)/ucrt/$targetArchitecture/libucrt.lib") -PathType Leaf) } |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
if (-not $sdk) { throw "Start interception requires an installed Windows SDK with $targetArchitecture target libraries." }

$cl = Join-Path $vc.FullName "bin/$hostTools/$targetArchitecture/cl.exe"
$link = Join-Path $vc.FullName "bin/$hostTools/$targetArchitecture/link.exe"
$machine = if ($targetArchitecture -eq 'arm64') { 'ARM64' } else { 'X64' }
$image = Join-Path $output 'TileWall.StartInterception.dll'
$importLibrary = Join-Path $output 'TileWall.StartInterception.lib'
foreach ($file in @($image, $importLibrary, (Join-Path $output 'TileWall.StartInterception.exp'))) {
    $null = Assert-ContainedPath $file $artifactsRoot
}
$savedInclude = $env:INCLUDE
$savedLib = $env:LIB
try {
    $env:INCLUDE = (@((Join-Path $vc.FullName 'include')) + @('ucrt', 'shared', 'um', 'winrt' | ForEach-Object { Join-Path $sdk.FullName $_ })) -join ';'
    $env:LIB = (@((Join-Path $vc.FullName "lib/$targetArchitecture")) + @('um', 'ucrt' | ForEach-Object { Join-Path $kits "Lib/$($sdk.Name)/$_/$targetArchitecture" })) -join ';'
    New-Item -ItemType Directory -Path $output -Force | Out-Null
    $objects = @()
    foreach ($source in $sources) {
        $name = [IO.Path]::GetFileNameWithoutExtension($source)
        $object = Assert-ContainedPath (Join-Path $output "$name.obj") $artifactsRoot
        & $cl /nologo /std:c++17 /EHsc /W4 /WX /O1 /GS /guard:cf /MT /utf-8 /Gy "/I$detours" /c $source "/Fo:$object"
        if ($LASTEXITCODE -ne 0) { throw "Start interception compilation failed for ${name}: $LASTEXITCODE" }
        $objects += $object
    }
    & $link /DLL /NOLOGO /WX "/MACHINE:$machine" /INCREMENTAL:NO /OPT:REF /guard:cf /DYNAMICBASE /NXCOMPAT /HIGHENTROPYVA "/OUT:$image" "/IMPLIB:$importLibrary" @objects kernel32.lib user32.lib advapi32.lib comctl32.lib
    if ($LASTEXITCODE -ne 0) { throw "Start interception linking failed: $LASTEXITCODE" }
}
finally { $env:INCLUDE = $savedInclude; $env:LIB = $savedLib }
