# Supplement the existing owner/member flows with actions they did not exercise.
function Expect-Route([string]$route, [scriptblock]$action) {
    $previous = Count-Route $route
    & $action
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ((Count-Route $route) -eq $previous) {
        if ($clock.Elapsed.TotalSeconds -gt 6) { throw "Expected $route after the UI action" }
        Start-Sleep -Milliseconds 100
    }
    Write-Output "ROUTE $Step | $route"
}

function Find-AllButtons([string]$name) {
    $condition = [System.Windows.Automation.AndCondition]::new(
        (By $automation::NameProperty $name),
        (By $automation::ControlTypeProperty ([System.Windows.Automation.ControlType]::Button)))
    $window.FindAll($tree::Descendants, $condition)
}

function Click-ActualButton([string]$name) {
    $condition = [System.Windows.Automation.AndCondition]::new(
        (By $automation::NameProperty $name),
        (By $automation::ControlTypeProperty ([System.Windows.Automation.ControlType]::Button)))
    $button = Wait-Element $window $tree::Descendants $condition $name
    $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    Write-Output "CLICK $Step | $name (Button)"
}

function Record-AuditControls([string]$pane) {
    $conditions = [System.Windows.Automation.OrCondition]::new(
        (By $automation::ControlTypeProperty ([System.Windows.Automation.ControlType]::Button)),
        (By $automation::ControlTypeProperty ([System.Windows.Automation.ControlType]::MenuItem)),
        (By $automation::ControlTypeProperty ([System.Windows.Automation.ControlType]::CheckBox)),
        (By $automation::ControlTypeProperty ([System.Windows.Automation.ControlType]::Slider)))
    $items = $window.FindAll($tree::Descendants, $conditions) | Where-Object { !$_.Current.IsOffscreen }
    foreach ($item in $items) {
        $name = $item.Current.Name
        $id = $item.Current.AutomationId
        $isEnabled = $item.Current.IsEnabled
        Write-Output "CONTROL $Step | $pane | $isEnabled | $name | $id"
    }
    Verify-NoDemo
}

function Audit-ReplyAndDelete {
    Record-AuditControls 'channel with owned message'
    Click 'Ответить'
    [void](Get-Name 'Отменить ответ')
    Click 'Отменить ответ'
    Wait-Gone 'Отменить ответ'
    Expect-Route 'delete_message' {
        Click 'Удалить'
        [void](Get-Name 'Удалить сообщение?')
        Click-ActualButton 'Удалить'
    }
    Wait-Gone 'Удалить сообщение?'
}

function Audit-DirectControls {
    Record-AuditControls 'direct chat'
    if (@(Find-AllButtons 'Удалить').Count) { throw 'DM deletion is exposed' }
    Expect-Route 'direct_react' { Click 'Поставить сердце' }
    [void](Get-Name 'Сердце, 1')
    Click 'Ответить'
    Set-Field 'Composer' 'audit-direct-reply'
    Expect-Route 'direct_send' { Click 'Отправить' }
    Assert-InTree 'audit-direct-reply'
    $searches = Count-Route 'search'
    Click 'Поиск'
    Set-Field 'SearchInput' 'audit-direct-reply'
    Click 'Найти'
    Click 'Личная переписка · M05 UI Owner — audit-direct-reply'
    Assert-InTree 'audit-direct-reply'
    if ((Count-Route 'search') -ne $searches) { throw 'DM search called server search' }
    Write-Output "LOCAL $Step | direct search and cached result"
}

function Audit-OwnerContacts {
    Record-AuditControls 'new and pending contacts'
    [void](Get-Name 'Фильтр по имени')
    [void][M04NativeWindow]::SetForegroundWindow($handle)
    Click 'Найти среди контактов'
    Start-Sleep -Milliseconds 250
    [Windows.Forms.SendKeys]::SendWait('no-audit-contact-match')
    [void](Get-Name 'В этом списке пока нет контактов')
    $filter = Get-Name 'Фильтр по имени'
    $filter.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('')
    [void](Get-Name 'Отправить заявку')
    Write-Output "LOCAL $Step | contact filter focused and applied"
    Expect-Route 'friend' { Click 'Отправить заявку' }
    Expect-Route 'unfriend' { Click 'Отменить заявку' }
    Wait-Gone 'Отменить заявку'
    Signal-Flag 'audit-invite'
    Wait-Flag 'audit-invite-ready'
    Expect-Route 'unfriend' { Click 'Отклонить' }
    Wait-Gone 'Отклонить'
}

function Audit-CopyInvite {
    $saved = [Windows.Forms.Clipboard]::GetDataObject()
    try {
        Expect-Route 'invite' { Click 'Пригласить друзей' }
        [void](Get-Name 'Пригласить участника')
        Click 'Скопировать'
        Wait-Gone 'Пригласить участника'
        $clock = [Diagnostics.Stopwatch]::StartNew()
        do {
            $value = [Windows.Forms.Clipboard]::GetText()
            if ($value -cmatch '^[-_a-zA-Z0-9]{22}$') { break }
            Start-Sleep -Milliseconds 125
        } while ($clock.Elapsed.TotalSeconds -lt 3)
        if ($value -cnotmatch '^[-_a-zA-Z0-9]{22}$') { throw 'Fixture invite was not copied' }
        Write-Output "LOCAL $Step | invite copied without printing its value"
    } finally {
        if ($null -eq $saved) { [Windows.Forms.Clipboard]::Clear() }
        else { [Windows.Forms.Clipboard]::SetDataObject($saved, $true) }
    }
}

function Audit-OwnerManagement {
    Record-AuditControls 'owner tools'
    Click 'Список участников'
    Wait-Gone 'Участники'
    Click 'Список участников'
    [void](Get-Name 'Участники')
    foreach ($name in @('M05 Audit Camp','M05 UI Camp')) {
        Click 'Настройки сообщества'
        Record-AuditControls 'community settings'
        Click 'Переименовать сообщество'
        Set-DialogText $name
        Expect-Route 'rename_space' { Click 'Подтвердить' }
        [void](Get-Name $name)
    }
    Click '＋ Добавить канал'
    Set-DialogText 'M05 Audit Voice'
    $toggle = Get-Name 'Голосовой канал'
    $toggle.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
    Expect-Route 'room' { Click 'Сохранить' }
    Must-BeDisabled '◖  M05 Audit Voice'
    Click 'Настройки сообщества'
    Click 'Переименовать M05 Audit Voice'
    Set-DialogText 'M05 Renamed Voice'
    Expect-Route 'rename_room' { Click 'Сохранить' }
    Must-BeDisabled '◖  M05 Renamed Voice'
    Audit-CopyInvite
}

function Audit-MemberChat {
    Assert-InTree 'close-during-send'
    Record-AuditControls 'member channel'
    if (@(Find-AllButtons 'Удалить').Count) { throw 'Member may delete an existing owner message' }
    Click 'Друзья'
    [void](Get-Name 'Ваш круг общения')
    Click '# общий'
    Set-Field 'Composer' 'member-audit'
    Expect-Route 'send' { Click 'Отправить' }
    Assert-InTree 'member-audit'
    $history = Get-Id 'ChatScroll'
    $scroll = $history.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
    if ($scroll.Current.VerticallyScrollable) {
        $scroll.SetScrollPercent([System.Windows.Automation.ScrollPattern]::NoScroll, 100)
    }
    Expect-Route 'delete_message' {
        Click 'Удалить'
        [void](Get-Name 'Удалить сообщение?')
        Click-ActualButton 'Удалить'
    }
    Click 'Поиск'
    Set-Field 'SearchInput' 'no matching member fixture'
    Expect-Route 'search' { Click 'Найти' }
    [void](Get-Name 'Ничего не найдено')
    Click 'Мой профиль'
    Expect-Route 'spaces' { Click 'Проверить сеанс' }
    Start-Sleep -Milliseconds 350
    Click 'К сообществам'
    Verify-NoDemo
}
