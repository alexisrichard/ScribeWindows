# Windows PowerShell 5.1. Use a private test tree and no registry or process changes.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../../installer/InstallFiles.ps1')

function Assert-Refused([scriptblock]$Action) {
    try { & $Action } catch { return }
    throw 'Expected setup to refuse this operation.'
}

$root = Join-Path ([IO.Path]::GetTempPath()) ('scribe-test-' + [Guid]::NewGuid().ToString('N'))
try {
    [IO.Directory]::CreateDirectory($root) | Out-Null
    $personal = Join-Path $root 'notes.md'
    [IO.File]::WriteAllText($personal, 'keep')
    Assert-Refused { Get-ScribeUnmanagedFiles $root }
    Assert-Refused { Remove-ScribeFiles $root }
    if ([IO.File]::ReadAllText($personal) -ne 'keep') { throw 'Lost a personal file.' }
    $program = Join-Path $root 'Scribe program'
    $exclude = Get-ScribeUnmanagedFiles $program
    $app = Join-Path $program 'app'
    [IO.Directory]::CreateDirectory($app) | Out-Null
    $binary = Join-Path $app 'ScribeCapture.exe'
    $changed = Join-Path $app 'example.txt'
    [IO.File]::WriteAllText($binary, 'version one')
    [IO.File]::WriteAllText($changed, 'original')
    Write-ScribeManifest $program $exclude
    $extra = Join-Path $app 'user.md'
    [IO.File]::WriteAllText($extra, 'keep')
    [IO.File]::WriteAllText($changed, 'edited')
    $exclude = Get-ScribeUnmanagedFiles $program
    [IO.File]::WriteAllText($binary, 'version two')
    $editedAfter = Join-Path $app 'second.txt'
    [IO.File]::WriteAllText($editedAfter, 'original')
    Write-ScribeManifest $program $exclude
    [IO.File]::WriteAllText($editedAfter, 'edited')
    Remove-ScribeFiles $program
    if ([IO.File]::Exists($binary)) { throw 'A managed file remains.' }
    if ([IO.File]::ReadAllText($extra) -ne 'keep') { throw 'Lost an unlisted file.' }
    if ([IO.File]::ReadAllText($changed) -ne 'edited') { throw 'Lost an edited file.' }
    if ([IO.File]::ReadAllText($editedAfter) -ne 'edited') { throw 'Lost a file changed after the update.' }
    # Substitute a local writer for curl. A bad pin must fail even before the writer runs.
    $script:attempts = 0
    function Save-ScribeDownload([string]$Url, [string]$Part) {
        $script:attempts++
        [IO.File]::WriteAllText($Part, $payload)
        if ($payload -eq 'interrupted') { throw 'Interrupted' }
    }
    $model = Join-Path $root 'model.bin'
    [IO.File]::WriteAllText($model, 'original')
    $Downloads = @{ model = @{ Url = 'https://example.invalid/model' } }
    $payload = 'bad'
    Assert-Refused { Get-Verified model $model }
    $Downloads.model.Sha256 = 'bad'
    Assert-Refused { Get-Verified model $model }
    if ($script:attempts) { throw 'Started an unpinned download.' }
    $fixture = Join-Path $root 'fixture'
    [IO.File]::WriteAllText($fixture, 'replacement')
    $Downloads.model.Sha256 = (Get-FileHash -LiteralPath $fixture -Algorithm SHA256).Hash.ToLowerInvariant()
    foreach ($payload in 'bad', 'interrupted') {
        Assert-Refused { Get-Verified model $model }
        if ([IO.File]::ReadAllText($model) -ne 'original') { throw 'Lost the previous model.' }
        if (Get-ChildItem -LiteralPath $root -Filter '*.part*') { throw 'Partial download remains.' }
    }
    $payload = 'replacement'
    Get-Verified model $model
    Get-Verified model $model
    if ([IO.File]::ReadAllText($model) -ne 'replacement' -or $script:attempts -ne 3) {
        throw 'Model verification or cache reuse failed.'
    }
    $tool = Join-Path $root 'bin'
    [IO.Directory]::CreateDirectory($tool) | Out-Null
    $exe = Join-Path $tool 'example.exe'
    $dll = Join-Path $tool 'example.dll'
    [IO.File]::WriteAllText($exe, 'example')
    [IO.File]::WriteAllText($dll, 'library')
    [IO.File]::WriteAllText((Join-Path $tool '.source'), $Downloads.model.Sha256)
    Write-ScribeManifest $root @{}
    if (-not (Test-ScribeToolCache $root $tool 'example.exe' $Downloads.model @{})) {
        throw 'Verified tool was not reused.'
    }
    [IO.File]::WriteAllText($exe, 'changed')
    if (Test-ScribeToolCache $root $tool 'example.exe' $Downloads.model (Get-ScribeUnmanagedFiles $root)) {
        throw 'Changed tool was reused.'
    }
    [IO.File]::Delete($dll)
    if (Test-ScribeToolCache $root $tool 'example.exe' $Downloads.model @{}) {
        throw 'Incomplete tool was reused.'
    }
    $guard = Enter-ScribeInstall
    try { Assert-Refused { Enter-ScribeInstall } }
    finally { $guard.ReleaseMutex(); $guard.Dispose() }
    Write-Host 'Installer safety checks passed.'
} finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
