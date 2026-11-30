$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$cache = Join-Path $PSScriptRoot 'packages'
$sdk = Join-Path $cache 'webview2-1.0.4370.26'
if (!(Test-Path "$sdk/lib/net462/Microsoft.Web.WebView2.Core.dll")) {
    New-Item -Force -ItemType Directory $cache | Out-Null
    $zip = Join-Path $cache 'webview2.zip'
    Invoke-WebRequest 'https://api.nuget.org/v3-flatcontainer/microsoft.web.webview2/1.0.4370.26/microsoft.web.webview2.1.0.4370.26.nupkg' -OutFile $zip -UseBasicParsing
    Expand-Archive $zip $sdk -Force
}
$out = Join-Path $PSScriptRoot '../dist/Radio'
New-Item -Force -ItemType Directory $out | Out-Null
$core = "$sdk/lib/net462/Microsoft.Web.WebView2.Core.dll"
$forms = "$sdk/lib/net462/Microsoft.Web.WebView2.WinForms.dll"
$assets = Get-ChildItem ../public -File | ForEach-Object { "/resource:$($_.FullName),ui.$($_.Name)" }
& "$env:WINDIR/Microsoft.NET/Framework64/v4.0.30319/csc.exe" /nologo /target:winexe /platform:x64 /codepage:65001 "/out:$out/Radio.exe" "/r:$core" "/r:$forms" /r:System.Windows.Forms.dll /r:System.Drawing.dll /resource:server-root.crt,radio.root @assets Radio.cs
if ($LASTEXITCODE) { throw 'Compilation failed' }
Copy-Item $core,$forms,"$sdk/runtimes/win-x64/native/WebView2Loader.dll" $out -Force
Copy-Item "$sdk/LICENSE.txt","$sdk/NOTICE.txt" $out -Force
Compress-Archive -Path "$out/Radio.exe","$out/*.dll","$out/LICENSE.txt","$out/NOTICE.txt" -DestinationPath '../dist/Radio-Windows-x64.zip' -Force
