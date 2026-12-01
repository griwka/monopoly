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
$out = Join-Path $PSScriptRoot '../dist/Alo'
New-Item -Force -ItemType Directory $out | Out-Null
$core = "$sdk/lib/net462/Microsoft.Web.WebView2.Core.dll"
$forms = "$sdk/lib/net462/Microsoft.Web.WebView2.WinForms.dll"
$assets = Get-ChildItem ../public -File | ForEach-Object { "/resource:$($_.FullName),ui.$($_.Name)" }
$trayIcons = Get-ChildItem tray-*.ico | ForEach-Object { "/resource:$($_.FullName),$($_.Name)" }
& "$env:WINDIR/Microsoft.NET/Framework64/v4.0.30319/csc.exe" /nologo /win32icon:Radio.ico /win32manifest:Radio.manifest /target:winexe /platform:x64 /codepage:65001 "/out:$out/Alo.exe" "/r:$core" "/r:$forms" /r:System.Windows.Forms.dll /r:System.Drawing.dll /resource:server-root.crt,radio.root @assets @trayIcons Radio.cs
if ($LASTEXITCODE) { throw 'Compilation failed' }
foreach ($file in @($core,$forms,"$sdk/runtimes/win-x64/native/WebView2Loader.dll")) {
    $target = Join-Path $out ([IO.Path]::GetFileName($file))
    if (!(Test-Path -LiteralPath $target) -or (Get-FileHash $file).Hash -ne (Get-FileHash $target).Hash) {
        Copy-Item -LiteralPath $file -Destination $target -Force
    }
}
Copy-Item "$sdk/LICENSE.txt","$sdk/NOTICE.txt" $out -Force
Copy-Item ../public/noise-license.txt $out -Force
Compress-Archive -Path "$out/Alo.exe",$core,$forms,"$sdk/runtimes/win-x64/native/WebView2Loader.dll","$sdk/LICENSE.txt","$sdk/NOTICE.txt","$out/noise-license.txt" -DestinationPath '../dist/Alo-Windows-x64.zip' -Force

& "$env:WINDIR/Microsoft.NET/Framework64/v4.0.30319/csc.exe" /nologo /target:winexe /platform:x64 /codepage:65001 /win32icon:Radio.ico /win32manifest:Radio.manifest /out:../dist/Alo-Setup.exe /resource:../dist/Alo-Windows-x64.zip,package /r:System.Windows.Forms.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /r:Microsoft.CSharp.dll Setup.cs
if ($LASTEXITCODE) { throw 'Installer compilation failed' }
