$ErrorActionPreference = "Stop"
$address = "http://127.0.0.1:8765"
$python = (Get-Command python.exe -ErrorAction Stop).Source
function Test-Radio {
    try { return ((Invoke-WebRequest "$address/manifest.json" -UseBasicParsing -TimeoutSec 2).Content | ConvertFrom-Json).start_url -eq "/" } catch { return $false }
}
if (-not (Test-Radio)) {
    $process = Start-Process $python -ArgumentList "server.py" -WorkingDirectory $PSScriptRoot -WindowStyle Hidden -PassThru
    for ($i=0; $i -lt 30 -and -not (Test-Radio); $i++) {
        if ($process.HasExited) { throw "Could not start Radio server on port 8765." }
        Start-Sleep -Milliseconds 200
    }
}
if (-not (Test-Radio)) { throw "Server unavailable." }
$edge = @("${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe","$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe") | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if ($edge) { Start-Process $edge -ArgumentList "--app=$address" } else { Start-Process $address }
