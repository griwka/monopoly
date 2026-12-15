param([Parameter(Mandatory)][string]$Setup)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$setupPath = (Resolve-Path -LiteralPath $Setup).Path
$scope = [Guid]::NewGuid().ToString('N')
$fixture = Join-Path ([IO.Path]::GetTempPath()) "Alo-M11-Setup\$scope"
$appRoot = Join-Path $fixture app
$registry = "HKCU:\Software\Alo.Install.Tests\$scope"
$desktopLink = Join-Path $fixture 'links\desktop\Alo.lnk'
$startLink = Join-Path $fixture 'links\Alo.lnk'
$automation = [System.Windows.Automation.AutomationElement]
$descendants = [System.Windows.Automation.TreeScope]::Descendants
$children = [System.Windows.Automation.TreeScope]::Children

function Wait-Element($Search, $Tree, $Condition, $Label, $Seconds = 15) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ($clock.Elapsed.TotalSeconds -lt $Seconds) {
        $element = $Search.FindFirst($Tree, $Condition)
        if ($element -and $element.Current.IsEnabled -and !$element.Current.IsOffscreen) { return $element }
        Start-Sleep -Milliseconds 180
    }
    throw "UI element not found: $Label"
}
function ByName([string]$Name) {
    [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, $Name)
}
function FindWindow($Process) {
    $condition = [System.Windows.Automation.PropertyCondition]::new($automation::ProcessIdProperty, $Process.Id)
    Wait-Element $automation::RootElement $children $condition 'window'
}
function Click($Window, [string]$Name, $Seconds = 15) {
    $element = Wait-Element $Window $descendants (ByName $Name) $Name $Seconds
    $element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Install {
    $process = Start-Process -FilePath $setupPath -ArgumentList @('--isolated-test', $scope) -PassThru
    try {
        $window = FindWindow $process
        Click $window 'Далее →'
        Click $window 'Установить'
        Click $window 'Готово' 90
        if (!$process.WaitForExit(10000) -or $process.ExitCode -ne 0) { throw 'Setup did not close normally' }
    }
    finally { if (!$process.HasExited) { Stop-Process -Id $process.Id } }
    $entry = Get-ItemProperty -LiteralPath $registry
    if ($entry.DisplayName -ne 'Alo' -or $entry.InstallLocation -ne $appRoot) { throw 'Invalid install registration' }
    return ($entry.DisplayIcon)
}

$first = Install
$keep = Join-Path $appRoot 'user-notes.txt'
[IO.File]::WriteAllText($keep, 'keep')
$second = Install
if ($first -eq $second -or !(Test-Path -LiteralPath $first -PathType Leaf)) { throw 'Upgrade overwrote the previous release' }
$shell = New-Object -ComObject WScript.Shell
foreach ($link in @($desktopLink,$startLink)) {
    if (!(Test-Path -LiteralPath $link -PathType Leaf) -or $shell.CreateShortcut($link).TargetPath -ne $second) {
        throw 'Alo shortcut does not point at the current release'
    }
}
Write-Output 'PASS UI install, update and both Alo shortcuts'

$vaultProbe = @'
$vault = [Windows.Security.Credentials.PasswordVault,Windows.Security.Credentials,ContentType=WindowsRuntime]::new()
try { $null = $vault.Retrieve('Alo.Native.Server','session'); 'occupied' }
catch {
    $why = $_.Exception
    while ($why.InnerException) { $why = $why.InnerException }
    if ($why.HResult -eq -2147023728) { 'empty' }
    else { exit 1 }
}
'@
$encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($vaultProbe))
$availability = & powershell.exe -NoProfile -EncodedCommand $encoded
$empty = $LASTEXITCODE -eq 0 -and $availability -eq 'empty'
if ($empty) {
    $startup = Join-Path $fixture 'installed-startup.log'
    $launch = [Diagnostics.ProcessStartInfo]::new($second)
    $launch.WorkingDirectory = Split-Path -Parent $second
    $launch.UseShellExecute = $false
    $launch.EnvironmentVariables['ALO_STARTUP_LOG'] = $startup
    $client = [Diagnostics.Process]::Start($launch)
    try {
        $window = FindWindow $client
        [void](Wait-Element $window $descendants (ByName 'Создать аккаунт') 'MainWindow registration')
        if ($window.FindFirst($descendants, (ByName 'НАТИВНЫЙ UI · ДЕМО'))) { throw 'Demo data appeared in normal mode' }
        $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
        if (!$client.WaitForExit(10000) -or $client.ExitCode -ne 0) { throw 'Installed client did not close normally' }
        $trace = Get-Content -Raw -LiteralPath $startup
        if ($trace -notmatch 'Create MainWindow production' -or $trace -notmatch 'Window closed') { throw 'Normal launch path unverified' }
        Write-Output 'PASS installed regular launch and clean close with an empty working vault'
    }
    finally { if (!$client.HasExited) { Stop-Process -Id $client.Id } }
}
else { Write-Output 'SKIP normal launch against existing working credential. Scoped window checks remain available.' }

$exit = Start-Process -FilePath (Join-Path $appRoot 'Alo-Maintenance.exe') -ArgumentList @('--uninstall', $scope) -PassThru
if (!$exit.WaitForExit(15000) -or $exit.ExitCode -ne 0) { throw 'Uninstall did not start' }
$clock = [Diagnostics.Stopwatch]::StartNew()
while (!(Test-Path -LiteralPath (Join-Path $fixture 'uninstalled'))) {
    $failure = Join-Path $fixture 'uninstall-error.txt'
    if (Test-Path -LiteralPath $failure) { throw (Get-Content -Raw -LiteralPath $failure) }
    if ($clock.Elapsed.TotalSeconds -gt 45) { throw 'Uninstall did not complete' }
    Start-Sleep -Milliseconds 250
}
foreach ($target in @($first,$second,$registry,$desktopLink,$startLink,(Join-Path $appRoot 'Alo-Maintenance.exe'))) {
    if (Test-Path -LiteralPath $target) { throw "Uninstall retained an owned item: $target" }
}
if ([IO.File]::ReadAllText($keep) -ne 'keep') { throw 'Uninstall did not preserve unrelated file' }
Write-Output 'PASS uninstall removed both managed releases, shortcuts and registration. Unrelated file retained.'
