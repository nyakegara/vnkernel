$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$artifacts = Join-Path $root 'artifacts'
$stage = Join-Path $artifacts ('test-bundle-' + [Guid]::NewGuid().ToString('N'))
$archive = Join-Path $artifacts 'NovelEngine-Windows-x64.zip'
$draft = Join-Path $stage 'NovelEngine-Windows-x64.zip'
$app = Join-Path $stage 'Editor'
New-Item -ItemType Directory -Force -Path $stage | Out-Null
Push-Location -LiteralPath $root
try {
    dotnet publish src/NovelEngine.Editor -c Release -r win-x64 --self-contained true -o $app -m:1 -nodeReuse:false '-p:NuGetLockFilePath=obj/test-bundle.packages.lock.json'
    if ($LASTEXITCODE -ne 0) { throw "Editor publish failed ($LASTEXITCODE)." }
    foreach ($file in @('NovelEngine.Editor.exe', 'coreclr.dll', 'PlayerTemplate/NovelEngine.Player.exe', 'PlayerTemplate/coreclr.dll')) {
        if (!(Test-Path -LiteralPath (Join-Path $app $file) -PathType Leaf)) { throw "Missing $file." }
    }
    Copy-Item -LiteralPath 'tests/Fixtures/BranchingNovel/v1' -Destination (Join-Path $app 'Учебная новелла') -Recurse
    Copy-Item -LiteralPath 'README.md' -Destination (Join-Path $app 'ПЕРВЫЕ-ШАГИ.md')
    Compress-Archive -Path (Join-Path $app '*') -DestinationPath $draft -CompressionLevel Fastest
    [IO.File]::Move($draft, $archive, $true)
    Write-Output $archive
}
finally {
    Pop-Location
    if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($stage)) -eq [IO.Path]::GetFullPath($artifacts)) {
        Remove-Item -LiteralPath $stage -Recurse -Force
    }
}
