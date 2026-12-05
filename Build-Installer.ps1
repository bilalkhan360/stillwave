# Builds the Stillwave Windows installer.
#
# Requires Inno Setup 6. The compiled installer lands in dist\.

param(
    [string]$InnoSetup
)

$ErrorActionPreference = 'Stop'

if (-not $InnoSetup) {
    foreach ($candidate in @(
            (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
            (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe'),
            (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'))) {
        if (Test-Path -LiteralPath $candidate) {
            $InnoSetup = $candidate
            break
        }
    }
}

if (-not $InnoSetup -or -not (Test-Path -LiteralPath $InnoSetup)) {
    throw 'Inno Setup 6 was not found. Install it from https://jrsoftware.org/isdl.php or pass -InnoSetup with the path to ISCC.exe.'
}

# The installer packages the built executable, so make sure it is current first.
$app = Join-Path $PSScriptRoot 'Stillwave.exe'
if (-not (Test-Path -LiteralPath $app)) {
    throw 'Stillwave.exe is missing. Run Build.ps1 first.'
}

$script = Join-Path $PSScriptRoot 'installer\Stillwave.iss'
& $InnoSetup $script
if ($LASTEXITCODE -ne 0) {
    throw 'The Stillwave installer failed to build.'
}

Get-ChildItem (Join-Path $PSScriptRoot 'dist') -Filter '*.exe' |
    ForEach-Object { Write-Output $_.FullName }
