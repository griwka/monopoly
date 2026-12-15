param([int]$ClientPid, [switch]$Demo, [switch]$SecondMonitor, [string]$SettingsFile)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$root = [System.Windows.Automation.AutomationElement]::RootElement
$children = [System.Windows.Automation.TreeScope]::Children
$descendants = [System.Windows.Automation.TreeScope]::Descendants

function By($property, $value) {
    return [System.Windows.Automation.PropertyCondition]::new($property, $value)
}
function Wait-Element($parent, $scope, $condition, [string]$label, [switch]$AllowOffscreen) {
    $limit = [Diagnostics.Stopwatch]::StartNew()
    while ($limit.Elapsed.TotalSeconds -lt 12) {
        $element = $parent.FindFirst($scope, $condition)
        if ($element -and $element.Current.IsEnabled -and ($AllowOffscreen -or !$element.Current.IsOffscreen)) { return $element }
        if (!(Get-Process -Id $ClientPid -ErrorAction SilentlyContinue)) { throw "Alo exited while waiting for $label" }
        Start-Sleep -Milliseconds 100
    }
    throw "UI element not found: $label"
}
function MatchName([string]$title) {
    return (By ([System.Windows.Automation.AutomationElement]::NameProperty) $title)
}
function FindName([string]$title) {
    return (Wait-Element $window $descendants (MatchName $title) $title)
}
function Click([string]$title, [switch]$AllowOffscreen) {
    $element = Wait-Element $window $descendants (MatchName $title) $title -AllowOffscreen:$AllowOffscreen
    $element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Set-Field($condition, [string]$label, [string]$value) {
    $element = Wait-Element $window $descendants $condition $label
    $element.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($value)
}

$pidCondition = By ([System.Windows.Automation.AutomationElement]::ProcessIdProperty) $ClientPid
$window = Wait-Element $root $children ([System.Windows.Automation.AndCondition]::new($pidCondition, (MatchName 'Alo'))) 'Alo window'
if ($SecondMonitor) {
    Add-Type -AssemblyName System.Windows.Forms
    $screen = [System.Windows.Forms.Screen]::FromHandle([IntPtr]$window.Current.NativeWindowHandle)
    if ([System.Windows.Forms.Screen]::AllScreens.Count -gt 1) {
        if ($screen.Primary) { throw 'Alo opened on the primary display' }
        Write-Output "PASS window is on secondary display $($screen.DeviceName)"
    }
}
if ($Demo) {
    [void](FindName 'Будь на связи.')
    Write-Output 'PASS demo content visible'
    Click 'Войти по нику'
    Click 'Настройки'
    [void](FindName 'Настройки Alo')
    [void](FindName 'Проверить микрофон')
    Click 'Отмена'
    [void](FindName '# общий')
    Write-Output 'PASS demo opens and cancels original settings dialog'
}
else {
    Set-Field (By ([System.Windows.Automation.AutomationElement]::AutomationIdProperty) 'NameInput') 'name input' 'Тест P0'
    Click 'Создать профиль по нику'
    Click 'Создать сообщество'
    $edit = By ([System.Windows.Automation.AutomationElement]::AutomationIdProperty) 'PromptInput'
    Set-Field $edit 'community name input' 'Сообщество P0'
    Click 'Продолжить'
    [void](FindName '# общий')
    Set-Field (By ([System.Windows.Automation.AutomationElement]::AutomationIdProperty) 'Composer') 'message input' 'Проверка отправки'
    Click 'Отправить'
    [void](FindName 'Проверка отправки')
    Write-Output 'PASS registered, created community and posted through UI Automation'
    if ($SettingsFile) {
        Click 'Профиль и настройки' -AllowOffscreen
        Click 'Сохранить'
        $limit = [Diagnostics.Stopwatch]::StartNew()
        while (!(Test-Path -LiteralPath $SettingsFile -PathType Leaf)) {
            if ($limit.Elapsed.TotalSeconds -ge 10) { throw 'The test settings were not saved' }
            Start-Sleep -Milliseconds 100
        }
    }
}
$window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
