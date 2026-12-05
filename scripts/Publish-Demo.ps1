[CmdletBinding()]
param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '../artifacts/presentation'),
    [string]$Dotnet = 'dotnet'
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).ProviderPath
$output = [IO.Path]::GetFullPath($OutputDirectory)
New-Item -Path $output -ItemType Directory -Force | Out-Null
$archive = Join-Path $output 'SubTerra-Windows-x64.zip'
$checksum = "$archive.sha256"
if ((Test-Path -LiteralPath $archive) -or (Test-Path -LiteralPath $checksum)) {
    throw "The release output already exists: $archive"
}

$stagingParent = Join-Path $repo 'artifacts'
New-Item -Path $stagingParent -ItemType Directory -Force | Out-Null
$stagingParent = (Resolve-Path -LiteralPath $stagingParent).ProviderPath
$staging = Join-Path $stagingParent ("demo-package-" + [Guid]::NewGuid().ToString('N'))
New-Item -Path $staging -ItemType Directory | Out-Null
try {
    $app = Join-Path $staging 'SubTerra'
    $publishLock = Join-Path $staging 'packages.win-x64.lock.json'
    Push-Location $repo
    try {
        & $Dotnet restore ./SubTerra/SubTerra.csproj -r win-x64 --configfile ./NuGet.Config `
            -p:SelfContained=true -p:TargetPlatformDisplayName=Windows "-p:NuGetLockFilePath=$publishLock"
        if ($LASTEXITCODE -ne 0) { throw "Runtime restore failed (exit $LASTEXITCODE)." }
        & $Dotnet publish ./SubTerra/SubTerra.csproj -c Release -r win-x64 --self-contained true --no-restore --nologo -o $app `
            -p:TargetPlatformDisplayName=Windows "-p:NuGetLockFilePath=$publishLock"
        if ($LASTEXITCODE -ne 0) { throw "Publish failed (exit $LASTEXITCODE)." }
    }
    finally { Pop-Location }

    foreach ($asset in @('SubTerra.exe', 'coreclr.dll', 'PresentationFramework.dll',
                        'PdfSharp-wpf.dll', 'MigraDoc.Rendering-wpf.dll', 'Assets/ThirdParty/PDFsharp-MigraDoc-LICENSE.txt',
                        'Assets/Models/yolox_nano.onnx', 'Assets/Models/person-models.shared.json')) {
        if (-not (Test-Path -LiteralPath (Join-Path $app $asset) -PathType Leaf)) {
            throw "The release is missing $asset."
        }
    }

    $samples = Join-Path $app 'Samples'
    New-Item -Path $samples -ItemType Directory | Out-Null
    foreach ($sample in @('samples/scan-import/block-100x60x40-mm.ply',
                         'samples/scan-import/points-with-normals-and-rgb.asc',
                         'samples/scan-import/textured-cube.glb',
                         'samples/indoor-analysis/Classroom.subterra',
                         'samples/indoor-analysis/classroom-meters-zup.ply')) {
        Copy-Item -LiteralPath (Join-Path $repo $sample) -Destination $samples
    }
    Copy-Item -LiteralPath (Join-Path $repo 'README.md'),(Join-Path $repo 'CHANGELOG.md') -Destination $app
    $docImages = Join-Path $app 'docs/images'
    New-Item -Path $docImages -ItemType Directory -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $repo 'docs/images/classroom-plan.png') -Destination $docImages

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $stagedArchive = Join-Path $staging ([IO.Path]::GetFileName($archive))
    [IO.Compression.ZipFile]::CreateFromDirectory($app, $stagedArchive, [IO.Compression.CompressionLevel]::Optimal, $true)
    $hash = (Get-FileHash -LiteralPath $stagedArchive -Algorithm SHA256).Hash.ToLowerInvariant()
    Move-Item -LiteralPath $stagedArchive -Destination $archive
    Set-Content -LiteralPath $checksum -Encoding ascii -Value "$hash  SubTerra-Windows-x64.zip"
    Write-Output $archive
}
finally {
    $resolvedStaging = (Resolve-Path -LiteralPath $staging).ProviderPath
    if ($resolvedStaging -ne $staging -or (Split-Path -Parent $resolvedStaging) -ne $stagingParent -or
        ((Get-Item -LiteralPath $resolvedStaging).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Unexpected staging location: $resolvedStaging"
    }
    Remove-Item -LiteralPath $resolvedStaging -Recurse -Force
}
