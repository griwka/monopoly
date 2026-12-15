param(
    [int]$ClientPid,
    [ValidateSet('register','register-account','restore-account','restore-bind','login','signed-out','offline-restore','current-401','register-close','hold','reject','demo-reference','cleanup','m05-owner','m05-member','m05-sounds','m05-playback','m05-media-failed','m06-files','m06-reopen','m06-forced-close','m06-revoked-picker','m06-revoked-preview','m07-voice','m08-voice','m08-peer','m09-publisher','m09-viewer','m10-setup','m10-reopen','m10-devices')]
    [string]$Step,
    [string]$ReadyFile,
    [string]$Scope,
    [string]$Screenshots,
    [switch]$AuditButtons
)
$ErrorActionPreference = 'Stop'
if ($Step -eq 'cleanup') {
    if ($Scope -cnotmatch '^[a-f0-9]{32}$') { throw 'Invalid fixture scope' }
    $base = Join-Path ([IO.Path]::GetTempPath()) "Alo-M04\$Scope"
    $lock = Join-Path $base 'scope.lock'
    if (!(Test-Path -LiteralPath $lock -PathType Leaf)) { exit 0 }
    $lease = [IO.File]::Open($lock, 'Open', 'ReadWrite', 'None')
    try {
        $vault = [Windows.Security.Credentials.PasswordVault,Windows.Security.Credentials,ContentType=WindowsRuntime]::new()
        $resource = "Alo.M04.Test.$Scope"
        $record = $null
        try { $record = $vault.Retrieve($resource, 'session') }
        catch {
            $errorCode = $_.Exception
            while ($errorCode.InnerException) { $errorCode = $errorCode.InnerException }
            if ($errorCode.HResult -ne -2147023728) { throw 'Test vault read failed' }
        }
        if ($record) {
            $record.RetrievePassword()
            $expected = $record.Password
            $current = $vault.Retrieve($resource, 'session')
            $current.RetrievePassword()
            if ($current.Password -ceq $expected) { $vault.Remove($current) }
        }
    }
    finally { $lease.Dispose() }
    exit 0
}

Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,System.Windows.Forms,System.Drawing
$automation = [System.Windows.Automation.AutomationElement]
$tree = [System.Windows.Automation.TreeScope]
$root = $automation::RootElement
function By($property, $value) { [System.Windows.Automation.PropertyCondition]::new($property, $value) }
function Wait-Element($parent, $scope, $condition, [string]$label, [switch]$AllowDisabled) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ($clock.Elapsed.TotalSeconds -lt 12) {
        try {
            $element = $parent.FindFirst($scope, $condition)
            if ($element -and !$element.Current.IsOffscreen -and ($AllowDisabled -or $element.Current.IsEnabled)) { return $element }
        } catch [System.Windows.Automation.ElementNotAvailableException] { }
        if (!(Get-Process -Id $ClientPid -ErrorAction SilentlyContinue)) { throw "Alo exited while waiting for $label" }
        Start-Sleep -Milliseconds 100
    }
    throw "UI element not found: $label"
}
function Get-Name([string]$name, [switch]$AllowDisabled) {
    Wait-Element $window $tree::Descendants (By $automation::NameProperty $name) $name -AllowDisabled:$AllowDisabled
}
function Get-Id([string]$id) {
    $condition = [System.Windows.Automation.AndCondition]::new(
        (By $automation::AutomationIdProperty $id), (By $automation::ProcessIdProperty $ClientPid))
    Wait-Element $root $tree::Descendants $condition $id
}
function Read-M05Settings {
    Get-Content -Raw -LiteralPath (Join-Path ([IO.Path]::GetTempPath()) "Alo-M04\$Scope\settings.json") |
        ConvertFrom-Json
}
function Assert-InTree([string]$name) {
    $stop = [Diagnostics.Stopwatch]::StartNew()
    while ($stop.Elapsed.TotalSeconds -lt 8) {
        $element = $window.FindFirst($tree::Descendants, (By $automation::NameProperty $name))
        if ($element) { return }
        Start-Sleep -Milliseconds 100
    }
    throw "UI element not present in the automation tree: $name"
}
function Click([string]$name) {
    (Get-Name $name).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    if ($AuditButtons) { Write-Output "CLICK $Step | $name" }
}
function Set-Field([string]$id, [string]$value) {
    $element = Get-Id $id
    $pattern = $null
    if ($element.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$pattern)) {
        try { $pattern.SetValue($value); return } catch { }
    }
    $element.SetFocus()
    Start-Sleep -Milliseconds 120
    [System.Windows.Forms.SendKeys]::SendWait('^a')
    [System.Windows.Forms.SendKeys]::SendWait($value)
}
function Verify-NoDemo {
    foreach ($name in @('Griwka','Monopoliya','artem','Mira','НАТИВНЫЙ UI · ДЕМО')) {
        $match = $window.FindFirst($tree::Descendants, (By $automation::NameProperty $name))
        if ($match -and !$match.Current.IsOffscreen) { throw 'Demo data is visible in M04' }
    }
}
function Wait-Flag([string]$suffix) {
    $stop = [Diagnostics.Stopwatch]::StartNew()
    while (!(Test-Path -LiteralPath "$ReadyFile.$suffix")) {
        if ($stop.Elapsed.TotalSeconds -gt 15) { throw "Fixture sync timeout: $suffix" }
        Start-Sleep -Milliseconds 80
    }
}
function Signal-Flag([string]$suffix) { New-Item -ItemType File -Path "$ReadyFile.$suffix" | Out-Null }
function Arm-Response([string]$route, [string]$mode) {
    [IO.File]::WriteAllText((Join-Path (Split-Path $ReadyFile) "arm-$route"), $mode)
}
function Wait-Response([string]$route) {
    $file = Join-Path (Split-Path $ReadyFile) "wait-$route"
    $stop = [Diagnostics.Stopwatch]::StartNew()
    while (!(Test-Path -LiteralPath $file)) {
        if ($stop.Elapsed.TotalSeconds -gt 6) { throw "API did not reach delayed $route response" }
        Start-Sleep -Milliseconds 40
    }
}
function Release-Response([string]$route) {
    New-Item -ItemType File -Path (Join-Path (Split-Path $ReadyFile) "release-$route") -Force | Out-Null
}
function Read-Composer {
    return (Get-Id 'Composer').GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
}
function Count-Route([string]$route) {
    return @((Get-Content -LiteralPath (Join-Path (Split-Path $ReadyFile) 'routes.log')) | Where-Object { $_ -ceq $route }).Count
}
function Alert-Volume {
    $stop = [Diagnostics.Stopwatch]::StartNew()
    while ($stop.Elapsed.TotalSeconds -lt 6) {
        foreach ($element in $root.FindAll($tree::Descendants, (By $automation::ProcessIdProperty $ClientPid))) {
            $range = $null
            if ($element.Current.IsEnabled -and !$element.Current.IsOffscreen -and
                $element.TryGetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern, [ref]$range)) {
                if ($range.Current.Maximum -eq 100 -and !$range.Current.IsReadOnly) { return $range }
            }
        }
        Start-Sleep -Milliseconds 120
    }
    throw 'Writable alert volume range did not appear'
}
function Read-SoundTrace {
    $path = "$ReadyFile.trace"
    if (Test-Path -LiteralPath $path) { Get-Content -LiteralPath $path }
}
function Wait-Sound([string]$id, [switch]$ExpectFailure) {
    $stop = [Diagnostics.Stopwatch]::StartNew()
    $file = "$id.wav"
    while ($stop.Elapsed.TotalSeconds -lt 9) {
        $trace = @(Read-SoundTrace)
        $played = $trace -contains "Play|$file|0.20|"
        if ($ExpectFailure) {
            $failed = @($trace | Where-Object { $_ -like "MediaFailed|$file|0.20|*" })
            if ($played -and $failed.Count -gt 0) { return }
        } elseif ($played -and $trace -contains "MediaOpened|$file|0.20|" -and
                  $trace -contains "PlaybackState|$file|0.20|Playing") {
            Start-Sleep -Milliseconds 600
            Write-Output "PASS $file source, Play, MediaOpened and Playing at 20%"
            return
        }
        Start-Sleep -Milliseconds 35
    }
    throw "MediaPlayer did not reach expected state: $file"
}
function Assert-SoundCount([int]$expected, [string]$reason, [int]$waitMs = 0) {
    if ($waitMs -gt 0) { Start-Sleep -Milliseconds $waitMs }
    $plays = @(Read-SoundTrace | Where-Object { $_ -like 'Play|*' })
    if ($plays.Count -ne $expected) { throw "Expected $expected calls to MediaPlayer.Play ($reason), got $($plays.Count)" }
    Write-Output "PASS no extra Play calls: $reason"
}
function Set-SoundPreferences([int]$value, [bool]$messageOut) {
    Click 'Настройки'
    Settings-Tab 'Звуки событий'
    $volume = Alert-Volume
    $volume.SetValue($value)
    $condition = [System.Windows.Automation.AndCondition]::new(
        (By $automation::NameProperty 'Отправленное сообщение: звук события'), (By $automation::ProcessIdProperty $ClientPid))
    $control = Wait-Element $root $tree::Descendants $condition 'message-out setting'
    $toggle = $control.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    if (($toggle.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::On) -ne $messageOut) { $toggle.Toggle() }
    Click 'Сохранить'
    Wait-Gone 'Сохранить'
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ($clock.Elapsed.TotalSeconds -lt 4) {
        $settings = $null
        try { $settings = Read-M05Settings } catch [System.Management.Automation.ItemNotFoundException] { }
        if ($settings -and $settings.EventVolume -eq $value -and $settings.Sounds.'message-out' -eq $messageOut) { return }
        Start-Sleep -Milliseconds 100
    }
    throw "Test sound preferences did not persist at volume $value"
}
function Verify-SoundAccount {
    Click 'Мой профиль'
    $before = Count-Route 'spaces'
    Click 'Проверить сеанс'
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ((Count-Route 'spaces') -le $before) {
        if ($clock.Elapsed.TotalSeconds -gt 5) { throw 'Account refresh was not sent' }
        Start-Sleep -Milliseconds 70
    }
    Start-Sleep -Milliseconds 350
    Click 'К сообществам'
    [void](Get-Name '# общий')
}
function Open-SoundFixture {
    Set-Field 'AuthName' 'm05f-audio-fixture'
    Set-Field 'AuthPassword' 'fixture-pass-2026'
    Click 'Войти по паролю'
    Click 'T53 Audio'
    [void](Get-Name '# общий')
    Assert-InTree 't53-history'
}
function Send-SoundMessage([string]$message) {
    Set-Field 'Composer' $message
    Click 'Отправить'
    Assert-InTree $message
}
function Set-DialogText([string]$value) {
    $stop = [Diagnostics.Stopwatch]::StartNew()
    $condition = By $automation::ControlTypeProperty ([System.Windows.Automation.ControlType]::Edit)
    while ($stop.Elapsed.TotalSeconds -lt 12) {
        $edit = $window.FindAll($tree::Descendants, $condition) | Where-Object {
            $_.Current.IsEnabled -and !$_.Current.IsOffscreen -and
                $_.Current.Name -ne 'Фильтр по имени' -and
                $_.Current.AutomationId -notin @('Composer','AuthName','SearchInput')
        } | Select-Object -First 1
        if ($edit) {
            $edit.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($value)
            return
        }
        Start-Sleep -Milliseconds 100
    }
    throw 'Modal text field did not appear'
}
function Wait-Gone([string]$name) {
    $stop = [Diagnostics.Stopwatch]::StartNew()
    $condition = By $automation::NameProperty $name
    while ($stop.Elapsed.TotalSeconds -lt 12) {
        $element = $window.FindFirst($tree::Descendants, $condition)
        if (!$element -or $element.Current.IsOffscreen) { return }
        Start-Sleep -Milliseconds 100
    }
    throw "UI element still visible: $name"
}
function Must-BeDisabled([string]$name) {
    if ((Get-Name $name -AllowDisabled).Current.IsEnabled) { throw "Expected disabled: $name" }
}
function Capture([string]$name) {
    if (!$Screenshots) { return }
    if ($Step -in @('m08-voice','m09-publisher','m09-viewer','m10-setup','m10-reopen')) { Start-Sleep -Milliseconds 180 }
    if ($Step -in @('m09-publisher','m09-viewer')) { [void][M04NativeWindow]::SetForegroundWindow($handle) }
    if ($Step -in @('m08-voice','m09-publisher','m09-viewer','m10-setup','m10-reopen') -and [M04NativeWindow]::GetForegroundWindow() -eq $handle) {
        $visible = New-Object M04NativeWindow+Bounds
        if ([M04NativeWindow]::DwmGetWindowAttribute($handle, 9, [ref]$visible, 16) -eq 0) {
            $shot = [Drawing.Bitmap]::new($visible.Right - $visible.Left, $visible.Bottom - $visible.Top)
            $canvas = [Drawing.Graphics]::FromImage($shot)
            try {
                $canvas.CopyFromScreen($visible.Left, $visible.Top, 0, 0, $shot.Size)
                $shot.Save((Join-Path $Screenshots "$name.png"), [Drawing.Imaging.ImageFormat]::Png)
                return
            }
            finally { $canvas.Dispose(); $shot.Dispose() }
        }
    }
    $rect = New-Object M04NativeWindow+Bounds
    if (![M04NativeWindow]::GetWindowRect([IntPtr]$window.Current.NativeWindowHandle, [ref]$rect)) { throw "Window bounds unavailable" }
    $bitmap = [Drawing.Bitmap]::new($rect.Right - $rect.Left, $rect.Bottom - $rect.Top)
    $surface = [Drawing.Graphics]::FromImage($bitmap)
    try {
        $dc = $surface.GetHdc()
        try {
            if (![M04NativeWindow]::PrintWindow([IntPtr]$window.Current.NativeWindowHandle, $dc, 2)) {
                Write-Output 'Screenshot capture unavailable'
                return
            }
        }
        finally { $surface.ReleaseHdc($dc) }
        $bitmap.Save((Join-Path $Screenshots "$name.png"), [Drawing.Imaging.ImageFormat]::Png)
    }
    finally { $surface.Dispose(); $bitmap.Dispose() }
}

Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class M04NativeWindow {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out Bounds bounds, int size);
    [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr window, int x, int y, int width, int height, bool repaint);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    public struct Bounds { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr window, out Bounds bounds);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
}
"@
$title = if ($Step -eq 'reject') { 'Alo — ошибка запуска' } else { 'Alo' }
$process = By $automation::ProcessIdProperty $ClientPid
$window = Wait-Element $root $tree::Children ([System.Windows.Automation.AndCondition]::new($process, (By $automation::NameProperty $title))) $title
$handle = [IntPtr]$window.Current.NativeWindowHandle
$second = [Windows.Forms.Screen]::AllScreens | Where-Object { !$_.Primary } | Select-Object -First 1
if ($second) {
    $area = $second.WorkingArea
    $bounds = $window.Current.BoundingRectangle
    [void][M04NativeWindow]::MoveWindow($handle, $area.X, $area.Y,
        [Math]::Min([int]$bounds.Width,$area.Width),[Math]::Min([int]$bounds.Height,$area.Height), $true)
}
[void][M04NativeWindow]::SetForegroundWindow($handle)
function Click-Relative([double]$x, [double]$y) {
    $r = New-Object M04NativeWindow+Bounds
    if (![M04NativeWindow]::GetWindowRect($handle, [ref]$r)) { throw 'Fixture window bounds unavailable' }
    [void][M04NativeWindow]::SetCursorPos([int]($r.Left + ($r.Right - $r.Left) * $x),
        [int]($r.Top + ($r.Bottom - $r.Top) * $y))
    [M04NativeWindow]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero)
    [M04NativeWindow]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero)
}
if ($Step -eq 'reject') {
    $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
    Write-Output 'PASS invalid or occupied M04 scope rejected'
    exit 0
}
if ($AuditButtons) { . (Join-Path $PSScriptRoot 'audit_m05_buttons.ps1') }
if ($Step -like 'm06-*') {
    . (Join-Path $PSScriptRoot 'drive_m06_files.ps1')
    switch ($Step) {
        'm06-files' { Invoke-M06Files }
        'm06-reopen' { Open-M06Window; Assert-InTree 'picture.png'; Write-Output 'PASS file history is present after reopening' }
        'm06-forced-close' {
            Open-M06Window
            Assert-InTree 'picture.png'
            Arm-Response 'download' 'delay'
            Click-M06Card 'picture.png' 'Скачать файл'
            Complete-M06Picker (Join-Path (Split-Path $ReadyFile) 'crash-fixture')
            Wait-Response 'download'
            Stop-Process -Id $ClientPid -Force
            Write-Output 'PASS forced termination of the fixture process during file receive'
            exit 0
        }
        'm06-revoked-picker' {
            Open-M06Window
            Click 'Прикрепить файл'
            [void](Find-M06Picker)
            Signal-Flag 'picker-open'
            Wait-Flag 'motion-complete'
            Start-Sleep -Milliseconds 2500
            Complete-M06Picker (Join-Path (Split-Path $ReadyFile) 'input\picture.png')
            [void](Get-Id 'AuthName')
            Write-Output 'PASS stale picker result ignored after test account revocation'
        }
        'm06-revoked-preview' {
            Open-M06Window
            Assert-InTree 'picture.png'
            Arm-Response 'download' 'delay'
            Click-M06Card 'picture.png' 'Предпросмотр'
            Wait-Response 'download'
            Signal-Flag 'preview-open'
            Wait-Flag 'motion-complete'
            [void](Get-Id 'AuthName')
            Release-Response 'download'
            Start-Sleep -Milliseconds 450
            $preview = $window.FindFirst($tree::Descendants, (By $automation::NameProperty 'Готово'))
            if ($preview -and !$preview.Current.IsOffscreen) { throw 'Preview survived account revocation' }
            Write-Output 'PASS revoked preview did not open for old account'
        }
    }
}
function Select-StreamSource([string]$name) {
    $item = Get-Name $name
    $selection = $null
    while ($item -and !$item.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$selection)) {
        $item = [System.Windows.Automation.TreeWalker]::RawViewWalker.GetParent($item)
    }
    if (!$selection) { throw "Could not select fixture source: $name" }
    $selection.Select()
}
function Pick-SettingsChoice($element, [string]$name) {
    $element.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $scope = [System.Windows.Automation.AndCondition]::new([System.Windows.Automation.Condition[]]@(
        (By $automation::NameProperty $name), (By $automation::ProcessIdProperty $ClientPid),
        (By $automation::ControlTypeProperty ([System.Windows.Automation.ControlType]::ListItem))))
    $choice = Wait-Element $root $tree::Descendants $scope $name
    $choice.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    try { $element.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Collapse() } catch { }
}
function Settings-Tab([string]$name) {
    $section = Wait-Element (Get-Id 'PageSelector') $tree::Descendants (By $automation::NameProperty $name) $name
    $section.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
}
function Get-FixtureControl([string]$name, [bool]$automationId = $false) {
    $property = if ($automationId) { $automation::AutomationIdProperty } else { $automation::NameProperty }
    $limit = [Diagnostics.Stopwatch]::StartNew()
    while ($limit.Elapsed.TotalSeconds -lt 6) {
        $element = $window.FindFirst($tree::Descendants, (By $property $name))
        if ($element -and $element.Current.IsEnabled) { return $element }
        Start-Sleep -Milliseconds 70
    }
    throw "Settings fixture element unavailable: $name"
}
function M10-Range([string]$id) {
    return (Get-FixtureControl $id $true).GetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern)
}
function M10-Toggle([string]$id) {
    (Get-FixtureControl $id $true).GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
}
function M10-Login {
    Set-Field 'AuthName' 'm10-ui-owner'
    Set-Field 'AuthPassword' 'fixture-pass-2026'
    Click 'Войти по паролю'
    Click 'Студия Alo'
}
switch ($Step) {
    'm10-devices' {
        M10-Login
        Click 'Настройки'
        Click 'Проверить микрофон'
        $inputFailed = $false
        $stop = [Diagnostics.Stopwatch]::StartNew()
        while ($stop.Elapsed.TotalSeconds -lt 12) {
            $inputOK = $window.FindFirst($tree::Descendants, (By $automation::NameProperty 'Запись воспроизведена.'))
            if ($inputOK) { Write-Output 'PASS M10 real default microphone test completed'; break }
            $errorHint = $window.FindAll($tree::Descendants, (By $automation::ControlTypeProperty ([System.Windows.Automation.ControlType]::Text))) |
                Where-Object { $_.Current.Name -like 'Проверка не удалась*' -or $_.Current.Name -like 'Устройство недоступно*' -or $_.Current.Name -like 'Сигнала нет*' } |
                Select-Object -First 1
            if ($errorHint) { $inputFailed=$true; Write-Output 'BLOCKED M10 default microphone unavailable'; break }
            Start-Sleep -Milliseconds 125
        }
        if (!$inputOK -and !$inputFailed) { throw 'Default input test did not settle' }
        $output = Get-FixtureControl 'Проверить звук'
        $output.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        $stop.Restart()
        $outputFailed = $false
        while ($stop.Elapsed.TotalSeconds -lt 7) {
            $outputOK = $window.FindFirst($tree::Descendants, (By $automation::NameProperty 'Проверочный сигнал отправлен на выбранный выход.'))
            if ($outputOK) { Write-Output 'PASS M10 real default playback test completed'; break }
            $errorHint = $window.FindAll($tree::Descendants, (By $automation::ControlTypeProperty ([System.Windows.Automation.ControlType]::Text))) |
                Where-Object { $_.Current.Name -like 'Проверка не удалась*' -or $_.Current.Name -like 'Устройство недоступно*' -or $_.Current.Name -like 'Сигнала нет*' } |
                Select-Object -First 1
            if ($errorHint -and !$inputFailed) { $outputFailed=$true; Write-Output 'BLOCKED M10 default playback unavailable'; break }
            Start-Sleep -Milliseconds 125
        }
        if (!$outputOK -and !$outputFailed) { throw 'Default playback test did not settle' }
        Click 'Отмена'
        Wait-Gone 'Настройки Alo'
    }
    'm10-setup' {
        M10-Login
        Click 'Настройки'
        [void](Get-Id 'MicDevice')
        [void](Get-Id 'OutputDevice')
        Capture '01-voice-settings'
        Settings-Tab 'Звуки событий'
        $basic = M10-Range 'EventLevel'
        if ($basic.Current.Value -ne 20) { throw 'New settings volume not 20%' }
        M10-Toggle 'Dnd'
        (Get-FixtureControl 'Входящий звонок: звук события').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
        foreach ($sound in (Get-Content -Raw -LiteralPath "$ReadyFile.manifest" | ConvertFrom-Json).sounds) {
            $button = Get-FixtureControl ('Прослушать: ' + $sound.name)
            $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
            $clock = [Diagnostics.Stopwatch]::StartNew()
            $line = "MediaOpened|$($sound.id).wav|0.20|"
            while (@(Read-SoundTrace) -notcontains $line) {
                if ($clock.Elapsed.TotalSeconds -gt 3) { throw "Media did not open: $($sound.id)" }
                Start-Sleep -Milliseconds 25
            }
        }
        $basic.SetValue(37)
        Settings-Tab 'Оформление'
        Set-Field 'AccentInput' '#F6A0AC'
        Pick-SettingsChoice (Get-Id 'ThemePicker') 'Rosewood'
        M10-Toggle 'MotionSwitch'
        Capture '02-appearance'
        Settings-Tab 'Трансляция'
        Pick-SettingsChoice (Get-Id 'ResolutionPicker') '1440p'
        Pick-SettingsChoice (Get-Id 'FpsPicker') '60'
        Pick-SettingsChoice (Get-Id 'BitratePicker') '32'
        Click 'Сохранить'
        Wait-Gone 'Сохранить'
        Signal-Flag 'dnd-ready'
        [void](Get-Name 'Входящий звонок')
        Assert-SoundCount 28 'DND keeps incoming call visual while suppressing automatic sounds' 300
        Signal-Flag 'ring-shown'
        Wait-Flag 'ring-ended'
        Wait-Gone 'Входящий звонок'

        Click 'Настройки'
        Settings-Tab 'Звуки событий'
        if ((M10-Range 'EventLevel').Current.Value -ne 37) { throw 'Saved volume was not restored' }
        (M10-Range 'EventLevel').SetValue(4)
        Click 'Отмена'
        Wait-Gone 'Сохранить'
    }
    'm10-reopen' {
        M10-Login
        Click 'Настройки'
        Settings-Tab 'Звуки событий'
        if ((M10-Range 'EventLevel').Current.Value -ne 37) { throw 'Cancel or app restart changed volume' }
        Click 'Отмена'
        Wait-Gone 'Настройки Alo'
        Start-Sleep -Milliseconds 250
        Click 'Мой профиль'
        Click 'Редактировать профиль'
        Start-Sleep -Milliseconds 200
        Set-Field 'AloProfileNameInput' 'Алиса Alo'
        Set-Field 'AloProfileBioInput' 'Тест профиля Alo'
        Pick-SettingsChoice (Get-FixtureControl 'Статус') 'Не беспокоить'
        (Get-FixtureControl 'Приватный профиль').GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
        Pick-SettingsChoice (Get-FixtureControl 'Аватар') 'artist'
        Pick-SettingsChoice (Get-FixtureControl 'Рамка') 'halo'
        Pick-SettingsChoice (Get-FixtureControl 'Баннер · локально') 'ember-orbit'
        Pick-SettingsChoice (Get-FixtureControl 'Эффект · локально') 'orbit'
        Click 'Сохранить профиль'
        [void](Get-Name 'Алиса Alo')
        [void](Get-Name 'Тест профиля Alo')
        Capture '03-profile'
        Write-Output 'PASS M10 settings restart and cancel, confirmed profile and local decoration'
    }
    'm09-viewer' {
        Set-Field 'AuthName' 'm09-ui-peer'
        Set-Field 'AuthPassword' 'fixture-pass-2026'
        Click 'Войти по паролю'
        Click 'Студия Alo'
        Click 'Голосовой канал Игровая'
        [void](Get-Name 'Выключить микрофон')
        Signal-Flag 'viewer-joined'
        $publishing = [Diagnostics.Stopwatch]::StartNew()
        while (!(Test-Path -LiteralPath "$ReadyFile.window-live")) {
            if ($publishing.Elapsed.TotalSeconds -gt 40) { throw 'Publisher did not prepare WGC window' }
            Start-Sleep -Milliseconds 100
        }
        Click 'Алиса M09, Показывает экран'
        Click 'Смотреть трансляцию'
        [void](Get-Name 'Громкость трансляции, %')
        if ($env:ALO_M09P_UI_RATE -and !$env:ALO_M09P_LEGACY_EXE) {
            $timer = [Diagnostics.Stopwatch]::StartNew()
            do {
                Start-Sleep -Milliseconds 140
                $stats = (Get-Id 'OnlineViewerStats').Current.Name
            } while ($stats -notmatch 'Показ кадров ([0-9.,]+) FPS' -and $timer.Elapsed.TotalSeconds -lt 7)
            if ($stats -notmatch 'Показ кадров ([0-9.,]+) FPS' -or [double]($Matches[1] -replace ',', '.') -le 0) {
                throw "No measured viewer FPS: $stats"
            }
            Write-Output "M09P viewer statistics: $stats"
            Start-Sleep -Milliseconds 2250
            Write-Output ("M09P steady viewer statistics: " + (Get-Id 'OnlineViewerStats').Current.Name)
        }
        Capture '03-stream-viewer' 
        Click 'Свернуть плеер'
        [void](Get-Name 'Развернуть плеер')
        Click 'Полный экран'
        [void](Get-Name 'Свернуть плеер')
        Click 'Полный экран'
        Click 'Закрыть просмотр'
        Wait-Gone 'Закрыть просмотр'
        [void](Get-Name 'Выключить микрофон')
        Signal-Flag 'viewer-closed'
        Write-Output 'PASS M09 real window viewed, mini/fullscreen and close preserve voice'
    }
    'm09-publisher' {
        Set-Field 'AuthName' 'm09-ui-owner'
        Set-Field 'AuthPassword' 'fixture-pass-2026'
        Click 'Войти по паролю'
        Click 'Студия Alo'
        Click 'Голосовой канал Игровая'
          [void](Get-Name 'Максим M09, В канале')
        Click 'Показать экран'
        [void](Get-Name 'Монитор 1')
        Select-StreamSource 'Монитор 2'
        Click 'Предпросмотр'
        [void](Get-Name 'Предпросмотр готов')
        Write-Output 'PASS M09 real monitor preview'
        Click 'Отмена'
        Wait-Gone 'Предпросмотр'

        Click 'Показать экран'
        $filter = Get-Name 'Окна'
        $select = $null
        if ($filter.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$select)) {
            $select.Select()
        } else {
            $filter.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        }
          $sourceName = if ($env:ALO_M09P_GAME_TITLE) { $env:ALO_M09P_GAME_TITLE } else { 'Alo M09 Capture Source' }
          Select-StreamSource $sourceName
        Click 'Предпросмотр'
        [void](Get-Name 'Предпросмотр готов')
        Click 'Начать показ'
        [void](Get-Name 'Остановить показ')
        [void](Get-Name 'Предпросмотр трансляции')
          if ($env:ALO_M09P_UI_RATE) {
              $codec = if ($env:ALO_M09P_SOFTWARE -or $env:ALO_M09P_LEGACY_EXE) { 'VP8' } else { 'H.264' }
              $clock = [Diagnostics.Stopwatch]::StartNew()
              $observed = $null
              while ($clock.Elapsed.TotalSeconds -lt 7) {
                  $current = (Get-Id 'OnlineShareMetrics').Current.Name
                  if ($current -match "([0-9.,]+) FPS · $codec ([0-9.,]+) Мбит/с") {
                      $observed = $current
                      if ([double]($Matches[1] -replace ',', '.') -gt 0) { break }
                  }
                  Start-Sleep -Milliseconds 150
              }
              if (!$observed) { throw "Expected $codec from the window. Last statistics: $current" }
              if ($env:ALO_M09P_LEGACY_EXE -and $observed -notmatch 'для совместимости') {
                  throw 'Automatic legacy fallback was not reported'
              }
              Write-Output "M09P window statistics: $observed"
          }
        Capture '02-stream-publisher'
        Signal-Flag 'window-live'
          if ($env:ALO_M09P_GAME_TITLE) { Wait-Flag 'game-measured' }
        Wait-Flag 'viewer-closed'
        Click 'Остановить показ'
        Wait-Gone 'Остановить показ'
        [void](Get-Name 'Выключить микрофон')
        Click 'Показать экран'
        Select-StreamSource 'Монитор 2'
        Click 'Предпросмотр'
        [void](Get-Name 'Предпросмотр готов')
        Write-Output 'PASS M09 two monitors listed, secondary monitor preview, fixture window preview and real publish/stop'
    }
    'm08-peer' {
        Set-Field 'AuthName' 'm08-ui-peer'
        Set-Field 'AuthPassword' 'fixture-pass-2026'
        Click 'Войти по паролю'
        Click 'Студия Alo'
        Click 'Голосовой канал Игровая'
        [void](Get-Name 'Выключить микрофон')
        Signal-Flag 'peer-joined'
        $roomTest = [Diagnostics.Stopwatch]::StartNew()
        while (!(Test-Path -LiteralPath "$ReadyFile.peer-leave")) {
            if ($roomTest.Elapsed.TotalSeconds -gt 40) { throw 'Owner voice checks timed out' }
            Start-Sleep -Milliseconds 100
        }
        Click 'Покинуть голосовой канал'
        Wait-Gone 'Покинуть голосовой канал'
        Signal-Flag 'peer-left'
    }
    'm08-voice' {
        Set-Field 'AuthName' 'm08-ui-owner'
        Set-Field 'AuthPassword' 'fixture-pass-2026'
        Click 'Войти по паролю'
        Click 'Студия Alo'
        Click 'Голосовой канал Игровая'
        [void](Get-Name 'Максим M08, В канале')
        Capture '01-voice-room'
        Click 'Максим M08, В канале'
        $level = (Get-Name 'Громкость участника, %').GetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern)
        if ($level.Current.Maximum -ne 100 -or $level.Current.Value -ne 100) { throw 'Unexpected peer volume control' }
        $level.SetValue(35)
        Capture '02-peer-volume'
        Click 'Применить громкость'
        Wait-Gone 'Применить громкость'
        Click 'Максим M08, В канале'
        $saved = (Get-Name 'Громкость участника, %').GetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern)
        if ($saved.Current.Value -ne 35) { throw 'Applied peer volume not reflected by the roster' }
        Click 'Применить громкость'
        Wait-Gone 'Применить громкость'
        Click '# общий'
        Click 'Выключить микрофон'
        [void](Get-Name 'Включить микрофон')
        Click 'Выключить звук'
        [void](Get-Name 'Включить звук')
        [void](Get-Name 'Включить микрофон')
        Click 'Покинуть голосовой канал'
        Wait-Gone 'Покинуть голосовой канал'
        Signal-Flag 'owner-left'
        Click 'Открыть карточку звонка'
        [void](Get-Name 'Отклонить звонок')
        Capture '03-incoming-call'
        Click 'Отклонить звонок'
        Wait-Gone 'Отклонить звонок'
        Signal-Flag 'declined'
        Wait-Flag 'second-ring'
        Click 'Принять звонок'
        [void](Get-Name 'Завершить звонок')
        Signal-Flag 'answered'
        Wait-Flag 'answer-verified'
        Click 'Завершить звонок'
        Wait-Gone 'Завершить звонок'
        Signal-Flag 'ended'
        Verify-NoDemo
        Write-Output 'PASS M08 roster, volume, text navigation, independent controls and real call actions'
    }
    'm07-voice' {
        Set-Field 'AuthName' 'm07-ui-fixture'
        Set-Field 'AuthPassword' 'fixture-pass-2026'
        Click 'Войти по паролю'
        Click 'M07 UI Voice'
        Click 'Голосовой канал Игровая'
        Click 'Выключить микрофон'
        [void](Get-Name 'Включить микрофон')
        Click 'Выключить звук'
        [void](Get-Name 'Включить звук')
        [void](Get-Name 'Включить микрофон')
        Click 'Покинуть голосовой канал'
        Wait-Gone 'Покинуть голосовой канал'
        Click 'Голосовой канал Игровая'
        [void](Get-Name 'Покинуть голосовой канал')
        Verify-NoDemo
        Write-Output 'PASS M07 unified join, independent controls, leave and rejoin via UI'
    }
    'm05-playback' {
        Open-SoundFixture
        Assert-SoundCount 0 'historical channel message, unread DM and old friend request' 2200
        Send-SoundMessage 't53-outgoing'
        Wait-Sound 'message-out'
        Click 'Поставить сердце'
        Wait-Sound 'reaction'
        Signal-Flag 'incoming'
        Wait-Flag 'incoming-ready'
        Assert-InTree 't53-live-message'
        Wait-Sound 'message-in'
        Signal-Flag 'direct'
        Wait-Flag 'direct-ready'
        Wait-Sound 'dm'
        Signal-Flag 'friend'
        Wait-Flag 'friend-ready'
        Wait-Sound 'friend-request'
        Assert-SoundCount 5 'unchanged poll results' 2350
        Set-SoundPreferences 0 $true
        Send-SoundMessage 't53-zero-volume'
        Assert-SoundCount 5 'volume zero' 350
        Set-SoundPreferences 20 $false
        Send-SoundMessage 't53-out-disabled'
        Assert-SoundCount 5 'individual message-out disabled' 350
        Set-SoundPreferences 20 $true
        Signal-Flag 'quiet'
        Wait-Flag 'quiet-ready'
        Verify-SoundAccount
        Send-SoundMessage 't53-dnd-outgoing'
        Signal-Flag 'quiet-in'
        Wait-Flag 'quiet-in-ready'
        Assert-InTree 't53-dnd-incoming'
        Assert-SoundCount 5 'Do Not Disturb, outgoing and incoming' 2350
        Signal-Flag 'unquiet'
        Wait-Flag 'unquiet-ready'
        Verify-SoundAccount
        Assert-SoundCount 5 'no suppressed history replay after leaving Do Not Disturb' 2200
        Send-SoundMessage 't53-normal-again'
        Assert-SoundCount 6 'normal sound restored'
        Signal-Flag 'disconnect'
        Wait-Flag 'disconnect-ready'
        Wait-Sound 'connection-lost'
        Signal-Flag 'reconnect'
        Wait-Flag 'reconnect-ready'
        Wait-Sound 'reconnected'
    }
    'm05-media-failed' {
        Open-SoundFixture
        Click 'Поставить сердце'
        Wait-Sound 'reaction' -ExpectFailure
        Send-SoundMessage 't53-after-invalid-wave'
        Wait-Sound 'message-out'
        Write-Output 'PASS invalid fixture WAV raised MediaFailed and next original WAV played'
    }
    'm05-owner' {
        Set-Field 'AuthNickname' 'M05 UI Owner'
        Set-Field 'AuthName' ('m05-owner-' + $Scope.Substring(0,8))
        Set-Field 'AuthPassword' 'fixture-pass-2026'
        Click 'Создать аккаунт'
        [void](Get-Name 'У вас пока нет сообществ')
        Must-BeDisabled 'Отправить'
        [void](Get-Name 'Вступить по коду')
        Verify-NoDemo
        Capture 'empty-account'
        Click 'Друзья'
        [void](Get-Name 'В этом списке пока нет контактов')
        Write-Output 'PASS T36 empty account, empty friends and disabled send'
        Click 'Создать сообщество'
        Set-DialogText 'M05 UI Camp'
        Click 'Подтвердить'
        [void](Get-Name 'Владелец сообщества')
        [void](Get-Name 'Настройки сообщества')
        Verify-NoDemo
        Capture 'owner-community'
        Write-Output 'PASS T48 visible native shell, real community and no demo data'
        Signal-Flag 'opened'
        Wait-Flag 'peer'
        Click '# общий'
        Set-Field 'Composer' 'M05 original'
        Click 'Отправить'
        [void](Get-Name 'M05 original')
        Click 'Ответить'
        Set-Field 'Composer' 'M05 reply'
        Click 'Отправить'
        [void](Get-Name '↳ M05 original')
        Click 'Поставить сердце'
        [void](Get-Name 'Сердце, 1')
        Capture 'reply-reaction'
        Write-Output 'PASS UI channel send, reply and reaction'
        if ($AuditButtons) { Audit-ReplyAndDelete }
        Signal-Flag 'indicators'
        Wait-Flag 'indicator-ready'
        [void](Get-Name 'M05 UI Peer печатает…')
        Assert-InTree ':stickers/unknown:'
        Assert-InTree 'fixture.txt'
        Assert-InTree '3 байт'
        [void](Get-Name 'Прикрепить файл')
        Must-BeDisabled 'Позвонить или открыть голосовой канал'
        Must-BeDisabled '◖  Игровая'
        Write-Output 'PASS T46 file metadata rendered, attachment available, remaining deferred controls disabled'
        Set-Field 'Composer' 'fixture draft'
        Click 'Эмодзи'
        Click 'happy'
        Assert-InTree 'Сообщение: happy'
        if ((Get-Id 'Composer').GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value -ne 'fixture draft') { throw 'Emoji cleared text draft' }
        Click 'Эмодзи'
        Click 'Стикеры Alo'
        Click 'gg'
        Assert-InTree 'Сообщение: gg'
        Write-Output 'PASS T43 emoji/sticker, unknown marker as text and draft retained'
        Click 'Друзья'
        [void](Get-Name 'M05 UI Peer')
        Capture 'friends'
        Click 'Принять'
        [void](Get-Name 'Написать')
        Signal-Flag 'accepted'
        Wait-Flag 'direct'
        [void](Get-Name 'Личные сообщения · 1')
        Capture 'unread'
        Click 'Написать'
        [void](Get-Name 'M05 direct fixture')
        [void](Get-Name 'Личные сообщения')
        Capture 'direct'
        Write-Output 'PASS T45 unread aggregate remains until UI opens DM'
        if ($AuditButtons) { Audit-DirectControls }
        $typingBeforeDm = Count-Route 'typing'
        (Get-Id 'Composer').SetFocus()
        Set-Field 'Composer' 'dm-no-typing'
        Start-Sleep -Milliseconds 350
        if ((Count-Route 'typing') -ne $typingBeforeDm) { throw 'DM issued typing' }
        Click 'Мой профиль'
        [void](Get-Name 'Проверить сеанс')
        [void](Get-Name 'Настроить вход по паролю' -AllowDisabled)
        [void](Get-Name 'Выйти из сеанса' -AllowDisabled)
        Click 'К сообществам'
        [void](Get-Name 'M05 direct fixture')
        Write-Output 'PASS M05-AUTH-7 real account controls reachable and shell restored'
        Click 'Друзья'
        Click 'Удалить из друзей'
        Click 'Удалить'
        Wait-Gone 'Удалить из друзей'
        [void](Get-Name 'Отправить заявку')
        Write-Output 'PASS T44 pending/accepted/removed duplicate-name contact'
        if ($AuditButtons) { Audit-OwnerContacts }
        Click 'M05 UI Camp'
        [void](Get-Name '# общий')
        Click '＋ Добавить канал'
        Set-DialogText 'M05 Search'
        Click 'Сохранить'
        [void](Get-Name '# M05 Search')
        Click '# M05 Search'
        $typingBeforeRoom = Count-Route 'typing'
        (Get-Id 'Composer').SetFocus()
        Set-Field 'Composer' 'pulse'
        Set-Field 'Composer' 'pulse more'
        Set-Field 'Composer' 'pulse more text'
        Start-Sleep -Milliseconds 480
        if ((Count-Route 'typing') -ne ($typingBeforeRoom + 1)) { throw 'Channel typing was missing or duplicated' }
        Click '# общий'
        Start-Sleep -Milliseconds 300
        if ((Count-Route 'typing') -ne ($typingBeforeRoom + 1)) { throw 'Navigation emitted typing' }
        Write-Output 'PASS T41 typing visible, throttled and scoped, none in DM or on navigation'
        Set-Field 'Composer' 'late-room-A'
        Arm-Response 'send' 'delay'
        Click 'Отправить'
        Wait-Response 'send'
        Click '# M05 Search'
        Set-Field 'Composer' 'draft-room-B'
        Release-Response 'send'
        Start-Sleep -Milliseconds 600
        if ((Read-Composer) -ne 'draft-room-B') { throw 'Delayed send cleared the new conversation draft' }
        Write-Output 'PASS T40 delayed send keeps the new conversation draft'
        Arm-Response 'send' 'drop'
        Click 'Отправить'
        [void](Get-Name 'Результат неизвестен. Проверьте состояние перед повтором.')
        if ((Read-Composer) -ne 'draft-room-B') { throw 'Uncertain send cleared the draft' }
        [void](Get-Name 'draft-room-B')
        Write-Output 'PASS T47 unknown send response preserves draft through recovery'
        Signal-Flag 'seed'
        Wait-Flag 'seeded'
        Click 'Поиск'
        Set-Field 'SearchInput' 'm05-ancient-target'
        Arm-Response 'search' 'delay'
        Click 'Найти'
        Wait-Response 'search'
        Set-Field 'SearchInput' 'newer-query'
        Release-Response 'search'
        Start-Sleep -Milliseconds 500
        $oldResult = $window.FindFirst($tree::Descendants, (By $automation::NameProperty 'M05 Archive · M05 UI Owner — m05-ancient-target'))
        if ($oldResult -and !$oldResult.Current.IsOffscreen) { throw 'Stale search result is visible' }
        Set-Field 'SearchInput' 'm05-ancient-target'
        Click 'Найти'
        [void](Get-Name 'M05 Archive · M05 UI Owner — m05-ancient-target')
        Capture 'search'
        Click 'M05 Archive · M05 UI Owner — m05-ancient-target'
        [void](Get-Name 'Контекст найденного сообщения')
        Capture 'search-context'
        Write-Output 'PASS T42 stale query discarded and old result opens read-only around context'
        if ($AuditButtons) {
            Click 'Открыть канал'
            [void](Get-Name '# M05 Archive')
        }
        Signal-Flag 'disconnect'
        Wait-Flag 'offline'
        [void](Get-Name 'Нет связи с сервером')
        Capture 'offline'
        Signal-Flag 'lost'
        Wait-Flag 'online'
        Click 'M05 UI Camp'
        [void](Get-Name '# общий')
        Write-Output 'PASS T47 partial offline notice and reconnect'
        Click 'Настройки сообщества'
        Click 'Обновить код приглашения'
        Click 'Обновить'
        [void](Get-Name 'Пригласить участника')
        Click 'Отмена'
        if ($AuditButtons) { Audit-OwnerManagement }
        Click 'M05 Empty'
        [void](Get-Name 'В сообществе пока нет текстовых каналов')
        [void](Get-Name '＋ Добавить канал')
        Click 'M05 Voice Only'
        [void](Get-Name 'В сообществе пока нет текстовых каналов')
        Must-BeDisabled '◖  M05 Fixture Voice'
        Write-Output 'PASS T38 empty and voice-only community states'
        Click 'Создать сообщество'
        Set-DialogText 'M05 Delayed Camp'
        Arm-Response 'create' 'delay'
        Click 'Подтвердить'
        Wait-Response 'create'
        Click 'Друзья'
        Release-Response 'create'
        [void](Get-Name 'M05 Delayed Camp')
        [void](Get-Name 'Ваш круг общения')
        Write-Output 'PASS T37 delayed create refreshes list without taking over navigation'
        Click 'M05 UI Camp'
        Click '# общий'
        Set-Field 'Composer' 'close-during-send'
        $previousWait = Join-Path (Split-Path $ReadyFile) 'wait-send'
        if (Test-Path -LiteralPath $previousWait) { Remove-Item -LiteralPath $previousWait }
        $previousRelease = Join-Path (Split-Path $ReadyFile) 'release-send'
        if (Test-Path -LiteralPath $previousRelease) { Remove-Item -LiteralPath $previousRelease }
        Arm-Response 'send' 'delay'
        Click 'Отправить'
        Wait-Response 'send'
        $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
        Start-Sleep -Milliseconds 250
        if (!(Get-Process -Id $ClientPid -ErrorAction SilentlyContinue)) { throw 'Alo closed before the pending send resolved' }
        Release-Response 'send'
        Write-Output 'PASS T52 close deferred during an in-flight mutation, then exits'
        exit 0
    }
    'm05-sounds' {
        Set-Field 'AuthNickname' 'M05 UI Sounds'
        Set-Field 'AuthName' ('m05-sounds-' + $Scope.Substring(0,8))
        Set-Field 'AuthPassword' 'fixture-pass-2026'
        Click 'Создать аккаунт'
        [void](Get-Name 'У вас пока нет сообществ')
        Click 'Настройки'
        Settings-Tab 'Звуки событий'
        Start-Sleep -Milliseconds 400
        Capture 'sound-settings'
        [Windows.Forms.SendKeys]::SendWait('{ENTER}')
        Start-Sleep -Milliseconds 500
        $current = Read-M05Settings
        if ($current.EventVolume -ne 20) { throw 'Expected initial alert volume 20' }
        Click 'Настройки'
        Settings-Tab 'Звуки событий'
        Start-Sleep -Milliseconds 500
        $volume = Alert-Volume
        $volume.SetValue(0)
        $condition = [System.Windows.Automation.AndCondition]::new(
            (By $automation::NameProperty 'Личное сообщение: звук события'), (By $automation::ProcessIdProperty $ClientPid))
        $toggle = Wait-Element $root $tree::Descendants $condition 'DM sound toggle'
        $toggle.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
        Click 'Сохранить'
        Start-Sleep -Milliseconds 500
        $current = Read-M05Settings
        if ($current.EventVolume -ne 0 -or $current.Sounds.dm -ne $false) {
            throw "Alert preferences did not persist (volume $($current.EventVolume), DM $($current.Sounds.dm))"
        }
        Write-Output 'PASS T53 partial UI alert preferences persisted; physical playback excluded'
    }
    'm05-member' {
        Set-Field 'AuthNickname' 'M05 UI Member'
        Set-Field 'AuthName' ('m05-member-' + $Scope.Substring(0,8))
        Set-Field 'AuthPassword' 'fixture-pass-2026'
        Click 'Создать аккаунт'
        [void](Get-Name 'У вас пока нет сообществ')
        Click 'Вступить по коду'
        Set-DialogText ([IO.File]::ReadAllText("$ReadyFile.code"))
        Arm-Response 'join' 'delay'
        Click 'Подтвердить'
        Wait-Response 'join'
        Click 'Друзья'
        Release-Response 'join'
        [void](Get-Name 'M05 UI Camp')
        [void](Get-Name 'Ваш круг общения')
        Write-Output 'PASS T37 delayed join refreshes list without taking over navigation'
        Click 'M05 UI Camp'
        [void](Get-Name 'Участник сообщества')
        [void](Get-Name 'Пригласить друзей')
        Click 'Пригласить друзей'
        [void](Get-Name 'Пригласить участника')
        Click 'Отмена'
        foreach ($name in @('Настройки сообщества','＋ Добавить канал','Обновить код приглашения')) {
            $match = $window.FindFirst($tree::Descendants, (By $automation::NameProperty $name))
            if ($match -and !$match.Current.IsOffscreen) { throw 'Owner controls visible to member' }
        }
        Verify-NoDemo
        Capture 'member-community'
        Write-Output 'PASS T39 member may view invitation; owner controls absent'
        if ($AuditButtons) { Audit-MemberChat }
    }
    'demo-reference' {
        [void](Get-Name 'Будь на связи.')
        Capture 'demo-auth'
        Write-Output 'PASS captured demo and M04 reference at the same window size and monitor'
    }
    'register-account' {
        [void](Get-Id 'AuthNickname')
        Set-Field 'AuthNickname' 'Ник Alo'
        Set-Field 'AuthName' 'fixture-signup'
        Set-Field 'AuthPassword' 'fixture-pass-2026'
        Click 'Создать аккаунт'
        [void](Get-Name 'Ник Alo')
    }
    'restore-account' {
        [void](Get-Name 'Ник Alo')
        Click 'Мой профиль'
        [void](Get-Name 'Вход по паролю настроен.')
        Click 'Выйти из сеанса'
        Click 'Выйти'
        [void](Get-Id 'AuthName')
        Set-Field 'AuthName' 'fixture-signup'
        Set-Field 'AuthPassword' 'fixture-pass-2026'
        Click 'Войти по паролю'
        [void](Get-Name 'Ник Alo')
    }
    'register' {
        [void](Get-Name 'Создать аккаунт')
        Verify-NoDemo
        $name = Get-Id 'AuthName'
        if ($name.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value) { throw 'Auth name was prefilled' }
        Capture 'auth'
        Set-Field 'AuthNickname' 'M04 Fixture'
        Set-Field 'AuthName' ('m04-fixture-' + $Scope.Substring(0,8))
        Set-Field 'AuthPassword' 'fixture-pass-2026'
        Click 'Создать аккаунт'
        [void](Get-Name 'M04 Fixture')
        [void](Get-Name 'У вас пока нет сообществ')
        Capture 'empty-account'
        Click 'Мой профиль'
        [void](Get-Name 'Вход по паролю настроен.')
        Verify-NoDemo
        Write-Output 'PASS real registration, empty account, no demo data and recovery configured'
    }
    'restore-bind' {
        [void](Get-Name 'M04 Fixture')
        [void](Get-Name 'У вас пока нет сообществ')
        Click 'Мой профиль'
        [void](Get-Name 'Вход по паролю настроен.')
        Click 'Выйти из сеанса'
        Click 'Выйти'
        [void](Get-Name 'Создать аккаунт')
        Write-Output 'PASS Windows locker restore and verified logout'
    }
    'login' {
        Set-Field 'AuthName' ('m04-fixture-' + $Scope.Substring(0,8))
        Set-Field 'AuthPassword' 'invalid'
        Click 'Войти по паролю'
        [void](Get-Name 'Вход отклонён. Проверьте логин и пароль.')
        Set-Field 'AuthPassword' 'fixture-pass-2026'
        Click 'Войти по паролю'
        [void](Get-Name 'M04 Fixture')
        Click 'Мой профиль'
        [void](Get-Name 'Вход по паролю настроен.')
        Click 'Выйти из сеанса'
        Click 'Выйти'
        [void](Get-Name 'Создать аккаунт')
        Write-Output 'PASS password rejection, successful login and logout'
    }
    'signed-out' {
        [void](Get-Name 'Создать аккаунт')
        Verify-NoDemo
        Write-Output 'PASS empty scoped credential after logout or in another scope'
    }
    'offline-restore' {
        Start-Sleep -Milliseconds 3500
        Capture 'offline-restore'
        if ((Get-Name 'Создать аккаунт' -AllowDisabled).Current.IsEnabled) { throw 'Register enabled before saved session verification' }
        New-Item -ItemType File -Path $ReadyFile | Out-Null
        $clock = [Diagnostics.Stopwatch]::StartNew()
        while (!(Test-Path -LiteralPath "$ReadyFile.online")) {
            if ($clock.Elapsed.TotalSeconds -gt 12) { throw 'Test server was not restarted' }
            Start-Sleep -Milliseconds 100
        }
        try { (Get-Name 'Повторить проверку').GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
        catch { Click-Relative .34 .755 }
        [void](Get-Name 'M04 Fixture')
        Write-Output 'PASS offline restore blocked new signup and recovered same identity'
    }
    'current-401' {
        [void](Get-Name 'M04 Fixture')
        [void](Get-Name 'M04 Fixture Community')
        Verify-NoDemo
        New-Item -ItemType File -Path $ReadyFile | Out-Null
        $clock = [Diagnostics.Stopwatch]::StartNew()
        while (!(Test-Path -LiteralPath "$ReadyFile.revoked")) {
            if ($clock.Elapsed.TotalSeconds -gt 12) { throw 'Fixture token was not revoked' }
            Start-Sleep -Milliseconds 100
        }
        [void](Get-Name 'Создать аккаунт')
        $ghost = $window.FindFirst($tree::Descendants, (By $automation::NameProperty 'M04 Fixture Community'))
        if ($ghost -and !$ghost.Current.IsOffscreen) { throw 'Revoked account remains visible' }
        Write-Output 'PASS current structured 401 removed identity and cleared only fixture token'
    }
    'register-close' {
        Set-Field 'AuthNickname' 'M04 Close Fixture'
        Set-Field 'AuthName' ('m04-close-' + $Scope.Substring(0,8))
        Set-Field 'AuthPassword' 'fixture-pass-2026'
        Click 'Создать аккаунт'
        Start-Sleep -Milliseconds 200
        $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
        [void](Get-Name 'Дождитесь завершения операции.')
        New-Item -ItemType File -Path $ReadyFile | Out-Null
        Write-Output 'PASS normal close deferred while registration was in flight'
        exit 0
    }
    'hold' {
        [void](Get-Name 'Создать аккаунт')
        New-Item -ItemType File -Path $ReadyFile | Out-Null
        $clock = [Diagnostics.Stopwatch]::StartNew()
        while (!(Test-Path -LiteralPath "$ReadyFile.close")) {
            if ($clock.Elapsed.TotalSeconds -gt 22) { throw 'Scope lock was not released by runner' }
            Start-Sleep -Milliseconds 100
        }
        Write-Output 'PASS original M04 scope owner remained responsive'
    }
}
$window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close()
