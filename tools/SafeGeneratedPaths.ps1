function Get-PathItemOrNull([string]$Path) {
    try { return Get-Item -LiteralPath $Path -Force -ErrorAction Stop }
    catch [System.Management.Automation.ItemNotFoundException] { return $null }
}

function Assert-ContainedPath([string]$Path, [string]$Base, [bool]$AllowBase = $false) {
    $full = [System.IO.Path]::TrimEndingDirectorySeparator([System.IO.Path]::GetFullPath($Path))
    $baseFull = [System.IO.Path]::TrimEndingDirectorySeparator([System.IO.Path]::GetFullPath($Base))
    $separator = [string][System.IO.Path]::DirectorySeparatorChar
    $basePrefix = if ($baseFull.EndsWith($separator)) { $baseFull } else { $baseFull + $separator }
    $comparison = [System.StringComparison]::OrdinalIgnoreCase
    $isBase = $full.Equals($baseFull, $comparison)
    if (($isBase -and -not $AllowBase) -or
        (-not $isBase -and -not $full.StartsWith($basePrefix, $comparison))) {
        throw "Path is outside the intended directory: $full"
    }

    $current = [System.IO.Path]::GetPathRoot($full)
    $parts = $full.Substring($current.Length).Split([char[]]@('\', '/'), [System.StringSplitOptions]::RemoveEmptyEntries)
    foreach ($part in $parts) {
        $current = [System.IO.Path]::Combine($current, $part)
        try { $attributes = [System.IO.File]::GetAttributes($current) }
        catch [System.IO.FileNotFoundException], [System.IO.DirectoryNotFoundException] { continue }
        if ($attributes -band [System.IO.FileAttributes]::ReparsePoint) {
            throw "Reparse point in generated path: $current"
        }
    }
    return $full
}

function Assert-NoReparseInTree([string]$Path, [string]$Base) {
    $full = Assert-ContainedPath $Path $Base
    $rootItem = Get-PathItemOrNull $full
    if (-not $rootItem -or -not $rootItem.PSIsContainer) { return $full }
    $pending = [System.Collections.Generic.Stack[string]]::new()
    $pending.Push($full)
    while ($pending.Count -gt 0) {
        $directory = $pending.Pop()
        foreach ($child in [System.IO.Directory]::EnumerateFileSystemEntries($directory)) {
            $item = Get-Item -LiteralPath $child -Force
            if ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) {
                throw "Reparse point inside generated tree: $child"
            }
            if ($item.PSIsContainer) { $pending.Push($child) }
        }
    }
    return $full
}

function Remove-GeneratedTree([string]$Path, [string]$Base) {
    $full = Assert-NoReparseInTree $Path $Base
    if (Get-PathItemOrNull $full) {
        Remove-Item -LiteralPath $full -Recurse -Force
    }
}

function Move-GeneratedTree([string]$Path, [string]$Destination, [string]$Base) {
    $sourceFull = Assert-NoReparseInTree $Path $Base
    $destinationFull = Assert-ContainedPath $Destination $Base
    if (Get-PathItemOrNull $destinationFull) { throw "Move destination already exists: $destinationFull" }
    Move-Item -LiteralPath $sourceFull -Destination $destinationFull
}

function Get-SafeCleanupEntries([string]$Path, [string]$Base) {
    $entries = [System.Collections.Generic.List[string]]::new()
    $pending = [System.Collections.Generic.Stack[string]]::new()
    $pending.Push($Path)
    while ($pending.Count -gt 0) {
        $full = [System.IO.Path]::GetFullPath($pending.Pop())
        $null = Assert-ContainedPath ([System.IO.Path]::GetDirectoryName($full)) $Base $true
        $item = Get-PathItemOrNull $full
        if (-not $item) { continue }
        if (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -and
            $item.LinkType -notin @('SymbolicLink', 'Junction')) {
            throw "Unsupported reparse point in cleanup: $full"
        }
        $entries.Add($item.FullName)
        # Links are leaves: never enumerate or traverse their targets.
        if ($item.PSIsContainer -and -not ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint)) {
            foreach ($child in [System.IO.Directory]::EnumerateFileSystemEntries($item.FullName)) { $pending.Push($child) }
        }
    }
    return ,$entries
}

function Remove-SafeCleanupTree([string]$Path, [string]$Base) {
    $entries = Get-SafeCleanupEntries $Path $Base
    for ($index = $entries.Count - 1; $index -ge 0; $index--) {
        $item = Get-PathItemOrNull $entries[$index]
        if (-not $item) { continue }
        if ($item.PSIsContainer -and -not ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint)) {
            [System.IO.Directory]::Delete($item.FullName, $false)
        } else {
            Remove-Item -LiteralPath $item.FullName -Force
        }
    }
}
