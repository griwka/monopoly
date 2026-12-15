function Find-M06Picker {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $edit = By $automation::ControlTypeProperty ([System.Windows.Automation.ControlType]::Edit)
    while ($clock.Elapsed.TotalSeconds -lt 12) {
        foreach ($dialog in [M06PickerWindow]::ForProcess($ClientPid)) {
            if ([M06PickerWindow]::Class($dialog) -ne '#32770' -or
                [M06PickerWindow]::GetDlgItem($dialog, 1) -eq [IntPtr]::Zero) { continue }
            $input = [M06PickerWindow]::ForProcess($ClientPid) | Where-Object {
                [M06PickerWindow]::Class($_) -eq 'Edit' -and [M06PickerWindow]::GetDlgCtrlID($_) -in @(1148,1152) -and
                    [M06PickerWindow]::IsChild($dialog, $_)
            } | Select-Object -First 1
            if ($input) { return @($dialog,$input) }
        }
        foreach ($candidate in $root.FindAll($tree::Children, [System.Windows.Automation.Condition]::TrueCondition)) {
            if ($candidate.Current.ProcessId -ne $ClientPid) { continue }
            $filename = $candidate.FindFirst($tree::Descendants, [System.Windows.Automation.OrCondition]::new(
                (By $automation::AutomationIdProperty '1148'), (By $automation::AutomationIdProperty 'FileNameControlHost'),
                (By $automation::NameProperty 'Имя файла:'), (By $automation::NameProperty 'Имя файла'),
                (By $automation::NameProperty 'File name:')))
            if (!$filename) { continue }
            $pattern = $null
            $input = if ($filename.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$pattern)) {
                $filename
            } else { $filename.FindFirst($tree::Descendants, $edit) }
            if ($input -and $candidate.Current.ClassName -eq '#32770') {
                return @([IntPtr]$candidate.Current.NativeWindowHandle,[IntPtr]$input.Current.NativeWindowHandle)
            }
        }
        Start-Sleep -Milliseconds 120
    }
    foreach ($hwnd in [M06PickerWindow]::ForProcess($ClientPid)) {
        Write-Host "Picker native class=$([M06PickerWindow]::Class($hwnd)) id=$([M06PickerWindow]::GetDlgCtrlID($hwnd))"
    }
    foreach ($candidate in $root.FindAll($tree::Children, [System.Windows.Automation.Condition]::TrueCondition)) {
        if ($candidate.Current.ProcessId -ne $ClientPid) { continue }
        Write-Host "Picker diagnostic window: $($candidate.Current.ClassName)"
        foreach ($control in $candidate.FindAll($tree::Descendants, [System.Windows.Automation.Condition]::TrueCondition) |
                 Where-Object { !$_.Current.IsOffscreen -and $_.Current.ClassName -ne 'UIProperty' -and
                      $_.Current.ControlType -in @([System.Windows.Automation.ControlType]::Edit,
                          [System.Windows.Automation.ControlType]::ComboBox,[System.Windows.Automation.ControlType]::Button) }) {
            Write-Host "Picker diagnostic name=$($control.Current.Name) id=$($control.Current.AutomationId) class=$($control.Current.ClassName)"
        }
    }
    Capture 'picker-diagnostic'
    throw 'Windows picker filename field did not appear'
}

Add-Type @"
using System;
using System.Text;
using System.Runtime.InteropServices;
using System.Collections.Generic;
public static class M06PickerWindow {
    public delegate bool Visit(IntPtr hwnd, IntPtr args);
    [DllImport("user32.dll")] static extern bool EnumWindows(Visit callback, IntPtr args);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, Visit callback, IntPtr args);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, StringBuilder value, int capacity);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern IntPtr GetDlgItem(IntPtr hwnd, int id);
    [DllImport("user32.dll")] public static extern int GetDlgCtrlID(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool IsChild(IntPtr parent, IntPtr child);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] public static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr param, string text);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr a, IntPtr b);
    public static string Class(IntPtr h) { var buffer = new StringBuilder(128); GetClassName(h,buffer,128); return buffer.ToString(); }
    public static IntPtr[] ForProcess(int process) {
        var result = new List<IntPtr>();
        Visit add = (handle, _) => { uint id; GetWindowThreadProcessId(handle, out id); if (id == process && IsWindowVisible(handle)) result.Add(handle); return true; };
        EnumWindows((handle, _) => {
            uint id; GetWindowThreadProcessId(handle, out id);
            if (id == process) { add(handle, IntPtr.Zero); EnumChildWindows(handle,add,IntPtr.Zero); }
            return true;
        },IntPtr.Zero);
        return result.ToArray();
    }
}
"@

function Complete-M06Picker([string]$name) {
    $picker, $input = Find-M06Picker
    [void][M06PickerWindow]::SendMessage($input, 12, [IntPtr]::Zero, $name)
    if (![M06PickerWindow]::PostMessage([M06PickerWindow]::GetDlgItem($picker,1), 245, [IntPtr]::Zero, [IntPtr]::Zero)) {
        throw 'Confirmation click could not be queued in the system dialog'
    }
}

function Click-M06Card([string]$filename, [string]$action) {
    $condition = [System.Windows.Automation.AndCondition]::new(
        (By $automation::NameProperty "${action}: $filename"),
        (By $automation::ControlTypeProperty ([System.Windows.Automation.ControlType]::Button)))
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt 5) {
        $button = $window.FindFirst($tree::Descendants, $condition)
        if ($button) {
            $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
            return
        }
        Start-Sleep -Milliseconds 100
    }
    throw "Attachment action is missing: $filename / $action"
}

function Close-M06Preview([string]$capture) {
    try {
        $condition = [System.Windows.Automation.AndCondition]::new(
            (By $automation::ProcessIdProperty $ClientPid), (By $automation::NameProperty 'Готово'),
            (By $automation::ControlTypeProperty ([System.Windows.Automation.ControlType]::Button)))
        $done = Wait-Element $root $tree::Descendants $condition 'preview close'
        if ($capture) { Capture $capture }
        $done.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        Start-Sleep -Milliseconds 500
    } catch { Capture 'preview-diagnostic'; throw }
}

function Open-M06Window {
    Set-Field 'AuthName' 'm06-ui-fixture'
    Set-Field 'AuthPassword' 'fixture-pass-2026'
    Click 'Войти по паролю'
    Click 'M06 UI Files'
    [void](Get-Name '# общий')
}

function Invoke-M06Files {
    $fixture = Split-Path $ReadyFile
    Open-M06Window
    Assert-InTree 'document.svg'
    Assert-InTree 'text.html'
    $baseline = Count-Route 'download'
    Start-Sleep -Milliseconds 2250
    if ((Count-Route 'download') -ne $baseline) { throw 'History eagerly downloaded files' }

    $baseline = Count-Route 'upload'
    Click 'Прикрепить файл'
    Write-Output 'M06 attachment button invoked'
    $picker, $input = Find-M06Picker
    if (![M06PickerWindow]::PostMessage([M06PickerWindow]::GetDlgItem($picker,2), 245, [IntPtr]::Zero, [IntPtr]::Zero)) {
        throw 'Cancel click could not be queued in the system dialog'
    }
    Start-Sleep -Milliseconds 450
    if ((Count-Route 'upload') -ne $baseline) { throw 'Cancel sent upload' }
    Write-Output 'PASS W01 native picker opened and cancel did not upload'

    Set-Field 'Composer' 'keep m06 draft'
    Arm-Response 'upload' 'delay'
    Click 'Прикрепить файл'
    $photo = Join-Path $fixture 'input\picture.png'
    $empty = Join-Path $fixture 'input\empty.bin'
    Complete-M06Picker ('"' + $photo + '" "' + $empty + '"')
    Wait-Response 'upload'
    $bytes = (Get-Item -LiteralPath $photo).Length
    Assert-InTree "Ожидаем подтверждение сервера · $bytes байт / $bytes байт"
    if ((Read-Composer) -ne 'keep m06 draft') { throw 'Upload changed composer' }
    Capture 'progress-confirming'
    Release-Response 'upload'
    Assert-InTree 'Сервер подтвердил отправку.'
    Assert-InTree 'Файл должен быть от 1 байта до 8 МиБ.'
    Assert-InTree 'picture.png'
    Capture 'upload'
    Write-Output 'PASS W02 W08 two selected files, one rejected, intact draft, real confirmation phase'

    $downloads = Count-Route 'download'
    Click-M06Card 'picture.png' 'Предпросмотр'
    Close-M06Preview 'preview'
    Click-M06Card 'picture.png' 'Предпросмотр'
    Close-M06Preview ''
    if ((Count-Route 'download') -ne $downloads + 1) { throw 'Cached preview redownloaded' }
    Click-M06Card 'fixture.jpg' 'Предпросмотр'
    Close-M06Preview 'preview-jpeg'
    Write-Output 'PASS W04 PNG and JPEG rendered; W07 repeated explicit preview uses bounded cache'

    Click-M06Card 'fake.png' 'Предпросмотр'
    Assert-InTree 'Не удалось открыть изображение. Поддерживаются PNG и JPEG до 4096 пикселей на сторону.'
    Capture 'error'
    Click-M06Card 'oversize.png' 'Предпросмотр'
    Start-Sleep -Milliseconds 400
    if (@($window.FindAll($tree::Descendants, (By $automation::NameProperty 'Готово')) | Where-Object { !$_.Current.IsOffscreen }).Count) {
        throw 'Oversize image opened a preview'
    }
    Write-Output 'PASS W05 W06 fake and oversized PNG rejected'

    foreach ($file in @('picture.png','../unsafe.txt')) {
        Click-M06Card $file 'Скачать файл'
        Complete-M06Picker (Join-Path $fixture 'saved')
        $wait = [Diagnostics.Stopwatch]::StartNew()
        $target = if ($file -eq 'picture.png') { 'picture (1).png' } else { '.._unsafe.txt' }
        while (!(Test-Path -LiteralPath (Join-Path (Join-Path $fixture 'saved') $target))) {
            if ($wait.Elapsed.TotalSeconds -ge 8) { throw 'Selected output did not appear' }
            Start-Sleep -Milliseconds 100
        }
    }
    Capture 'download'
    Write-Output 'PASS W09 real saving through folder picker'

    $read = Count-Route 'download'
    $baselineMemory = (Get-Process -Id $ClientPid).PrivateMemorySize64
    Click '# Много файлов'
    Assert-InTree 'history-000.png'
    Assert-InTree 'history-099.png'
    $maximum = $baselineMemory
    for ($i=0; $i -lt 12; $i++) {
        $maximum = [Math]::Max($maximum,(Get-Process -Id $ClientPid).PrivateMemorySize64)
        Start-Sleep -Milliseconds 100
    }
    if ((Count-Route 'download') -ne $read) { throw '100 rows triggered eager download' }
    Click '# общий'
    Assert-InTree 'picture.png'
    Click-M06Card 'picture.png' 'Предпросмотр'
    Close-M06Preview ''
    if ((Count-Route 'download') -ne $read + 1) { throw 'Navigation did not release previous preview' }
    Write-Output "PASS P03 history of 100 attachments with no eager downloads, private bytes delta $($maximum-$baselineMemory)"
    Write-Output 'PASS W07 navigation evicts preview cache'
}
