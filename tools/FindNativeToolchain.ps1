param(
    [string[]]$CheckArchitecture
)

function Find-NativeToolchain {
    param(
        [ValidateSet('x64', 'arm64')][string]$Architecture = 'x64',
        [switch]$RequireRc,
        [string]$RequiredUmLib = 'ole32.lib'
    )

    $targetArch = $Architecture.ToLowerInvariant()
    $hostArch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
    if ($hostArch -notin @('x64', 'arm64')) { throw 'Native builds require an x64 or ARM64 host.' }
    $hostTools = if ($hostArch -eq 'arm64') { 'Hostarm64' } else { 'Hostx64' }
    $component = if ($targetArch -eq 'arm64') {
        'Microsoft.VisualStudio.Component.VC.Tools.ARM64'
    } else {
        'Microsoft.VisualStudio.Component.VC.Tools.x86.x64'
    }

    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
    if (-not (Test-Path -LiteralPath $vswhere -PathType Leaf)) {
        throw "Visual Studio C++ $targetArch build tools are required (vswhere.exe not found)."
    }
    $installations = @(& $vswhere -latest -products '*' -requires $component -property installationPath)
    if ($LASTEXITCODE -ne 0 -or $installations.Count -ne 1) {
        throw "Visual Studio C++ $targetArch build tools are required."
    }

    $vc = Get-ChildItem -LiteralPath (Join-Path $installations[0] 'VC/Tools/MSVC') -Directory |
        Where-Object {
            $_.Name -match '^\d+\.\d+\.\d+$' -and
            (Test-Path -LiteralPath (Join-Path $_.FullName "bin/$hostTools/$targetArch/cl.exe") -PathType Leaf) -and
            (Test-Path -LiteralPath (Join-Path $_.FullName "bin/$hostTools/$targetArch/link.exe") -PathType Leaf) -and
            (Test-Path -LiteralPath (Join-Path $_.FullName "lib/$targetArch/libcmt.lib") -PathType Leaf)
        } |
        Sort-Object { [version]$_.Name } -Descending |
        Select-Object -First 1
    if (-not $vc) {
        throw "No installed MSVC toolset has $hostArch host tools and $targetArch target libraries."
    }

    $kits = Get-ItemPropertyValue -LiteralPath 'HKLM:/SOFTWARE/Microsoft/Windows Kits/Installed Roots' -Name KitsRoot10
    $sdk = Get-ChildItem -LiteralPath (Join-Path $kits 'Include') -Directory |
        Where-Object {
            $_.Name -match '^10\.0\.\d+\.0$' -and
            (-not $RequireRc -or (Test-Path -LiteralPath (Join-Path $kits "bin/$($_.Name)/$hostArch/rc.exe") -PathType Leaf)) -and
            (Test-Path -LiteralPath (Join-Path $kits "Lib/$($_.Name)/um/$targetArch/$RequiredUmLib") -PathType Leaf) -and
            (Test-Path -LiteralPath (Join-Path $kits "Lib/$($_.Name)/ucrt/$targetArch/libucrt.lib") -PathType Leaf)
        } |
        Sort-Object { [version]$_.Name } -Descending |
        Select-Object -First 1
    if (-not $sdk) {
        throw "Windows 10 SDK with $hostArch host tools and $targetArch target libraries is required."
    }

    $rc = Join-Path $kits "bin/$($sdk.Name)/$hostArch/rc.exe"
    return [pscustomobject]@{
        Cl = Join-Path $vc.FullName "bin/$hostTools/$targetArch/cl.exe"
        Link = Join-Path $vc.FullName "bin/$hostTools/$targetArch/link.exe"
        Rc = $rc
        SdkBinDir = Split-Path -Parent $rc
        Include = (@((Join-Path $vc.FullName 'include')) + @('ucrt', 'shared', 'um', 'winrt' | ForEach-Object { Join-Path $sdk.FullName $_ })) -join ';'
        Lib = (@((Join-Path $vc.FullName "lib/$targetArch")) + @('um', 'ucrt' | ForEach-Object { Join-Path $kits "Lib/$($sdk.Name)/$_/$targetArch" })) -join ';'
        MsvcVersion = $vc.Name
        SdkVersion = $sdk.Name
    }
}

if ($CheckArchitecture) {
    $ErrorActionPreference = 'Stop'
    $architectures = @($CheckArchitecture | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    if ($architectures.Count -eq 0) {
        throw 'CheckArchitecture must specify at least one architecture (x64 or arm64).'
    }
    foreach ($arch in $architectures) {
        $tc = Find-NativeToolchain -Architecture $arch -RequireRc
        Write-Output "Native toolchain ($arch): MSVC $($tc.MsvcVersion), Windows SDK $($tc.SdkVersion)"
    }
}
