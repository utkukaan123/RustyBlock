$ErrorActionPreference = 'Stop'
$packageDir = Join-Path $PSScriptRoot '.webview2-package'
$archive = Join-Path $PSScriptRoot '.webview2-package.zip'
Invoke-WebRequest -UseBasicParsing -Uri 'https://api.nuget.org/v3-flatcontainer/microsoft.web.webview2/1.0.2903.40/microsoft.web.webview2.1.0.2903.40.nupkg' -OutFile $archive
Expand-Archive -LiteralPath $archive -DestinationPath $packageDir -Force
Copy-Item (Join-Path $packageDir 'lib\net462\Microsoft.Web.WebView2.Core.dll') $PSScriptRoot
Copy-Item (Join-Path $packageDir 'lib\net462\Microsoft.Web.WebView2.WinForms.dll') $PSScriptRoot
Copy-Item (Join-Path $packageDir 'runtimes\win-x64\native\WebView2Loader.dll') $PSScriptRoot
