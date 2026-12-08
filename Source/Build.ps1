param(
    [string]$OutputPath = (Join-Path $PSScriptRoot 'Stillwave.exe'),
    [string]$MusicDlPython,
    [string]$WebView2Sdk = (Join-Path (Split-Path $PSScriptRoot) 'webview2-sdk')
)

$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$metadata = Join-Path $env:WINDIR 'System32\WinMetadata'
$compiler = Join-Path $framework 'csc.exe'
if (-not (Test-Path -LiteralPath $compiler)) {
    throw 'The 64-bit .NET Framework C# compiler was not found. Build on 64-bit Windows 10 or 11 with .NET Framework enabled.'
}

$references = @('System.Net.Http.dll', 'System.Web.dll', 'System.Web.Extensions.dll', 'System.Drawing.dll', 'System.Security.dll', 'System.Runtime.dll', 'System.Runtime.InteropServices.WindowsRuntime.dll',
    'System.Runtime.WindowsRuntime.dll', 'System.Xaml.dll') |
    ForEach-Object { Join-Path $framework $_ }
$references += @('PresentationCore.dll', 'PresentationFramework.dll', 'WindowsBase.dll') |
    ForEach-Object { Join-Path $framework (Join-Path 'WPF' $_) }
$references += @('Windows.Foundation.winmd', 'Windows.Media.winmd', 'Windows.Storage.winmd') |
    ForEach-Object { Join-Path $metadata $_ }
$webViewLibraries = @('Microsoft.Web.WebView2.Core.dll', 'Microsoft.Web.WebView2.Wpf.dll') |
    ForEach-Object { Join-Path $WebView2Sdk (Join-Path 'lib\net462' $_) }
$webViewLoader = Join-Path $WebView2Sdk 'runtimes\win-x64\native\WebView2Loader.dll'
foreach ($file in ($webViewLibraries + $webViewLoader)) {
    if (-not (Test-Path -LiteralPath $file)) {
        throw 'Extract the Microsoft.Web.WebView2 NuGet package (1.0.4022.49) and pass its directory with -WebView2Sdk.'
    }
}
$references += $webViewLibraries

$outputFile = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
$resource = Join-Path $PSScriptRoot 'Player.xaml'
$bridge = Join-Path $PSScriptRoot 'MusicDlBridge.py'
$bit24Bridge = Join-Path $PSScriptRoot 'Bit24Bridge.py'
$audioBridge = Join-Path $PSScriptRoot 'AudioBridge.py'
$videoPage = Join-Path $PSScriptRoot 'YouTubePlayer.html'
$assetFolder = Join-Path $PSScriptRoot 'Assets'
$appIcon = Join-Path $assetFolder 'stillwave.ico'
$appIconPng = Join-Path $assetFolder 'stillwave-icon.png'
$appLogo = Join-Path $assetFolder 'stillwave-logo.png'
$appGlyph = Join-Path $assetFolder 'stillwave-glyph.png'
foreach ($asset in @($appIcon, $appIconPng, $appLogo, $appGlyph)) {
    if (-not (Test-Path -LiteralPath $asset)) {
        throw "Missing branding asset: $asset"
    }
}
$arguments = @('/nologo', '/target:winexe', '/optimize+', '/platform:x64', '/codepage:65001', "/out:$outputFile", "/win32icon:$appIcon", "/resource:$resource,Stillwave.Player.xaml", "/resource:$bridge,Stillwave.MusicDlBridge.py", "/resource:$bit24Bridge,Stillwave.Bit24Bridge.py", "/resource:$audioBridge,Stillwave.AudioBridge.py", "/resource:$videoPage,Stillwave.YouTubePlayer.html", "/resource:$appIconPng,Stillwave.Icon.png", "/resource:$appLogo,Stillwave.Logo.png", "/resource:$appGlyph,Stillwave.Glyph.png")
$arguments += $references | ForEach-Object { "/reference:$_" }
$arguments += @('CatalogClient.cs', 'LosslessAudio.cs', 'FlacTags.cs', 'AiffAudio.cs', 'AudioDecode.cs', 'Lrc.cs', 'ArchiveCatalog.cs', 'FunkwhaleCatalog.cs', 'MusicDlCatalog.cs', 'Bit24Catalog.cs', 'GdStudioCatalog.cs', 'MusicBrainzCatalog.cs', 'YouTubeCatalog.cs', 'YouTubePlayer.cs', 'LibraryStore.cs', 'LibraryPlayer.cs', 'Stillwave.cs') |
    ForEach-Object { Join-Path $PSScriptRoot $_ }

$pathResource = $null
try {
    if ($MusicDlPython) {
        $pathResource = [System.IO.Path]::GetTempFileName()
        [System.IO.File]::WriteAllText($pathResource, $MusicDlPython)
        $arguments += "/resource:$pathResource,Stillwave.MusicDlPythonPath"
    }
    & $compiler @arguments
    if ($LASTEXITCODE -ne 0) {
        throw 'The Stillwave build failed.'
    }
    $outputFolder = Split-Path -Parent $outputFile
    Copy-Item -LiteralPath ($webViewLibraries + $webViewLoader) -Destination $outputFolder
    $license = Join-Path $WebView2Sdk 'LICENSE.txt'
    if (Test-Path -LiteralPath $license) {
        Copy-Item -LiteralPath $license -Destination (Join-Path $outputFolder 'WebView2-LICENSE.txt')
    }
} finally {
    if ($pathResource) {
        Remove-Item -LiteralPath $pathResource
    }
}
Write-Output $outputFile
