$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
if (!(Get-Command dotnet -ErrorAction SilentlyContinue)) { throw 'Install .NET 8 SDK first.' }
dotnet run --project .\Alo.Core.Tests\Alo.Core.Tests.csproj --configuration Release
if ($LASTEXITCODE -ne 0) { throw 'Core regression tests failed.' }
dotnet run --project .\Alo.Setup.Tests\Alo.Setup.Tests.csproj --configuration Release
if ($LASTEXITCODE -ne 0) { throw 'Installer core tests failed.' }
dotnet run --project .\Alo.Network.Tests\Alo.Network.Tests.csproj --configuration Release -- (Resolve-Path ..).Path
if ($LASTEXITCODE -ne 0) { throw "Native network tests failed." }
Write-Host 'Core and installer tests passed. Windows GUI acceptance is still required: Docs/Final-Windows-checklist.md.'

