param([Parameter(Mandatory)][string]$Executable)

$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath $Executable).Path
$fixture = Join-Path ([IO.Path]::GetTempPath()) "11toXP-cli-$([guid]::NewGuid())"
$null = New-Item -ItemType Directory -Path $fixture

function Read-Status([switch]$RestorePreview) {
    $start = [Diagnostics.ProcessStartInfo]::new($exe)
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $arguments = @(if ($RestorePreview) { '--restore'; '--dry-run' } else { '--status' })
    foreach ($arg in ($arguments + @('--state-dir', $fixture))) { $start.ArgumentList.Add($arg) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(15000)) {
            $process.Kill()
            throw '11toXP status did not exit.'
        }
        [pscustomobject]@{ exit = $process.ExitCode; output = $stdout.Result; error = $stderr.Result }
    }
    finally { $process.Dispose() }
}

try {
    $empty = Read-Status
    if ($empty.exit -ne 0 -or ($empty.output | ConvertFrom-Json).recordedPhase) { throw 'Expected no recovery record.' }

    $path = Join-Path $fixture 'theme-state.json'
    $record = '{"Schema":1,"Phase":2,"OriginalAutoHide":false,"WallpaperRestorePending":true,"StartupCommand":"private-file-path"}'
    [IO.File]::WriteAllText($path, $record)
    $active = Read-Status
    $status = $active.output | ConvertFrom-Json
    if ($active.exit -ne 0 -or $status.recordedPhase -ne 'restoring' -or -not $status.wallpaperRestorePending -or
        $active.output.Contains('private-file-path') -or [IO.File]::ReadAllText($path) -ne $record) {
        throw 'Unexpected recovery status or a changed file.'
    }

    $plan = Read-Status -RestorePreview
    $planned = $plan.output | ConvertFrom-Json
    if ($plan.exit -ne 0 -or -not $planned.dryRun -or -not $planned.taskbar -or -not $planned.signIn -or
        -not $planned.wallpaper -or $plan.output.Contains('private-file-path') -or [IO.File]::ReadAllText($path) -ne $record) {
        throw 'Unexpected restore preview or a changed file.'
    }

    [IO.File]::WriteAllText($path, 'invalid')
    $bad = Read-Status
    if ($bad.exit -ne 1 -or $bad.output -or [IO.File]::ReadAllText($path) -ne 'invalid') {
        throw 'Bad recovery record was not rejected without changes.'
    }
    '11toXP CLI: all four checks passed.'
}
finally {
    if ($path -and (Test-Path -LiteralPath $path -PathType Leaf)) { Remove-Item -LiteralPath $path }
    if (Test-Path -LiteralPath $fixture -PathType Container) { [IO.Directory]::Delete($fixture) }
}
