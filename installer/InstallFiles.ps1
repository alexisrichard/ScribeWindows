# Windows PowerShell 5.1. The installer and the capture app use the same session mutex.
function Enter-ScribeInstall {
    $created = $false
    $guard = [Threading.Mutex]::new($true, 'Local\Scribe.Capture', [ref]$created)
    if (-not $created) {
        $guard.Dispose()
        throw 'Scribe is running. Finish any recording and quit Scribe before setup.'
    }
    return $guard
}

function Assert-ScribeIdle([string]$Package, [string]$Root, [string]$Vault) {
    $check = Join-Path $Package 'ScribeCapture.exe'
    if (-not (Test-Path -LiteralPath $check -PathType Leaf)) { throw "Missing $check in the package." }
    $arguments = '--check-install "{0}"' -f $Root
    if ($Vault) { $arguments += ' "{0}"' -f $Vault.Replace('\', '/') }
    $process = Start-Process -FilePath $check -ArgumentList $arguments -Wait -PassThru
    switch ($process.ExitCode) {
        0 { break }
        10 { throw 'Keep the vault separate from jobs, archive and state. Use a separate program folder outside these and the config folder.' }
        11 { throw 'Scribe reports an active recording. Wait until it stops.' }
        default { throw 'Cannot verify the config or recording state. Setup stopped before changing any files.' }
    }
    # A worker can outlive the app. Do not stop a process to replace its files.
    $prefix = $Root + [IO.Path]::DirectorySeparatorChar
    foreach ($item in Get-Process) {
        $path = try { $item.Path } catch { $null }
        if ($path -and $path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Wait for $($item.Name) to exit before setup."
        }
    }
}

function Get-ScribePythonJunction([string]$Root, [string]$Path) {
    # uv gives the venv a stable minor-version path pointing at a patch
    # installation alongside it. Inventory the junction itself, never its tree.
    $python = Join-Path $Root 'python'
    if ($Path -ne (Join-Path $python 'cpython-3.12-windows-x86_64-none')) {
        throw "Check the link at $Path."
    }
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    $targets = @($item.Target)
    if ($item.LinkType -ne 'Junction' -or $targets.Count -ne 1 -or -not $targets[0]) {
        throw "Check the Python junction at $Path."
    }
    $target = $targets[0].TrimEnd('\')
    $leaf = [IO.Path]::GetFileName($target)
    if ($leaf -notmatch '^cpython-3\.12\.[0-9]+-windows-x86_64-none$' -or
        $target -ne (Join-Path $python $leaf)) {
        throw "Check the Python junction target at $Path."
    }
    $attributes = [IO.File]::GetAttributes($target)
    if (($attributes -band [IO.FileAttributes]::ReparsePoint) -or
        -not ($attributes -band [IO.FileAttributes]::Directory)) {
        throw "Expected a local Python installation at $target."
    }
    return $leaf
}

function Get-ScribeFiles([string]$Root, [hashtable]$Junctions = @{}) {
    $files = @{}
    if ([IO.File]::GetAttributes($Root) -band [IO.FileAttributes]::ReparsePoint) {
        throw "Setup does not manage a linked program folder. Check $Root."
    }
    $pending = New-Object 'System.Collections.Generic.Stack[string]'
    foreach ($name in 'app', 'bin', 'models', 'python', 'venv') {
        $path = Join-Path $Root $name
        if (Test-Path -LiteralPath $path) { $pending.Push($path) }
    }
    while ($pending.Count -gt 0) {
        $dir = $pending.Pop()
        if ([IO.File]::GetAttributes($dir) -band [IO.FileAttributes]::ReparsePoint) {
            throw "Setup does not manage linked folders. Check $dir."
        }
        foreach ($entry in [IO.Directory]::EnumerateFileSystemEntries($dir)) {
            $attributes = [IO.File]::GetAttributes($entry)
            $key = $entry.Substring($Root.Length + 1)
            if ($attributes -band [IO.FileAttributes]::ReparsePoint) {
                $Junctions[$key] = Get-ScribePythonJunction $Root $entry
            } elseif ($attributes -band [IO.FileAttributes]::Directory) { $pending.Push($entry) }
            else { $files[$key] = $entry }
        }
    }
    return $files
}

function Read-ScribeManifest([string]$Root, [hashtable]$Junctions = @{}) {
    $path = Join-Path $Root '.scribe-install.json'
    $files = @{}
    if (Test-Path -LiteralPath $path) {
        $manifest = [IO.File]::ReadAllText($path) | ConvertFrom-Json
        if ($manifest.format -ne 'ScribeWindows/1' -or -not $manifest.files) {
            throw "Cannot verify the installation manifest at $path."
        }
        foreach ($entry in $manifest.files) { $files[$entry.path] = $entry.hash }
        foreach ($link in $manifest.junctions) { $Junctions[$link.path] = $link.target }
    }
    return $files
}

function Get-ScribeUnmanagedFiles([string]$Root) {
    $other = @{}
    if (-not (Test-Path -LiteralPath $Root)) { return $other }
    $knownLinks = @{}
    $managed = Read-ScribeManifest $Root $knownLinks
    $legacy = (Test-Path -LiteralPath (Join-Path $Root 'app\ScribeCapture.exe')) -and
              (Test-Path -LiteralPath (Join-Path $Root 'venv\Scripts\scribe.exe'))
    if ($managed.Count -eq 0 -and -not $legacy -and (Get-ChildItem -LiteralPath $Root -Force)) {
        throw 'Choose an empty program folder. Setup cannot identify the files in this folder.'
    }
    $links = @{}
    $existing = Get-ScribeFiles $Root $links
    foreach ($key in $links.Keys) {
        if ($knownLinks[$key] -ne $links[$key]) { $other[$key] = $true }
    }
    foreach ($key in $existing.Keys) {
        if (-not $managed.ContainsKey($key) -or
            (Get-FileHash -LiteralPath $existing[$key] -Algorithm SHA256).Hash -ne $managed[$key]) {
            $other[$key] = $true
        }
    }
    # Setup always writes the app from this package. A legacy upgrade keeps other unlisted files.
    if ($legacy) { $other.Remove((Join-Path 'app' 'ScribeCapture.exe')) }
    return $other
}

function Write-ScribeManifest([string]$Root, [hashtable]$Unmanaged) {
    $links = @{}
    $files = Get-ScribeFiles $Root $links
    $junctions = @(foreach ($key in $links.Keys) {
        if (-not $Unmanaged.ContainsKey($key)) { @{ path = $key; target = $links[$key] } }
    })
    $entries = foreach ($key in $files.Keys) {
        if (-not $Unmanaged.ContainsKey($key)) {
            @{ path = $key; hash = (Get-FileHash -LiteralPath $files[$key] -Algorithm SHA256).Hash }
        }
    }
    if (-not $entries) { throw 'No program files to register.' }
    $path = Join-Path $Root '.scribe-install.json'
    $temp = $path + '.' + [Guid]::NewGuid().ToString('N')
    $json = @{ format = 'ScribeWindows/1'; files = @($entries); junctions = $junctions } | ConvertTo-Json -Depth 4 -Compress
    [IO.File]::WriteAllText($temp, $json)
    if ([IO.File]::Exists($path)) {
        $backup = $temp + '.bak'
        [IO.File]::Replace($temp, $path, $backup)
        [IO.File]::Delete($backup)
    } else { [IO.File]::Move($temp, $path) }
}

function Remove-ScribeFiles([string]$Root) {
    $knownLinks = @{}
    $managed = Read-ScribeManifest $Root $knownLinks
    if ($managed.Count -eq 0) {
        throw 'No installation manifest. Setup left all files in place. Check the program folder manually.'
    }
    # Only use paths from the current inventory. Preserve new files and files that changed.
    $links = @{}
    $files = Get-ScribeFiles $Root $links
    # Remove only a registered, unchanged junction before its target files.
    # Directory.Delete(false) removes the junction without traversing it.
    foreach ($key in $links.Keys) {
        if ($knownLinks[$key] -eq $links[$key]) {
            [IO.Directory]::Delete((Join-Path $Root $key), $false)
        }
    }
    $parents = @{}
    foreach ($key in $files.Keys) {
        $path = $files[$key]
        if (-not $managed.ContainsKey($key)) { continue }
        if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $managed[$key]) { continue }
        [IO.File]::Delete($path)
        $parent = [IO.Path]::GetDirectoryName($path)
        while ($parent -and $parent -ne $Root) {
            $parents[$parent] = $true
            $parent = [IO.Path]::GetDirectoryName($parent)
        }
    }
    [IO.File]::Delete((Join-Path $Root '.scribe-install.json'))
    foreach ($dir in (@($parents.Keys) + @($Root) | Sort-Object Length -Descending)) {
        if ([IO.Directory]::GetFileSystemEntries($dir).Length -eq 0) {
            [IO.Directory]::Delete($dir, $false)
        }
    }
    if (Test-Path -LiteralPath $Root) { Write-Warning "Setup kept unlisted or changed files in $Root." }
}

function Save-ScribeDownload([string]$Url, [string]$Part) {
    & curl.exe -fL --proto '=https' --proto-redir '=https' --retry 3 --silent --show-error -o $Part $Url
    if ($LASTEXITCODE -ne 0) { throw 'Download failed.' }
}

function Get-Verified([string]$Name, [string]$Destination) {
    $item = $Downloads[$Name]
    if ($item.Sha256 -notmatch '\A[0-9a-f]{64}\z' -or $item.Url -notmatch '^https://') {
        throw "Missing or invalid download pin for $Name."
    }
    if ([IO.File]::Exists($Destination) -and
        (Get-FileHash -LiteralPath $Destination -Algorithm SHA256).Hash -eq $item.Sha256) {
        Write-Host "    $Name is already verified"
        return
    }

    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Destination)) | Out-Null
    $part = "$Destination.$([Guid]::NewGuid().ToString('N')).part"
    try {
        Write-Host "    downloading $Name"
        Save-ScribeDownload $item.Url $part
        if ((Get-FileHash -LiteralPath $part -Algorithm SHA256).Hash -ne $item.Sha256) {
            throw "Checksum mismatch for $Name. Kept the previous file."
        }
        if ([IO.File]::Exists($Destination)) {
            $backup = $part + '.bak'
            [IO.File]::Replace($part, $Destination, $backup)
            [IO.File]::Delete($backup)
        } else {
            [IO.File]::Move($part, $Destination)
        }
    } finally {
        [IO.File]::Delete($part)
    }
}

function Test-ScribeToolCache([string]$Root, [string]$Target, [string]$Exe, $Item, [hashtable]$Unmanaged) {
    $stamp = Join-Path $Target '.source'
    if ($Item.Sha256 -notmatch '\A[0-9a-f]{64}\z' -or -not [IO.File]::Exists($stamp) -or
        [IO.File]::ReadAllText($stamp).Trim() -ne $Item.Sha256) { return $false }
    # Get-ScribeUnmanagedFiles already compared each existing file with the last inventory.
    # Also require all previously installed files, including runtime DLLs, to still exist.
    $files = Read-ScribeManifest $Root
    $prefix = $Target.Substring($Root.Length + 1) + [IO.Path]::DirectorySeparatorChar
    if (-not $files.ContainsKey($prefix + $Exe)) { return $false }
    foreach ($key in $files.Keys) {
        if ($key.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) -and
            ($Unmanaged.ContainsKey($key) -or -not [IO.File]::Exists((Join-Path $Root $key)))) {
            return $false
        }
    }
    return $true
}

# The release ZIP has its own provenance check. Check the extracted payload
# before running the packaged executable or installing the wheel.
function Assert-ScribePayload([string]$Package) {
    $manifest = Join-Path $Package 'payload.json'
    $hashes = [IO.File]::ReadAllText($manifest) | ConvertFrom-Json
    $wheels = @(Get-ChildItem -LiteralPath $Package -Filter 'scribe_pipeline-*.whl' -File)
    if ($wheels.Count -ne 1) { throw 'Expected one Scribe pipeline wheel.' }
    foreach ($name in 'ScribeCapture.exe', 'requirements.lock', 'config.template.toml', $wheels[0].Name) {
        $hash = $hashes.PSObject.Properties[$name].Value
        if ($hash -notmatch '^[a-f0-9]{64}$' -or
            (Get-FileHash -LiteralPath (Join-Path $Package $name) -Algorithm SHA256).Hash -ne $hash) {
            throw "Package check failed for $name. Extract the package again."
        }
    }
}

# Keep the private Python at its stable base path. The Python launcher
# records this path in pyvenv.cfg. Only the virtual environment changes.
function New-ScribeUpdate([string]$Root) {
    $work = Join-Path $Root '.scribe-update'
    if (Test-Path -LiteralPath $work) { throw "Unfinished update at $work." }
    $stage = Join-Path $work 'candidate'
    $old = Join-Path $work 'previous'
    [IO.Directory]::CreateDirectory($stage) | Out-Null
    [IO.Directory]::CreateDirectory($old) | Out-Null
    [IO.File]::WriteAllText((Join-Path $work 'owner'), 'ScribeWindows/1')
    try {
        # The inventory rejects unexpected links. It includes local additions.
        $files = Get-ScribeFiles $Root
        foreach ($key in $files.Keys) {
            if ($key -match '^python[\\/]') { continue }
            $copy = Join-Path $stage $key
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($copy)) | Out-Null
            [IO.File]::Copy($files[$key], $copy)
        }
        foreach ($name in 'app', 'bin', 'venv', 'models') {
            [IO.Directory]::CreateDirectory((Join-Path $stage $name)) | Out-Null
        }
        $manifest = Join-Path $Root '.scribe-install.json'
        if ([IO.File]::Exists($manifest)) {
            [IO.File]::Copy($manifest, (Join-Path $stage '.scribe-install.json'))
        }
        return $stage
    } catch {
        Remove-Item -LiteralPath $work -Recurse -Force
        throw
    }
}

function Switch-ScribeUpdate([string]$Root, [string]$Config) {
    $work = Join-Path $Root '.scribe-update'
    $stage = Join-Path $work 'candidate'
    $old = Join-Path $work 'previous'
    if ([IO.File]::Exists($Config)) { [IO.File]::Copy($Config, (Join-Path $old 'config.toml')) }
    $manifest = Join-Path $Root '.scribe-install.json'
    if ([IO.File]::Exists($manifest)) { [IO.File]::Copy($manifest, (Join-Path $old 'manifest')) }
    [IO.File]::WriteAllText((Join-Path $work 'switching'), $Config)
    foreach ($name in 'bin', 'venv', 'models', 'app') {
        $live = Join-Path $Root $name
        if ([IO.Directory]::Exists($live)) {
            [IO.Directory]::Move($live, (Join-Path $old $name))
        } else {
            [IO.File]::WriteAllText((Join-Path $old "$name.absent"), '')
        }
        [IO.Directory]::Move((Join-Path $stage $name), $live)
    }
}

function Complete-ScribeUpdate([string]$Root, [string]$Config, [switch]$Commit) {
    $work = Join-Path $Root '.scribe-update'
    if (-not (Test-Path -LiteralPath $work)) { return }
    if (([IO.File]::GetAttributes($work) -band [IO.FileAttributes]::ReparsePoint) -or
        [IO.File]::ReadAllText((Join-Path $work 'owner')) -ne 'ScribeWindows/1') {
        throw "Cannot identify the update folder at $work."
    }
    $old = Join-Path $work 'previous'
    $stage = Join-Path $work 'candidate'
    $switching = Join-Path $work 'switching'
    if ([IO.File]::Exists($switching)) {
        if ([IO.File]::ReadAllText($switching) -ne $Config) { throw 'Use the original config path to recover setup.' }
        if (-not $Commit) {
            Write-Warning 'Restoring the previous Scribe installation.'
            foreach ($name in 'app', 'models', 'venv', 'bin') {
                $saved = Join-Path $old $name
                $live = Join-Path $Root $name
                if ([IO.Directory]::Exists($saved) -or [IO.File]::Exists((Join-Path $old "$name.absent"))) {
                    if ([IO.Directory]::Exists($live)) { [IO.Directory]::Move($live, (Join-Path $stage $name)) }
                    if ([IO.Directory]::Exists($saved)) { [IO.Directory]::Move($saved, $live) }
                }
            }
            $manifest = Join-Path $Root '.scribe-install.json'
            $savedManifest = Join-Path $old 'manifest'
            if ([IO.File]::Exists($savedManifest)) { [IO.File]::Copy($savedManifest, $manifest, $true) }
            else { [IO.File]::Delete($manifest) }
            $savedConfig = Join-Path $old 'config.toml'
            if ([IO.File]::Exists($savedConfig)) { [IO.File]::Copy($savedConfig, $Config, $true) }
            elseif ([IO.File]::Exists((Join-Path $work 'created-config'))) { [IO.File]::Delete($Config) }
        }
        [IO.File]::Delete($switching)
    }
    Remove-Item -LiteralPath $work -Recurse -Force
}
