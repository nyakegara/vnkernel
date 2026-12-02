[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$player = Join-Path $repository 'src/NovelEngine.Player/NovelEngine.Player.csproj'
$artifacts = [IO.Path]::GetFullPath((Join-Path $repository 'artifacts'))
$destination = Join-Path $artifacts 'PlayerTemplate'
$work = Join-Path $artifacts ('.player-template-' + [Guid]::NewGuid().ToString('N'))
$draft = Join-Path $work 'publish'
$backup = Join-Path $work 'previous'
$lockPath = Join-Path $artifacts '.player-template.lock'

if (!(Test-Path -LiteralPath $artifacts)) {
    New-Item -ItemType Directory -Path $artifacts | Out-Null
}
foreach ($directory in @($repository, $artifacts, $destination, $lockPath)) {
    if ((Test-Path -LiteralPath $directory) -and
        ((Get-Item -LiteralPath $directory -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "The Player template location must not contain links: $directory"
    }
}
if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($work)) -ne $artifacts) {
    throw 'The Player template staging directory must be under artifacts.'
}
$buildLock = [IO.File]::Open($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::Write, [IO.FileShare]::None)
$keepBackup = $false

try {
    New-Item -ItemType Directory -Path $work | Out-Null
    Push-Location -LiteralPath $repository
    try {
        & dotnet publish $player -m:1 -nr:false --configuration Release --runtime win-x64 --self-contained true `
            --output $draft '-p:PublishTrimmed=false' '-p:PublishSingleFile=false' `
            '-p:NuGetLockFilePath=obj/player-template.packages.lock.json'
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet publish failed with exit code $LASTEXITCODE."
        }
    }
    finally {
        Pop-Location
    }
    foreach ($file in @('NovelEngine.Player.exe', 'hostfxr.dll', 'coreclr.dll')) {
        if (!(Test-Path -LiteralPath (Join-Path $draft $file) -PathType Leaf)) {
            throw "The published Player template is missing $file."
        }
    }

    if (Test-Path -LiteralPath $destination) {
        [IO.Directory]::Move($destination, $backup)
        $keepBackup = $true
    }
    try {
        [IO.Directory]::Move($draft, $destination)
        $keepBackup = $false
    }
    catch {
        if ($keepBackup -and !(Test-Path -LiteralPath $destination)) {
            [IO.Directory]::Move($backup, $destination)
            $keepBackup = $false
        }
        throw
    }
    Write-Output $destination
}
finally {
    try {
        if (!$keepBackup -and (Test-Path -LiteralPath $work)) {
            Remove-Item -LiteralPath $work -Recurse -Force
        }
    }
    finally {
        $buildLock.Dispose()
    }
}
