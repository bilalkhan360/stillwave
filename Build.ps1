$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot 'Source\Build.ps1'
$output = Join-Path $PSScriptRoot 'Stillwave.exe'
$runtime = 'Runtime\Python\python.exe'
if (-not (Test-Path -LiteralPath (Join-Path $PSScriptRoot $runtime))) {
    throw 'The bundled Stillwave Python runtime is missing.'
}
& $source -OutputPath $output -MusicDlPython $runtime
