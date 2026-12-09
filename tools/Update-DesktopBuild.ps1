[CmdletBinding()]
param([string]$Destination = (Join-Path ([Environment]::GetFolderPath('Desktop')) 'vn'))
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$target = [IO.Path]::GetFullPath($Destination)
if (!(Test-Path -LiteralPath (Join-Path $target 'NovelEngine.Editor.exe'))) {
    throw 'Destination must be an existing NovelEngine build folder.'
}
$running = Get-Process -Name NovelEngine.Editor,NovelEngine.Player -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and ([IO.Path]::GetDirectoryName($_.Path).StartsWith($target + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or [IO.Path]::GetDirectoryName($_.Path) -eq $target) }
if ($running) { throw 'Close NovelEngine windows in the destination folder before updating.' }
& (Join-Path $PSScriptRoot 'Build-TestBundle.ps1')
if ($LASTEXITCODE) { throw 'Build failed.' }
$stage = Join-Path $root ('artifacts/desktop-update-' + [Guid]::NewGuid().ToString('N'))
try {
    Expand-Archive -LiteralPath (Join-Path $root 'artifacts/NovelEngine-Windows-x64.zip') -DestinationPath $stage
    foreach ($item in Get-ChildItem -LiteralPath $stage -File) {
        Copy-Item -LiteralPath $item.FullName -Destination (Join-Path $target $item.Name) -Force
    }
    Copy-Item -LiteralPath (Join-Path $stage 'PlayerTemplate') -Destination $target -Recurse -Force
    $tutorial = Join-Path $target 'Учебная новелла'
    if (!(Test-Path -LiteralPath $tutorial)) {
        Copy-Item -LiteralPath (Join-Path $stage 'Учебная новелла') -Destination $target -Recurse
    }
    Write-Output "Updated $target"
}
finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}
