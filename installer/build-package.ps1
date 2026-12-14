#Requires -Version 7
<#
.SYNOPSIS
Builds the installation package: dist/ScribeWindows-<version>.zip.

.DESCRIPTION
The package holds everything that install.ps1 needs from this repository:
  ScribeCapture.exe        the capture app, self-contained (no .NET install on the target PC)
  scribe_pipeline-*.whl    the pipeline
  requirements.lock        the pipeline dependencies, pinned with hashes, from pipeline/uv.lock
  config.template.toml     the configuration that install.ps1 fills in
  install.ps1, InstallFiles.ps1, README.txt
Tools and models are not in the package: install.ps1 downloads them and checks each SHA-256.
Run it on Windows with the .NET 10 SDK and uv on PATH.
#>
[CmdletBinding()]
param([string]$Output = (Join-Path $PSScriptRoot '..' 'dist'))

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..')
$version = ([xml](Get-Content (Join-Path $root 'src/Scribe.Capture/Scribe.Capture.csproj'))).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
$stage = Join-Path $Output "ScribeWindows-$version"
Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path $stage | Out-Null

Write-Host "capture app $version"
dotnet publish (Join-Path $root 'src/Scribe.Capture/Scribe.Capture.csproj') -c Release -r win-x64 `
    --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -o (Join-Path $Output 'publish')
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }
Copy-Item (Join-Path $Output 'publish/ScribeCapture.exe') $stage

Write-Host 'pipeline wheel and locked requirements'
Push-Location (Join-Path $root 'pipeline')
try {
    uv build --wheel --out-dir $stage
    if ($LASTEXITCODE -ne 0) { throw 'uv build failed' }
    uv export --frozen --no-dev --no-emit-project --format requirements-txt -o (Join-Path $stage 'requirements.lock')
    if ($LASTEXITCODE -ne 0) { throw 'uv export failed' }
}
finally { Pop-Location }

Copy-Item (Join-Path $PSScriptRoot 'install.ps1'), (Join-Path $PSScriptRoot 'config.template.toml') $stage
Copy-Item (Join-Path $PSScriptRoot 'README.txt'), (Join-Path $PSScriptRoot 'InstallFiles.ps1') $stage
# The starter files for the note treatment (docs/AGENT-SETUP.md, phase 4).
Copy-Item (Join-Path $root 'vault-kit') $stage -Recurse

$payload = @{}
foreach ($item in Get-ChildItem -LiteralPath $stage -File) {
    $payload[$item.Name] = (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash
}
[IO.File]::WriteAllText((Join-Path $stage 'payload.json'), ($payload | ConvertTo-Json))

$zip = Join-Path $Output "ScribeWindows-$version.zip"
Remove-Item $zip -Force -ErrorAction SilentlyContinue
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip
Write-Host "package: $zip"
