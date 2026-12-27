# Builds the portable Shiftbar bundle:
#   dist\shiftbar\shiftbar.exe       tray app (self-contained .NET 8, single file)
#   dist\shiftbar\engine\cswap.exe   cswap engine (native, needs the C++ build tools of Visual Studio)
#   dist\shiftbar-win-x64.zip
# Then runs the C# suites: the engine's, and the tray's with its end-to-end engine test.
param([switch]$SkipTests)
$ErrorActionPreference = 'Stop'
$repo = Resolve-Path (Join-Path $PSScriptRoot '..')
$dist = Join-Path $repo 'dist'
$out = Join-Path $dist 'shiftbar'
Push-Location $repo
try {
    if (Test-Path $out) { Remove-Item $out -Recurse -Force }

    Write-Host '== engine (native)'
    # The compiler asks vswhere for the linker and looks for it on PATH only.
    $env:PATH += ';' + (Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer')
    dotnet publish dock\Cswap.Cli\Cswap.Cli.csproj -c Release -r win-x64 -o (Join-Path $out 'engine') --nologo
    if ($LASTEXITCODE) { throw 'engine build failed' }

    Write-Host '== tray app (dotnet publish)'
    dotnet publish dock\Shiftbar\Shiftbar.csproj -c Release -o $out --nologo
    if ($LASTEXITCODE) { throw 'dotnet publish failed' }
    Remove-Item (Join-Path $out '*.pdb'), (Join-Path $out 'engine\*.pdb') -ErrorAction SilentlyContinue
    Copy-Item LICENSE (Join-Path $out 'LICENSE.txt')
    # What is shipped inside: the .NET runtime, with the notices of what it is made of.
    $net = Split-Path ((Get-Command dotnet).Source)
    New-Item -ItemType Directory (Join-Path $out 'licenses') -Force | Out-Null
    Copy-Item (Join-Path $net 'LICENSE.txt') (Join-Path $out 'licenses\dotnet-LICENSE.txt')
    Copy-Item (Join-Path $net 'ThirdPartyNotices.txt') (Join-Path $out 'licenses\dotnet-ThirdPartyNotices.txt')
    Copy-Item README.md (Join-Path $out 'README.md')
    Copy-Item dock\tabtag.js (Join-Path $out 'tabtag.js') # an older version had people point BUN_OPTIONS at it: never missing
    # An update replaces only these; any other file someone keeps in the folder stays.
    Get-ChildItem $out -Recurse -File | ForEach-Object { $_.FullName.Substring($out.Length + 1).Replace('\', '/') } | Set-Content (Join-Path $out 'engine\files.txt')

    $engine = Join-Path $out 'engine\cswap.exe'
    & $engine --version
    if ($LASTEXITCODE) { throw 'engine smoke test failed' }

    if (-not $SkipTests) {
        Write-Host '== tests (engine)'
        dotnet test dock\Cswap.Tests\Cswap.Tests.csproj --nologo
        if ($LASTEXITCODE) { throw 'engine tests failed' }
        Write-Host '== tests (tray, with end-to-end engine test)'
        $env:SHIFTBAR_TEST_ENGINE = $engine
        dotnet test dock\Shiftbar.Tests\Shiftbar.Tests.csproj --nologo
        if ($LASTEXITCODE) { throw 'C# tests failed' }
    }

    $zip = Join-Path $dist 'shiftbar-win-x64.zip'
    if (Test-Path $zip) { Remove-Item $zip }
    Compress-Archive -Path $out -DestinationPath $zip
    Write-Host "== done: $out\shiftbar.exe  ($zip)"
}
finally { Pop-Location }
