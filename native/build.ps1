param([switch]$SkipTests, [switch]$OnlineInstaller)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
if ($env:OS -ne 'Windows_NT') { throw 'WinUI build requires Windows x64.' }
if (!(Get-Command dotnet -ErrorAction SilentlyContinue)) { throw 'Install .NET 8 SDK.' }
if (!$SkipTests) { & "$PSScriptRoot\test.ps1" }
$run = Join-Path $PSScriptRoot ('artifacts\build-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0,8))
$client = Join-Path $run 'client'
$setup = Join-Path $run 'setup'
New-Item -ItemType Directory -Path $client,$setup -Force | Out-Null
dotnet publish .\Alo.Client\Alo.Client.csproj /p:Configuration=Release /p:Platform=x64 /p:RuntimeIdentifier=win-x64 /p:SelfContained=true /p:WindowsAppSDKSelfContained=true "/p:PublishDir=$client/"
if ($LASTEXITCODE -ne 0) { throw 'Client publish failed.' }
if (!(Test-Path (Join-Path $client 'Alo.exe'))) { throw 'Alo.exe not found in client publish output.' }
if (!(Test-Path (Join-Path $client 'Alo.pri') -PathType Leaf)) {
    throw 'Alo.pri not found in client publish output.'
}
if (!(Test-Path (Join-Path $client 'Assets\Sounds\manifest.json'))) { throw 'Published sound assets missing.' }
Add-Type -AssemblyName System.IO.Compression.FileSystem
$payload = Join-Path $run 'client.zip'
[System.IO.Compression.ZipFile]::CreateFromDirectory($client,$payload,[System.IO.Compression.CompressionLevel]::Optimal,$false)
$archive = [System.IO.Compression.ZipFile]::OpenRead($payload)
try {
    $resourceIndex = $archive.GetEntry('Alo.pri')
    if (!$resourceIndex -or $resourceIndex.Length -eq 0) { throw 'Alo.pri missing or empty in client ZIP.' }
}
finally { $archive.Dispose() }
$hash = Join-Path $run 'client.sha256'
(Get-FileHash -Algorithm SHA256 $payload).Hash | Set-Content -Encoding ASCII $hash
dotnet publish .\Alo.Setup\Alo.Setup.csproj -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true "-p:EnableCompressionInSingleFile=$($OnlineInstaller.IsPresent)" "-p:PayloadPath=$payload" "-p:PayloadHashPath=$hash" -o $setup
if ($LASTEXITCODE -ne 0) { throw 'Setup publish failed.' }
$exe = Join-Path $setup 'Alo-Setup.exe'
if (!(Test-Path $exe)) { throw 'Setup executable missing.' }
Write-Host "Client: $client\Alo.exe"
Write-Host "Installer: $exe"
if ($OnlineInstaller) {
    $framework = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319'
    $compiler = Join-Path $framework 'csc.exe'
    if (!(Test-Path -LiteralPath $compiler -PathType Leaf)) { throw 'Windows .NET Framework compiler not found.' }
    $online = Join-Path $run 'online'
    $download = Join-Path $online 'downloads'
    New-Item -ItemType Directory -Path $download -Force | Out-Null
    $sha = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash
    $filename = 'Alo-Setup-' + $sha.ToLowerInvariant() + '.exe'
    $url = 'https://radio.scanervilok.duckdns.org/downloads/' + $filename
    $length = (Get-Item -LiteralPath $exe).Length
    $metadata = Join-Path $online 'AloPackage.cs'
    "internal static class AloPackage { internal const string Url = `"$url`"; internal const string Sha256 = `"$sha`"; internal const long Bytes = $($length)L; }" |
        Set-Content -LiteralPath $metadata -Encoding ascii
    $bootstrap = Join-Path $online 'Alo-Setup.exe'
    & $compiler /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 "/out:$bootstrap" /win32icon:Alo.Setup/Assets/app.ico "/reference:$framework/System.Net.Http.dll" .\Alo.Setup\Online\Bootstrap.cs $metadata
    if ($LASTEXITCODE -ne 0) { throw 'Online installer compilation failed.' }
    Copy-Item -LiteralPath $exe -Destination (Join-Path $download $filename)
    Write-Host "Online installer: $bootstrap"
    Write-Host "Server package: $download\$filename"
}
Write-Host 'Run the Windows checklist before shipping. Build alone is not acceptance.'
