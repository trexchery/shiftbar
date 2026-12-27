# The built app (dist\shiftbar, after build.ps1) on a computer nobody uses, without a person: it installs itself, starts, is replaced
# while it runs, and removes itself. It writes to this user's own folders and registry, so it runs on GitHub's throwaway machines
# and nowhere else. No login is there or needed.
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'This installs and removes Shiftbar for the user who runs it: only for a hosted build machine.'
}
$local = [Environment]::GetFolderPath('LocalApplicationData')
$app = Join-Path $local 'Programs\shiftbar'
$exe = Join-Path $app 'shiftbar.exe'
$data = Join-Path $local 'shiftbar'
$removed = Join-Path $local 'shiftbar-removed'
$shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'Shiftbar.lnk'
$windows = 'HKCU:\Software\Microsoft\Windows\CurrentVersion'
$entry = "$windows\Uninstall\Shiftbar"
$accounts = Join-Path $env:USERPROFILE '.claude-swap-backup'
foreach ($there in $app, $shortcut, $entry) { if (Test-Path $there) { throw "Not a clean machine: $there" } }
if (Test-Path $data) { Remove-Item $data -Recurse -Force } # what a test before this one logged

$work = Join-Path $env:RUNNER_TEMP "a person's Downloads"
New-Item -ItemType Directory $work -Force | Out-Null
$said = Join-Path $work 'said.txt'

function Check($what, $is) { if (-not $is) { throw "Not so: $what" }; Write-Host "ok  $what" }
function Run($program, $arguments) {
    $p = Start-Process $program $arguments -PassThru -RedirectStandardError $said
    $null = $p.Handle # else its exit code is not kept
    if (-not $p.WaitForExit(60000)) { $p.Kill(); throw "$program $arguments did not end" }
    if ($p.ExitCode) { throw "$program $arguments ended with $($p.ExitCode): $(Get-Content $said -Raw)" }
}
function Trays { @(Get-Process shiftbar -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }) }
function Wait-Tray {
    $quit = $null
    for ($n = 0; $n -lt 150; $n++) {
        if ([Threading.EventWaitHandle]::TryOpenExisting("Local\Shiftbar-quit-$([Environment]::UserName)", [ref]$quit)) { $quit.Dispose(); return }
        Start-Sleep -Milliseconds 200
    }
    throw 'The tray did not start'
}

$engine = $null
try {
    $from = Join-Path $work 'shiftbar'
    Expand-Archive (Join-Path $PSScriptRoot '..\dist\shiftbar-win-x64.zip') $work
    Get-ChildItem $from -Recurse -File | ForEach-Object { Set-Content $_.FullName -Stream Zone.Identifier -Value "[ZoneTransfer]`r`nZoneId=3" }
    New-Item -ItemType Directory $accounts -Force | Out-Null
    Set-Content (Join-Path $accounts 'marker.txt') 'kept'

    Run (Join-Path $from 'shiftbar.exe') '--install --quiet'
    $names = { param($at) (Get-ChildItem $at -Recurse -File | ForEach-Object { $_.FullName.Substring($at.Length) } | Sort-Object) -join ' ' }
    Check 'every file of the download is installed, and no other' ((& $names $from) -eq (& $names $app))
    Check 'none is marked as a download any more' (-not (Get-ChildItem $app -Recurse -File | Get-Item -Stream Zone.Identifier -ErrorAction SilentlyContinue))
    Check 'the Start menu has it' ((New-Object -ComObject WScript.Shell).CreateShortcut($shortcut).TargetPath -eq $exe)
    Check 'the installed apps have it' ((Get-ItemProperty $entry).UninstallString -eq "`"$exe`" --uninstall")
    Check 'nothing was started' (-not (Trays))

    Start-Process $exe '--minimized'
    Wait-Tray
    Run $exe '--minimized' # one runs: this one leaves again
    $first = (Trays)[0].Id
    Check 'the installed copy runs, once' ((Trays).Count -eq 1)

    # An engine in use, as in a window opened as one account: it waits for a line that never comes.
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $app 'engine\cswap.exe'), 'add-token -')
    $start.UseShellExecute = $false
    $start.RedirectStandardInput = $true
    $engine = [Diagnostics.Process]::Start($start)
    Set-Content (Join-Path $app 'README.md') 'an older version'
    Set-ItemProperty $entry DisplayVersion '0.0.1'
    Run (Join-Path $from 'shiftbar.exe') '--install --quiet'
    Wait-Tray
    Check 'the update replaced the files' ((Get-FileHash (Join-Path $app 'README.md')).Hash -eq (Get-FileHash (Join-Path $from 'README.md')).Hash)
    Check 'and the version' ((Get-ItemProperty $entry).DisplayVersion -ne '0.0.1')
    Check 'the running copy left when asked, and the new one runs' ((Trays).Count -eq 1 -and (Trays)[0].Id -ne $first)
    Check 'the engine in use was not stopped' (-not $engine.HasExited)

    Set-ItemProperty "$windows\Run" shiftbar "`"$exe`" --minimized"
    $null = (Get-ItemProperty $entry).QuietUninstallString -match '^"([^"]+)" (.+)$'
    Run $Matches[1] $Matches[2]
    Check 'the program is gone' (-not (Test-Path $app))
    Check 'its shortcut, its entry, its settings and its start at sign-in are gone' (-not (Test-Path $shortcut) -and -not (Test-Path $entry) -and -not (Test-Path $data) -and
        -not (Get-ItemProperty "$windows\Run").PSObject.Properties['shiftbar'])
    Check 'no tray is left' (-not (Get-Process shiftbar -ErrorAction SilentlyContinue))
    Check 'the saved accounts are kept' ((Get-Content (Join-Path $accounts 'marker.txt')) -eq 'kept')
    Check 'the engine in use was not stopped by that either' (-not $engine.HasExited)
    $engine.Kill()
    $engine.WaitForExit()
    $later = (Get-ItemProperty "$windows\RunOnce").ShiftbarRemove
    cmd.exe /d /c ($later -replace '^cmd\.exe /c ', '')
    Check 'the next sign-in takes the rest' (-not (Test-Path $removed))
}
catch {
    foreach ($file in $said, (Join-Path $data 'shiftbar.log')) { if (Test-Path $file) { Write-Host "== $file"; Get-Content $file -Tail 40 } }
    throw
}
finally {
    if ($engine -and -not $engine.HasExited) { $engine.Kill() }
    Trays | Stop-Process -Force
}
