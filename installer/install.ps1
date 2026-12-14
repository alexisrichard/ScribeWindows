<#
.SYNOPSIS
Installs Scribe for the current user. No administrator right is necessary.

.DESCRIPTION
Run it from the extracted package folder:
    powershell -ExecutionPolicy Bypass -File .\install.ps1

It installs into %LOCALAPPDATA%\Scribe:
  app\ScribeCapture.exe     the capture app (notification-area icon)
  venv\                     the pipeline (scribe.exe), with a private Python from uv
  bin\                      uv, whisper.cpp, ffmpeg
  models\                   the whisper model, the VAD model, the speaker model
It writes %USERPROFILE%\.config\scribe\config.toml if it does not exist, adds a Start menu
shortcut, and starts the app. Each download is checked against a pinned SHA-256.
It runs again safely: it keeps the config and every file that is already correct.

Recordings, transcripts and the archive are in %USERPROFILE%\Scribe. -Uninstall never
touches them, nor the vault.
#>
[CmdletBinding()]
param(
    # The Obsidian vault folder for the notes. Asked if not given.
    [string]$Vault,
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'Scribe'),
    # large-v3-turbo is the production model (D-21). tiny is for tests only.
    [ValidateSet('large-v3-turbo', 'tiny')]
    [string]$WhisperModel = 'large-v3-turbo',
    # The first language of the menu, and the language of a recovered job.
    [ValidateSet('fr', 'en')]
    [string]$Language = 'fr',
    # Use the NVIDIA CUDA build of whisper.cpp (download of about 740 MB).
    [switch]$Cuda,
    # Update old generated tool and model paths after a move or a model change.
    [switch]$MigrateConfig,
    [switch]$NoLaunch,
    [switch]$Unattended,
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# Pinned downloads. To update one, change the URL and the SHA-256 together, from the
# publisher's own metadata (GitHub release digest, Hugging Face LFS object id).
# Hugging Face URLs name a commit, not "main": a new upload must not break the install.
$Downloads = @{
    uv           = @{ Url = 'https://github.com/astral-sh/uv/releases/download/0.13.14/uv-x86_64-pc-windows-msvc.zip'
                      Sha256 = '6590eab7ee7abf178b34ac8213e3b9ecff61c79c04a4f84cc381481cd0269113' }
    whisper      = @{ Url = 'https://github.com/ggml-org/whisper.cpp/releases/download/b5907/whisper-blas-bin-x64.zip'
                      Sha256 = '98a4691eb23a3a2afe91b0773bea5b2b4bcd5e7432a49e588724e84268711f11' }
    whisper_cuda = @{ Url = 'https://github.com/ggml-org/whisper.cpp/releases/download/b5907/whisper-bin-win-cuda-12.4.0-x64.zip'
                      Sha256 = '34f872ce724ca1ff0a4afca481853e5ee74250f8cb22153e499f953562846039' }
    ffmpeg       = @{ Url = 'https://github.com/GyanD/codexffmpeg/releases/download/9.1/ffmpeg-9.1-essentials_build.zip'
                      Sha256 = 'b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd' }
    'large-v3-turbo' = @{ Url = 'https://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/ggml-large-v3-turbo.bin'
                      Sha256 = '1fc70f774d38eb169993ac391eea357ef47c88757ef72ee5943879b7e8e2bc69' }
    tiny         = @{ Url = 'https://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/ggml-tiny.bin'
                      Sha256 = 'be07e048e1e599ad46341c8d2a135645097a538221678b7acdd1b1919c6e1b21' }
    vad          = @{ Url = 'https://huggingface.co/ggml-org/whisper-vad/resolve/9ffd54a1e1ee413ddf265af9913beaf518d1639b/ggml-silero-v5.1.2.bin'
                      Sha256 = '29940d98d42b91fbd05ce489f3ecf7c72f0a42f027e4875919a28fb4c04ea2cf' }
    # The publisher gives no digest for this file. Pinned on 2026-12-11 from two independent
    # downloads that gave the same value: the Windows CI run and a macOS machine.
    titanet      = @{ Url = 'https://github.com/k2-fsa/sherpa-onnx/releases/download/speaker-recongition-models/nemo_en_titanet_small.onnx'
                      Sha256 = 'ad4a1802485d8b34c722d2a9d04249662f2ece5d28a7a039063ca22f515a789e' }
}

$ConfigPath = if ($env:SCRIBE_CONFIG) { $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($env:SCRIBE_CONFIG) }
              else { Join-Path $env:USERPROFILE '.config\scribe\config.toml' }
. (Join-Path $PSScriptRoot 'InstallFiles.ps1')
$Shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'Scribe.lnk'

function Step([string]$Text) { Write-Host "==> $Text" -ForegroundColor Cyan }

function Expand-Tool([string]$Name, [string]$Exe, [string]$Target) {
    # Reuse a tool only when the package pin and the local inventory still match.
    $stamp = Join-Path $Target '.source'
    if (Test-ScribeToolCache $programDir $Target $Exe $Downloads[$Name] $unmanaged) {
        Write-Host "    $Exe is already installed"
        return
    }
    $zip = Join-Path $downloadDir "$Name.zip"
    Get-Verified $Name $zip
    $temp = Join-Path $downloadDir $Name
    Expand-Archive $zip -DestinationPath $temp
    # The archives keep the binaries in a sub-folder (Release\, bin\): take the folder of the exe.
    $found = Get-ChildItem $temp -Recurse -Filter $Exe | Select-Object -First 1
    if (-not $found) { throw "$Exe not found in $Name" }
    New-Item -ItemType Directory -Force -Path $Target | Out-Null
    Get-ChildItem $found.DirectoryName | Copy-Item -Destination $Target -Recurse -Force
    Set-Content -LiteralPath $stamp -Value $Downloads[$Name].Sha256
    Remove-Item $temp -Recurse -Force
}

function Invoke-Checked([string]$Exe, [string[]]$Arguments) {
    & $Exe @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Exe $($Arguments -join ' ') failed with exit code $LASTEXITCODE" }
}

function To-TomlPath([string]$Path) {
    $p = $Path -replace '\\', '/'
    # Keep the slash of a drive root: "D:" alone is a relative path on Windows.
    if ($p.Length -gt 3) { $p = $p.TrimEnd('/') }
    $p
}

# A path as Explorer's "Copy as path" gives it, with quotes, or relative: make it a plain
# file-system path. ProviderPath, not Path: a UNC path must not get a provider prefix.
function Resolve-UserPath([string]$Path) {
    $clean = $Path.Trim().Trim('"').Trim()
    $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($clean)
}

$InstallDir = [IO.Path]::GetFullPath((Resolve-UserPath $InstallDir))
if ($InstallDir.Length -gt 3) { $InstallDir = $InstallDir.TrimEnd('\') }
if (-not $Uninstall -and -not (Test-Path -LiteralPath $ConfigPath)) {
    if (-not $Vault) {
        $default = Join-Path $env:USERPROFILE 'Documents\Obsidian\Scribe'
        if ($Unattended) { $Vault = $default }
        else {
            $answer = Read-Host "Obsidian vault folder for the notes [$default]"
            $Vault = if ($answer -and $answer.Trim().Trim('"')) { $answer } else { $default }
        }
    }
    $Vault = Resolve-UserPath $Vault
} else { $Vault = '' }

$package = $PSScriptRoot
if ($InstallDir -eq [IO.Path]::GetPathRoot($InstallDir)) { throw 'Choose a dedicated program folder.' }
$guard = Enter-ScribeInstall
$downloadDir = $null
$inventoryPending = $false
$updating = $false
$programDir = $InstallDir
try {
    Assert-ScribePayload $package
    Assert-ScribeIdle $package $InstallDir $Vault
    # A previous setup may have stopped between two directory moves.
    Complete-ScribeUpdate $InstallDir $ConfigPath
    if ($Uninstall) {
        Step 'removing the files in the Scribe manifest'
        Remove-ScribeFiles $InstallDir
        Remove-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'Scribe' -ErrorAction SilentlyContinue
        Remove-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run' -Name 'Scribe' -ErrorAction SilentlyContinue
        # login-item.registered stays: if the user turned off the start at login, a later install
        # must not turn it on again (D-22: registered once, never forced again).
        Remove-Item $Shortcut -Force -ErrorAction SilentlyContinue
        Write-Host "Removed the registered program files. Kept $ConfigPath and your data."
        return
    }

    foreach ($required in 'ScribeCapture.exe', 'requirements.lock', 'config.template.toml') {
        if (-not (Test-Path (Join-Path $package $required))) { throw "$required is missing next to install.ps1" }
    }
    $wheel = Get-ChildItem $package -Filter 'scribe_pipeline-*.whl' | Select-Object -First 1
    if (-not $wheel) { throw 'the pipeline wheel is missing next to install.ps1' }

    Step 'checking this PC'
    if ($env:PROCESSOR_ARCHITECTURE -ne 'AMD64') { throw "Scribe supports x64 Windows only (this is $env:PROCESSOR_ARCHITECTURE)" }
    $build = [Environment]::OSVersion.Version.Build
    if ($build -lt 20348) {
        Write-Warning "Windows build $build cannot capture the audio of a meeting app (build 20348 or later is necessary). Scribe records the microphone only."
    }

    $unmanaged = Get-ScribeUnmanagedFiles $InstallDir
    $downloadDir = Join-Path ([IO.Path]::GetTempPath()) ("scribe-install-" + [Guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($downloadDir) | Out-Null
    if ([IO.File]::Exists((Join-Path $InstallDir 'app\ScribeCapture.exe'))) {
        $programDir = New-ScribeUpdate $InstallDir
        $updating = $true
    } else {
        $inventoryPending = $true
    }
    Step 'uv (Python manager)'
    Expand-Tool 'uv' 'uv.exe' (Join-Path $programDir 'bin\uv')
    $uv = Join-Path $programDir 'bin\uv\uv.exe'

    Step 'pipeline (private Python 3.12, locked dependencies)'
    $env:UV_PYTHON_INSTALL_DIR = Join-Path $InstallDir 'python'
    $env:UV_CACHE_DIR = Join-Path $downloadDir 'uv-cache'
    $venv = Join-Path $programDir 'venv'
    $python = Join-Path $venv 'Scripts\python.exe'
    # --managed-python: a Python that uv downloads into the install folder, never a Python that is
    # already on the PC. Otherwise the pipeline depends on whatever the user installs or removes.
    if (-not (Test-Path $python)) { Invoke-Checked $uv @('venv', '--managed-python', '--python', '3.12', $venv) }

    $modelFile = "ggml-$WhisperModel.bin"
    $checkArgs = @($ConfigPath, $InstallDir, $modelFile)
    if ($MigrateConfig) { $checkArgs += '--migrate' }
    if (Test-Path -LiteralPath $ConfigPath) {
        Step 'checking configuration changes before downloads'
        # Use the packaged checker directly from the wheel (standard library only).
        # A refused migration leaves the existing pipeline and models untouched.
        $plan = 'import sys; sys.path.insert(0, sys.argv.pop(1)); from scribe_pipeline.install_check import main; main()'
        Invoke-Checked $python (@('-I', '-c', $plan, $wheel.FullName) + $checkArgs + @('--plan-only'))
    }

    Invoke-Checked $uv @('pip', 'install', '--python', $python, '--require-hashes', '-r', (Join-Path $package 'requirements.lock'))
    Invoke-Checked $uv @('pip', 'install', '--python', $python, '--no-deps', '--reinstall', $wheel.FullName)

    Step 'whisper.cpp'
    $whisperName = if ($Cuda) { 'whisper_cuda' } else { 'whisper' }
    Expand-Tool $whisperName 'whisper-cli.exe' (Join-Path $programDir 'bin\whisper')

    Step 'ffmpeg'
    Expand-Tool 'ffmpeg' 'ffmpeg.exe' (Join-Path $programDir 'bin\ffmpeg')

    Step 'models'
    Get-Verified $WhisperModel (Join-Path $programDir "models\$modelFile")
    Get-Verified 'vad' (Join-Path $programDir 'models\ggml-silero-v5.1.2.bin')
    Get-Verified 'titanet' (Join-Path $programDir 'models\nemo_en_titanet_small.onnx')

    Step 'capture app'
    $app = Join-Path $programDir 'app\ScribeCapture.exe'
    New-Item -ItemType Directory -Force -Path (Split-Path $app) | Out-Null
    Copy-Item (Join-Path $package 'ScribeCapture.exe') $app -Force
    if ((Get-FileHash -LiteralPath $app).Hash -ne (Get-FileHash -LiteralPath (Join-Path $package 'ScribeCapture.exe')).Hash) {
        throw 'The installed application does not match the package.'
    }
    if ($updating) {
        Invoke-Checked $python @('-I', '-c', 'import scribe_pipeline.cli, sherpa_onnx')
        Assert-ScribeIdle (Join-Path $programDir 'app') $InstallDir $Vault
        Switch-ScribeUpdate $InstallDir $ConfigPath
        $programDir = $InstallDir
        $app = Join-Path $InstallDir 'app\ScribeCapture.exe'
        $uv = Join-Path $InstallDir 'bin\uv\uv.exe'
        $venv = Join-Path $InstallDir 'venv'
        $python = Join-Path $venv 'Scripts\python.exe'
        # Rewrite the console launcher with the final absolute interpreter path.
        Invoke-Checked $uv @('pip', 'install', '--python', $python, '--no-deps', '--reinstall', $wheel.FullName)
    }

    Step 'configuration'
    if (Test-Path $ConfigPath) {
        # -Vault and -Language apply to a new config only. Change an existing one in the file.
        Write-Host "    keeping $ConfigPath (-Vault and -Language apply to a new config only)"
    }
    else {
        [IO.Directory]::CreateDirectory($Vault) | Out-Null
        $threads = [Math]::Min([Environment]::ProcessorCount, 8)
        $text = Get-Content (Join-Path $package 'config.template.toml') -Raw
        $text = $text.Replace('{{VAULT}}', (To-TomlPath $Vault))
        $text = $text.Replace('{{INSTALL}}', (To-TomlPath $InstallDir))
        $text = $text.Replace('{{WHISPER_MODEL}}', $modelFile)
        $text = $text.Replace('{{THREADS}}', "$threads")
        $text = $text.Replace('{{LANGUAGE}}', $Language)
        if ($text -match '\{\{') { throw 'config.template.toml has a placeholder that install.ps1 does not fill' }
        New-Item -ItemType Directory -Force -Path (Split-Path $ConfigPath) | Out-Null
        # UTF-8 without a byte order mark: TOML parsers can refuse a BOM.
        [IO.File]::WriteAllText($ConfigPath, $text, (New-Object Text.UTF8Encoding $false))
        if ($updating) { [IO.File]::WriteAllText((Join-Path $InstallDir '.scribe-update\created-config'), '') }
        Write-Host "    wrote $ConfigPath"
    }

    Step 'checking configured tools and models'
    Invoke-Checked $python (@('-I', '-m', 'scribe_pipeline.install_check') + $checkArgs)
    Step 'checking the pipeline'
    Invoke-Checked (Join-Path $venv 'Scripts\scribe.exe') @('status')

    Assert-ScribeIdle (Join-Path $InstallDir 'app') $InstallDir $Vault
    $inventoryPending = $false
    Write-ScribeManifest $InstallDir $unmanaged
    $shell = New-Object -ComObject WScript.Shell
    $link = $shell.CreateShortcut($Shortcut)
    $link.TargetPath = $app
    $link.Description = 'Scribe meeting capture'
    $link.Save()
    Write-Host "    Start menu: Scribe"
    if (-not $NoLaunch) {
        # The app takes the capture mutex at startup. Keep the previous
        # files until Windows starts the new process.
        Step 'starting Scribe'
        $guard.ReleaseMutex()
        $guard.Dispose()
        $guard = $null
        $process = Start-Process -FilePath $app -PassThru
        if ($process.WaitForExit(1500)) { throw 'Scribe closed during startup.' }
        Write-Host '    Look for the grey ring in the notification area (it can be in the ^ overflow).'
    }
    if ($updating) {
        Complete-ScribeUpdate $InstallDir $ConfigPath -Commit
        $updating = $false
    }
} finally {
    try {
        if ($updating) {
            if (-not $guard) {
                # Never replace files under a running capture or worker.
                $guard = Enter-ScribeInstall
                Assert-ScribeIdle $package $InstallDir $Vault
            }
            Complete-ScribeUpdate $InstallDir $ConfigPath
        }
        # Keep an inventory of an incomplete first install.
        if ($inventoryPending -and [IO.Directory]::Exists($InstallDir)) {
            try { Write-ScribeManifest $InstallDir $unmanaged }
            catch { Write-Warning "Could not register the partial installation. $($_.Exception.Message)" }
        }
    } finally {
        if ($guard) {
            $guard.ReleaseMutex()
            $guard.Dispose()
        }
        if ($downloadDir) { Remove-Item -LiteralPath $downloadDir -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

Write-Host ''
Write-Host 'Scribe is installed. Test the capture before the first real meeting:' -ForegroundColor Green
Write-Host "    & '$app' --self-test in-person 10"
Write-Host "    & '$app' --self-test teams 20    (during a Teams test call)"
