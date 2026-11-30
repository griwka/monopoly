$ErrorActionPreference = 'Stop'
$archive = Join-Path $PSScriptRoot 'dist/Radio-Windows-x64.zip'
$version = (Get-FileHash -LiteralPath $archive).Hash.Substring(0,16)
$cache = Join-Path $env:LOCALAPPDATA 'SquadRadio/Builds'
$directory = Join-Path $cache $version
$client = Join-Path $directory 'Pereklik.exe'
if (!(Test-Path -LiteralPath $client -PathType Leaf)) {
    $stage = Join-Path $cache ([guid]::NewGuid().ToString())
    Expand-Archive -LiteralPath $archive -DestinationPath $stage
    try { [IO.Directory]::Move($stage,$directory) }
    catch [IO.IOException] {
        if (!(Test-Path -LiteralPath $client -PathType Leaf)) { throw }
    }
}
Start-Process -FilePath $client -WorkingDirectory $directory
