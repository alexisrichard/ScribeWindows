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
    if ($env:OS -eq 'Windows_NT') {
        # The private Python installed by uv has a minor-to-patch junction.
        $runtime = Join-Path $root 'runtime with spaces'
        $python = Join-Path $runtime 'python'
        $patch = Join-Path $python 'cpython-3.12.16-windows-x86_64-none'
        $aliasPath = Join-Path $python 'cpython-3.12-windows-x86_64-none'
        [IO.Directory]::CreateDirectory($patch) | Out-Null
        $exe = Join-Path $patch 'python.exe'
        [IO.File]::WriteAllText($exe, 'private runtime')
        New-Item -ItemType Junction -Path $aliasPath -Target $patch | Out-Null
        try {
            Write-ScribeManifest $runtime @{}
            $links = @{}
            $files = Read-ScribeManifest $runtime $links
            if ($files.Count -ne 1 -or $links.Count -ne 1) { throw 'Incorrect Python inventory.' }
            $exclude = Get-ScribeUnmanagedFiles $runtime
            if ($exclude.Count) { throw 'Setup did not recognize its own Python.' }
            Write-ScribeManifest $runtime $exclude
            $keep = Join-Path $patch 'keep.txt'
            [IO.File]::WriteAllText($keep, 'keep')
            Remove-ScribeFiles $runtime
            if ([IO.File]::Exists($exe) -or (Test-Path -LiteralPath $aliasPath) -or
                [IO.File]::ReadAllText($keep) -ne 'keep') { throw 'Incorrect Python cleanup.' }
        } finally {
            if (Test-Path -LiteralPath $aliasPath) { [IO.Directory]::Delete($aliasPath, $false) }
        }
        $outside = Join-Path $root 'cpython-3.12.16-windows-x86_64-none'
        [IO.Directory]::CreateDirectory($outside) | Out-Null
        New-Item -ItemType Junction -Path $aliasPath -Target $outside | Out-Null
        try { Assert-Refused { Get-ScribeFiles $runtime } }
        finally { [IO.Directory]::Delete($aliasPath, $false) }
    }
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
    # Verify both the extracted files and the one-wheel contract.
    $package = Join-Path $root 'package'
    [IO.Directory]::CreateDirectory($package) | Out-Null
    $payloadHashes = @{}
    foreach ($name in 'ScribeCapture.exe', 'config.template.toml', 'requirements.lock', 'scribe_pipeline-fixture.whl') {
        $path = Join-Path $package $name
        [IO.File]::WriteAllText($path, $name)
        $payloadHashes[$name] = (Get-FileHash -LiteralPath $path).Hash
    }
    [IO.File]::WriteAllText((Join-Path $package 'payload.json'), ($payloadHashes | ConvertTo-Json))
    Assert-ScribePayload $package
    [IO.File]::WriteAllText($path, 'incomplete')
    Assert-Refused { Assert-ScribePayload $package }

    $upgrade = Join-Path $root 'upgrade with spaces'
    $config = Join-Path $root 'settings.toml'
    $active = Join-Path $upgrade 'app/ScribeCapture.exe'
    $local = Join-Path $upgrade 'app/keep.txt'
    [IO.Directory]::CreateDirectory((Join-Path $upgrade 'app')) | Out-Null
    [IO.File]::WriteAllText($active, 'previous')
    [IO.File]::WriteAllText($config, 'previous config')
    Write-ScribeManifest $upgrade @{}
    [IO.File]::WriteAllText($local, 'keep')
    foreach ($step in 'prepare', 'partial', 'validate', 'commit') {
        $stage = New-ScribeUpdate $upgrade
        [IO.File]::WriteAllText((Join-Path $stage 'app/ScribeCapture.exe'), 'candidate')
        if ([IO.File]::ReadAllText($active) -ne 'previous') { throw 'Changed the app before activation.' }
        if ($step -eq 'partial') {
            [IO.Directory]::Delete((Join-Path $stage 'app'), $true)
            Assert-Refused { Switch-ScribeUpdate $upgrade $config }
        } elseif ($step -ne 'prepare') {
            Switch-ScribeUpdate $upgrade $config
            [IO.File]::WriteAllText($config, 'candidate config')
            Write-ScribeManifest $upgrade @{ (Join-Path 'app' 'keep.txt') = $true }
        }
        Complete-ScribeUpdate $upgrade $config -Commit:($step -eq 'commit')
        $expected = if ($step -eq 'commit') { 'candidate' } else { 'previous' }
        if ([IO.File]::ReadAllText($active) -ne $expected -or
            [IO.File]::ReadAllText($config) -ne "$expected config" -or
            [IO.File]::ReadAllText($local) -ne 'keep') { throw "Incorrect recovery at $step." }
        $installed = Read-ScribeManifest $upgrade
        if ($installed[(Join-Path 'app' 'ScribeCapture.exe')] -ne (Get-FileHash -LiteralPath $active).Hash) {
            throw 'The previous manifest was lost.'
        }
    }
    $guard = Enter-ScribeInstall
    try { Assert-Refused { Enter-ScribeInstall } }
    finally { $guard.ReleaseMutex(); $guard.Dispose() }
    Write-Host 'Installer safety checks passed.'
} finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
