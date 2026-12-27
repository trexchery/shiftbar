# The built app (dist\shiftbar, after build.ps1) on a computer nobody uses, without a person: it installs itself, starts, is replaced
# while it runs, updates itself as a click on Update does it, goes back from a version that does not start, and removes itself. It writes to this user's own folders and registry, so it runs on GitHub's throwaway machines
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
$built = Join-Path $env:RUNNER_TEMP 'built' # dotnet cannot publish into a folder with an apostrophe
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

# GitHub as far as an update sees it. The app itself is the one that is shipped: it asks only GitHub, over HTTPS, and nothing can
# tell it otherwise. So this computer is told, as only its administrator can: GitHub's names lead here, and a certificate of our own
# is trusted, until this script ends.
Add-Type -IgnoreWarnings -WarningAction SilentlyContinue -TypeDefinition @'
using System; using System.Collections.Concurrent; using System.IO; using System.Net; using System.Net.Security; using System.Net.Sockets;
using System.Security.Cryptography; using System.Security.Cryptography.X509Certificates; using System.Text; using System.Threading;
public static class Hub
{
    /// What is at an address without its "https://": a file, or "> " and the address it leads to.
    public static readonly ConcurrentDictionary<string, string> At = new();
    public static readonly ConcurrentQueue<string> Asked = new();
    public static X509Certificate2 Open(string[] names, string ip, int port)
    {
        using var key = RSA.Create(2048);
        var ask = new CertificateRequest("CN=Shiftbar install check", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var also = new SubjectAlternativeNameBuilder();
        foreach (var n in names) also.AddDnsName(n);
        ask.CertificateExtensions.Add(also.Build());
        using var made = ask.CreateSelfSigned(DateTimeOffset.Now.AddHours(-1), DateTimeOffset.Now.AddHours(1));
        var mine = new X509Certificate2(made.Export(X509ContentType.Pfx));
        var door = new TcpListener(IPAddress.Parse(ip), port);
        door.Start();
        new Thread(() => { while (true) { var c = door.AcceptTcpClient(); ThreadPool.QueueUserWorkItem(_ => { try { Serve(c, mine); } catch (Exception e) { Asked.Enqueue("! " + e.Message); } }); } }) { IsBackground = true }.Start();
        return new X509Certificate2(made.Export(X509ContentType.Cert));
    }
    static void Serve(TcpClient c, X509Certificate2 mine)
    {
        using (c)
        using (var s = new SslStream(c.GetStream()))
        {
            s.AuthenticateAsServer(mine);
            var head = new StringBuilder();
            for (int b; !head.ToString().EndsWith("\r\n\r\n") && (b = s.ReadByte()) >= 0;) head.Append((char)b);
            var lines = head.ToString().Split("\r\n");
            var what = Array.Find(lines, l => l.StartsWith("Host: ")).Substring(6) + lines[0].Split(' ')[1];
            Asked.Enqueue(what);
            At.TryGetValue(what, out var found);
            using var body = found == null || found[0] == '>' ? Stream.Null : File.OpenRead(found);
            s.Write(Encoding.ASCII.GetBytes("HTTP/1.1 " + (found == null ? "404 x" : found[0] == '>' ? "302 x\r\nLocation: " + found.Substring(2) : "200 x") + "\r\nContent-Length: " + body.Length + "\r\nConnection: close\r\n\r\n"));
            body.CopyTo(s);
            s.ShutdownAsync().Wait();
        }
    }
}
'@
$github = 'api.github.com', 'github.com', 'release-assets.githubusercontent.com'
$hosts = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$were = [IO.File]::ReadAllBytes($hosts)
$trusted = [Security.Cryptography.X509Certificates.X509Store]::new('Root', 'LocalMachine')
$trusted.Open('ReadWrite')
$ours = $null

function Publish($version, $folder) {
    $zip = Join-Path $work "$version.zip"
    [IO.Compression.ZipFile]::CreateFromDirectory($folder, $zip, 'Fastest', $true)
    $asset = 'shiftbar-win-x64.zip'
    $at = "github.com/trexchery/shiftbar/releases/download/v$version/$asset"
    Set-Content "$zip.sha256" "$((Get-FileHash $zip).Hash.ToLower())  $asset"
    @{ tag_name = "v$version"; draft = $false; prerelease = $false; assets = @(
        @{ name = $asset; size = (Get-Item $zip).Length; browser_download_url = "https://$at" }
        @{ name = "$asset.sha256"; size = (Get-Item "$zip.sha256").Length; browser_download_url = "https://$at.sha256" }) } | ConvertTo-Json -Depth 4 | Set-Content "$zip.json"
    [Hub]::At[$at] = "> https://release-assets.githubusercontent.com/$version"
    [Hub]::At["release-assets.githubusercontent.com/$version"] = $zip
    [Hub]::At["$at.sha256"] = "$zip.sha256"
}
function Latest($version) { [Hub]::At['api.github.com/repos/trexchery/shiftbar/releases/latest'] = Join-Path $work "$version.zip.json" }

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$ui = [Windows.Automation.AutomationElement]
# A button of the panel, by what a screen reader calls it.
function Find($name) {
    try {
        foreach ($tray in Trays) {
            foreach ($window in $ui::RootElement.FindAll('Children', [Windows.Automation.PropertyCondition]::new($ui::ProcessIdProperty, $tray.Id))) {
                $found = $window.FindFirst('Descendants', [Windows.Automation.PropertyCondition]::new($ui::NameProperty, $name))
                if ($found) { return $found }
            }
        }
    }
    catch [Windows.Automation.ElementNotAvailableException] { } # it went this moment
}
function Wait-For($what, $is, $seconds = 60) {
    for ($until = (Get-Date).AddSeconds($seconds); (Get-Date) -lt $until; Start-Sleep -Milliseconds 200) { if (& $is) { Write-Host "ok  $what"; return } }
    throw "Not in $seconds s: $what"
}
function Click($name) {
    Wait-For "the panel has: $name" { Find $name }
    Start-Sleep -Milliseconds 800 # a button that has only just come takes no click
    (Find $name).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Version { [Diagnostics.FileVersionInfo]::GetVersionInfo($exe).FileVersion }

$engine = $null
try {
    $from = Join-Path $work 'shiftbar'
    Expand-Archive (Join-Path $PSScriptRoot '..\dist\shiftbar-win-x64.zip') $work
    Get-ChildItem $from -Recurse -File | ForEach-Object { Set-Content $_.FullName -Stream Zone.Identifier -Value "[ZoneTransfer]`r`nZoneId=3" }
    New-Item -ItemType Directory $accounts -Force | Out-Null
    Set-Content (Join-Path $accounts 'marker.txt') 'kept'

    # A newer version, built for its number only, and one that ends at once. While the first steps run.
    New-Item -ItemType Directory (Join-Path $work 'next') -Force | Out-Null
    $next = Join-Path $work 'next\shiftbar'
    Copy-Item $from $next -Recurse
    $building = Start-Process dotnet "publish `"$PSScriptRoot\Shiftbar\Shiftbar.csproj`" -c Release -p:Version=99.0.0 -o `"$built`" --nologo" -PassThru -NoNewWindow
    $null = $building.Handle
    $broken = Join-Path $work 'broken\shiftbar'
    New-Item -ItemType Directory (Join-Path $broken 'engine') -Force | Out-Null
    Copy-Item (Join-Path $from 'engine\*') (Join-Path $broken 'engine')
    $ran = Join-Path $work 'broken-ran.txt'
    Set-Content (Join-Path $work 'broken.cs') "[assembly: System.Reflection.AssemblyVersion(`"98.0.0.0`")] static class P { static int Main() { System.IO.File.WriteAllText(@`"$ran`", `"x`"); return 3; } }"
    & "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe "/out:$broken\shiftbar.exe" (Join-Path $work 'broken.cs')
    if ($LASTEXITCODE) { throw 'The broken version could not be made' }
    Publish '98.0.0' $broken
    Latest '98.0.0'
    $ours = [Hub]::Open($github, '127.0.0.2', 443)
    $trusted.Add($ours)
    Add-Content $hosts "`r`n127.0.0.2 $($github -join ' ')" # from here on GitHub is this computer

    Run (Join-Path $from 'shiftbar.exe') '--install --quiet'
    $names = { param($at) (Get-ChildItem $at -Recurse -File | ForEach-Object { $_.FullName.Substring($at.Length) } | Sort-Object) -join ' ' }
    Check 'every file of the download is installed, and no other' ((& $names $from) -eq (& $names $app))
    Check 'none is marked as a download any more' (-not (Get-ChildItem $app -Recurse -File | Get-Item -Stream Zone.Identifier -ErrorAction SilentlyContinue))
    Check 'the Start menu has it' ((New-Object -ComObject WScript.Shell).CreateShortcut($shortcut).TargetPath -eq $exe)
    Check 'the installed apps have it' ((Get-ItemProperty $entry).UninstallString -eq "`"$exe`" --uninstall")
    Check 'nothing was started' (-not (Trays))

    New-Item -ItemType Directory $data -Force | Out-Null
    Set-Content (Join-Path $data 'settings.json') '{"Pinned":true}' # the panel stays open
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

    if (-not $building.WaitForExit(90000) -or $building.ExitCode) { throw 'The newer version was not built' }
    Copy-Item (Join-Path $built 'shiftbar.exe') $next -Force
    Publish '99.0.0' $next
    $shipped = Version
    $before = (Trays)[0].Id
    Click 'Settings, a new version is out'
    Click 'Update: Shiftbar 98.0 is out'
    Wait-For 'the version that does not start was started' { Test-Path $ran }
    Latest '99.0.0' # a Shiftbar asks once, soon after its start
    Wait-For 'and the one before is back and runs' { (Trays).Count -eq 1 -and (Trays)[0].Id -ne $before -and (Version) -eq $shipped }
    Check 'it says why' ((Get-Content (Join-Path $data 'shiftbar.log') -Raw) -match 'The new version did not start, so this one is back')
    Check 'with every file it had' ((& $names $from) -eq (((& $names $app) -split ' ' | Where-Object { $_ -notmatch '\.shiftbar-' }) -join ' '))

    $before = (Trays)[0].Id
    Click 'Settings, a new version is out'
    Click 'Update: Shiftbar 99.0 is out'
    Wait-For 'the new version is in place and runs' { (Version) -like '99.0.0*' -and (Trays).Count -eq 1 -and (Trays)[0].Id -ne $before }
    Wait-For 'it is the one among the installed apps' { (Get-ItemProperty $entry).DisplayVersion -eq '99.0.0' }
    Check 'it said that it runs: there is no way back any more' (-not (Test-Path (Join-Path $app '.shiftbar-update')))
    Check 'the engine in use was not stopped by either' (-not $engine.HasExited)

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
    # A sign-in comes long after; here the scanner may still be reading the program that was installed a moment ago.
    Wait-For 'nothing reads what is left' { foreach ($file in Get-ChildItem $removed -File) { try { [IO.File]::Open($file.FullName, 'Open', 'ReadWrite', 'None').Dispose() } catch { return $false } }; $true }
    $later = (Get-ItemProperty "$windows\RunOnce").ShiftbarRemove
    cmd.exe /d /c ($later -replace '^cmd\.exe /c ', '')
    Check 'the next sign-in takes the rest' (-not (Test-Path $removed))
}
catch {
    Write-Host "== asked of GitHub: $([Hub]::Asked -join ', ')"
    foreach ($file in $said, (Join-Path $data 'shiftbar.log')) { if (Test-Path $file) { Write-Host "== $file"; Get-Content $file -Tail 40 } }
    throw
}
finally {
    [IO.File]::WriteAllBytes($hosts, $were)
    if ($ours) { $trusted.Remove($ours) }
    if ($building -and -not $building.HasExited) { $building.Kill($true) }
    if ($engine -and -not $engine.HasExited) { $engine.Kill() }
    Trays | Stop-Process -Force
}
