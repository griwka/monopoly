using Alo.Client.Controls;
using Alo.Client.Models;
using Alo.Client.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace Alo.Client;

public sealed partial class MainWindow
{
    private readonly VoiceRowsProjection voiceRows = new();
    private readonly VoiceSoundEdges voiceCues = new();
    private readonly HashSet<VoiceUiIntent> pendingVoice = [];
    private readonly Queue<VoiceCue> pendingSounds = new();
    private readonly Windows.UI.ViewManagement.UISettings voiceMotion = new();
    private readonly Dictionary<string, ImageSource> voiceIcons = new(StringComparer.Ordinal);
    private LatestSnapshotPump? onlineSnapshots;
    private AppSnapshot? voiceSurface;
    private Flyout? peerMenu;
    private ParticipantRow? peerAnchor;
    private VoiceRowVisual? peerMenuRow;
    private Button callAccept = null!, callEnd = null!, callBack = null!;
    private Storyboard? voiceTransition;
    private VoiceCue? ringing;
    private bool playingSounds;
    private readonly HashSet<string> speakers = new(StringComparer.Ordinal);
    private Microsoft.UI.Dispatching.DispatcherQueueTimer activityTimer = null!;

    private void RefreshActivity()
    {
        if (closed || authorization == null || voiceSurface is not { } state) return;
        bool active = state.Voice.Phase == VoicePhase.Connected;
        if (active)
        {
            authorization.Coordinator.ReadSpeakers(VoiceCommandScope.From(state), speakers);
            voiceRows.ApplyActivity(state, speakers);
        }
        bool talking = active && state.Account is { } account && speakers.Contains(account.SelfId);
        bool muted = active && state.Voice.Muted == true;
        BottomAvatarRing.BorderBrush = talking ? B("AloGreen") : muted ? B("AloRed") : B("AloSidebar");
        Text(BottomStatus, muted ? "Микрофон выкл." : talking ? "Вы говорите" :
            state.Connection == ConnectionPhase.Online ? "В сети" : "Нет связи");
        BottomStatus.Foreground = B(talking ? "AloGreen" : muted ? "AloRed" : "AloMuted");
    }

    private void VoiceGridResized(object sender, SizeChangedEventArgs args) => FitVoiceTiles();
    private void VoiceGridLoaded(object sender, RoutedEventArgs args) => FitVoiceTiles();
    private void FitVoiceTiles()
    {
        if (OnlineVoiceRoster?.ItemsPanelRoot is not ItemsWrapGrid panel || OnlineVoiceRoster.ActualWidth <= 0) return;
        var width = Math.Max(1, OnlineVoiceRoster.ActualWidth - 14);
        int columns = Math.Clamp((int)(width / 184), 1, Math.Clamp(voiceRows.Items.Count, 1, 5));
        panel.ItemWidth = Math.Floor(width / columns);
        panel.ItemHeight = Math.Clamp(OnlineVoiceRoster.ActualHeight / Math.Ceiling(Math.Max(1, voiceRows.Items.Count) / (double)columns), 156, 258);
    }

    private void InitializeOnlineVoice()
    {
        OnlineVoiceRoster.ItemsSource = OnlineSidebarRoster.ItemsSource = voiceRows.Items;
        DemoCallNote.Visibility = Visibility.Collapsed;
        InitializeOnlineStream();
        activityTimer = DispatcherQueue.CreateTimer();
        activityTimer.Interval = TimeSpan.FromMilliseconds(80);
        activityTimer.Tick += (_, _) => RefreshActivity();
        Closed += (_, _) => activityTimer.Stop();
        callAccept = AddCallButton(OnlineAcceptClick, primary: true);
        callEnd = AddCallButton(OnlineEndClick);
        callBack = AddCallButton(BackFromVoiceClick);
        callBack.Content = "К переписке";
        AutomationProperties.SetName(HeaderCallButton, "Позвонить другу");
        ToolTipService.SetToolTip(HeaderCallButton, "Позвонить из личной переписки");
        onlineSnapshots = new(action => DispatcherQueue.TryEnqueue(() => action()), CollectOnlineCues, ApplyOnlineSnapshots);
    }

    private Button AddCallButton(RoutedEventHandler handler, bool primary = false)
    {
        var button = new Button
        {
            Style = (Style)Application.Current.Resources[primary ? "AloPrimaryButton" : "AloButton"],
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = 160
        };
        button.Click += handler;
        DirectCallActions.Children.Add(button);
        return button;
    }

    private IEnumerable<VoiceCue> CollectOnlineCues(AppSnapshot snapshot)
    {
        foreach (var cue in voiceCues.Accept(snapshot)) yield return cue;
        if (soundCursor.Observe(snapshot) is { } id &&
            !(id == "reconnected" && snapshot.Voice.Room is { } room && !room.SpaceId.StartsWith('-')))
            yield return new(snapshot.AuthEpoch, snapshot.Revision, id);
    }

    private void ApplyOnlineSnapshots(AppSnapshot snapshot, VoiceCue[] cues)
    {
        if (closed || authorization == null || snapshot.AuthEpoch != OnlineState.AuthEpoch) return;
        ApplyAuthorization(snapshot);
        NotifyDesktop(cues, snapshot);
        if (!SocialSoundsEnabled || snapshot.Auth != AuthPhase.SignedIn || automaticDnd ||
            activeSettings?.IsPreviewing == true) return;
        foreach (var cue in cues)
        {
            if (pendingSounds.Count >= 32) pendingSounds.Dequeue();
            pendingSounds.Enqueue(cue);
        }
        if (!playingSounds && pendingSounds.Count != 0) _ = PlayOnlineCues();
    }

    private async Task PlayOnlineCues()
    {
        playingSounds = true;
        try
        {
            while (!closed && pendingSounds.TryDequeue(out var cue))
            {
                var current = OnlineState;
                bool ringStart = cue.Id is "incoming-call" or "outgoing-call";
                if (cue.Epoch != current.AuthEpoch || current.Auth != AuthPhase.SignedIn ||
                    automaticDnd || activeSettings?.IsPreviewing == true) continue;
                if (ringStart && !IsCurrentRing(cue, current)) continue;
                if (settings.EventVolume <= 0 || !settings.SoundEnabled(cue.Id)) continue;
                ringing = ringStart ? cue : null;
                await PlayEvent(cue.Id);
                // MediaPlayer replaces the active cue; give events from a merged UI update their own onset.
                if (pendingSounds.Count != 0) await Task.Delay(180);
            }
        }
        finally { playingSounds = false; }
    }

    private static bool IsCurrentRing(VoiceCue cue, AppSnapshot current) =>
        cue.RingKey == current.Call.RingKey && current.Call.Phase ==
            (cue.Id == "incoming-call" ? CallPhase.Incoming : CallPhase.Outgoing);

    private void ResetOnlineVoice()
    {
        activityTimer?.Stop();
        speakers.Clear();
        voiceSurface = null;
        voiceRows.Clear();
        pendingVoice.Clear();
        pendingSounds.Clear();
        ringing = null;
        soundService?.Stop();
        ClosePeerMenu();
        voiceTransition?.Stop();
        voiceTransition = null;
        ResetOnlineStream();
    }

    private void RenderOnlineVoice(AppSnapshot snapshot)
    {
        voiceSurface = snapshot;
        var voice = snapshot.Voice;
        var call = snapshot.Call;
        if (ringing is { } cue && !IsCurrentRing(cue, snapshot))
        {
            soundService?.Stop();
            ringing = null;
        }
        int previousCount = voiceRows.Items.Count;
        voiceRows.Apply(snapshot);
        if (previousCount != voiceRows.Items.Count) FitVoiceTiles();
        if (peerMenuRow is { } selected && !voiceRows.Items.Any(item => item.Visual.Id == selected.Id &&
            item.Visual.Stamp == selected.Stamp && (!selected.CanSetVolume || item.Visual.CanSetVolume))) ClosePeerMenu();

        bool hasVoice = voice.Room != null;
        bool channel = voice.Room is { } room && !room.SpaceId.StartsWith('-');
        bool active = voice.Phase == VoicePhase.Connected;
        if (active && !activityTimer.IsRunning) activityTimer.Start();
        if (!active) activityTimer.Stop();
        RefreshActivity();
        bool buttons = snapshot.Auth == AuthPhase.SignedIn && !authAction && !accountPanel;
        bool ready = buttons && snapshot.Connection == ConnectionPhase.Online && authorization?.CanUseSocial == true;
        bool hasCall = call.RingKey is < 0;
        bool incoming = call.Phase == CallPhase.Incoming;
        bool joinedCall = hasVoice && !channel && hasCall;
        bool voicePage = socialPage == SocialPage.Voice || socialPage == SocialPage.Call && joinedCall;
        bool callPage = socialPage == SocialPage.Call && !joinedCall;
        string? roomName = voice.Room is { } currentRoom && channel
            ? snapshot.Communities.FirstOrDefault(space => space.Id == currentRoom.SpaceId)?
                .Rooms.FirstOrDefault(item => item.Voice && item.Id == currentRoom.RoomId)?.Name : call.Name;
        bool waitingForPeers = active && !voice.Peers.IsEmpty && !voice.Peers.Any(p => p.Connection == "connected");
        var (label, brush) = voice.Phase switch
        {
            VoicePhase.Joining => ("Подключение…", "AloAccent"),
            VoicePhase.Connected when waitingForPeers => ("Соединяемся…", "AloAccent"),
            VoicePhase.Connected => ("Голос подключён", "AloGreen"),
            VoicePhase.Reconnecting => ("Восстанавливаем связь…", "AloAccent"),
            VoicePhase.Leaving => ("Завершение…", "AloMuted"),
            VoicePhase.Faulted => ("Голосовое подключение прервано", "AloRed"),
            VoicePhase.Unknown when hasVoice => ("Проверяем голосовую связь", "AloMuted"),
            _ => ("Вы не подключены", "AloMuted")
        };

        Text(VoiceConnectionLabel, label);
        VoiceConnectionLabel.Foreground = B(brush);
        Text(VoicePanelStatus, (voice.Share.BroadcastId == null ? "" : "В эфире · ") + (roomName ?? (channel ? "Голосовой канал" : "Личный звонок")));
        ToolTipService.SetToolTip(VoicePanelStatus, VoicePanelStatus.Text);
        Show(VoicePanel, hasVoice || hasCall && !callPage);
        Show(VoiceDevicePanel, hasVoice);
        Show(OnlineVoiceRetry, voice.Phase == VoicePhase.Faulted);
        OnlineVoiceRetry.IsEnabled = ready;
        Show(OnlineSidebarRoster, channel && voice.Room?.SpaceId == snapshot.SelectedSpaceId && voiceRows.Items.Count != 0);
        Show(OpenVoiceMini, hasVoice && !voicePage);
        Show(OnlineVoiceView, voicePage);
        Show(DirectCallView, callPage);
        // One persistent control bar, including while reading messages.
        Show(CallControls, false);
        Show(OnlineVoiceProgress, voicePage && (waitingForPeers || voice.Phase is VoicePhase.Joining or VoicePhase.Reconnecting));
        Text(OnlineVoiceTitle, roomName ?? "Голосовой канал");
        int linked = voice.Peers.Count(p => p.Connection == "connected");
        string detail = !active ? label : snapshot.Connection != ConnectionPhase.Online ? "Нет связи с сервером" :
            voice.Peers.IsEmpty ? "Вы пока одни в канале" :
            linked < voice.Peers.Length ? $"На связи {linked + 1} из {voice.Peers.Length + 1} · подключаем остальных…" :
            $"На связи · {linked + 1}";
        Text(OnlineVoiceSubtitle, voice.Error ?? detail);
        Text(OnlineVoiceEmpty, active ? "Пока нет участников" : label);
        Show(OnlineVoiceEmpty, voiceRows.Items.Count == 0);

        SetDeviceButtons(MicMini, VoiceFooterMic, MicMiniIcon, MicIcon, voice.Muted,
            "микрофон", "mic", "mic-off", buttons && active);
        SetDeviceButtons(SoundMini, VoiceFooterSound, SoundMiniIcon, SoundIcon, voice.Deafened,
            "звук", "headphones", "deafen", buttons && active);
        bool canLeave = buttons && hasVoice && voice.Phase != VoicePhase.Leaving;
        SetButton(LeaveMini, channel ? "Покинуть голосовой канал" : "Завершить звонок", canLeave);
        SetButton(VoiceFooterLeave, channel ? "Покинуть канал" : "Завершить звонок", canLeave, text: true);

        Show(OnlineCallStrip, hasCall && !joinedCall && !callPage);
        var callName = call.Name ?? "Собеседник";
        Text(OnlineCallName, callName);
        ToolTipService.SetToolTip(OnlineCallName, callName);
        Text(DirectPeerName, callName);
        var callState = call.Phase switch
        {
            CallPhase.Incoming => "Входящий звонок",
            CallPhase.Outgoing => "Ожидаем ответа",
            CallPhase.Connecting => hasVoice ? "Соединяемся…" : "Звонок готов к подключению",
            CallPhase.Active when voice.Phase == VoicePhase.Connected => "На связи",
            CallPhase.Active => label,
            _ => "Звонок завершён"
        };
        Text(OnlineCallState, callState);
        Text(DirectCallStatus, voice.Error ?? callState);
        bool resume = call.Phase == CallPhase.Connecting && !hasVoice;
        CallButtons(OnlineCallAccept, OnlineCallEnd, hasCall, incoming, resume, ready, buttons, call.Phase);
        OnlineCallAccept.Content = incoming ? "Принять" : "Подключиться";
        OnlineCallEnd.Content = incoming ? "Отклонить" : call.Phase == CallPhase.Outgoing ? "Отменить" : "Завершить";
        CallButtons(callAccept, callEnd, hasCall, incoming, resume, ready, buttons, call.Phase);
        if (call.Phase == CallPhase.Active && hasVoice) Show(callEnd, false);
        OpenCallMini.IsEnabled = hasCall && !callPage;
        RenderOnlineStream(snapshot, hasVoice && active && ready);
        Show(HeaderCallButton, socialPage == SocialPage.Chat && snapshot.Selected is { Kind: ConversationKind.Direct });
        HeaderCallButton.IsEnabled = ready && !hasCall && !hasVoice && socialPage == SocialPage.Chat &&
            snapshot.Selected is { Kind: ConversationKind.Direct } dm &&
            snapshot.Contacts.Any(contact => contact.Id == dm.Id && contact.Relationship == Relationship.Friend);
    }

    private static void CallButtons(Button accept, Button end, bool hasCall, bool incoming, bool resume, bool ready, bool local, CallPhase phase)
    {
        Show(accept, hasCall && (incoming || resume));
        Show(end, hasCall);
        SetButton(accept, incoming ? "Принять звонок" : "Подключиться к звонку", ready, text: true);
        SetButton(end, incoming ? "Отклонить звонок" : phase == CallPhase.Outgoing ? "Отменить вызов" : "Завершить звонок",
            incoming ? ready : local, text: true);
    }

    private void SetDeviceButtons(Button mini, Button footer, Image miniIcon, Image footerIcon, bool? off,
        string name, string onIcon, string offIcon, bool enabled)
    {
        var icon = VoiceIcon(off switch { true => offIcon, false => onIcon, _ => "signal" });
        if (miniIcon.Source != icon) miniIcon.Source = footerIcon.Source = icon;
        var action = off switch { true => "Включить ", false => "Выключить ", _ => "Проверяем " };
        mini.BorderBrush = footer.BorderBrush = B(off == true ? "AloRed" : "AloLine");
        mini.BorderThickness = footer.BorderThickness = new Thickness(off == true ? 2 : 1);
        SetButton(mini, action + name, enabled && off.HasValue);
        SetButton(footer, action + name, enabled && off.HasValue);
    }

    private ImageSource VoiceIcon(string icon)
    {
        if (!voiceIcons.TryGetValue(icon, out var image))
            voiceIcons[icon] = image = ImageFrom("Icons/02-voice-stream/" + icon + ".png");
        return image;
    }

    private static void SetButton(Button button, string name, bool enabled, bool text = false)
    {
        if (button.IsEnabled != enabled) button.IsEnabled = enabled;
        if (text && !Equals(button.Content, name)) button.Content = name;
        if (AutomationProperties.GetName(button) == name) return;
        AutomationProperties.SetName(button, name);
        ToolTipService.SetToolTip(button, name);
    }

    private static void Show(UIElement element, bool visible)
    {
        var target = visible ? Visibility.Visible : Visibility.Collapsed;
        if (element.Visibility != target) element.Visibility = target;
    }

    private static void Text(TextBlock element, string value)
    {
        if (element.Text != value) element.Text = value;
    }

    private bool IsRenderedVoiceCurrent(AppSnapshot rendered) =>
        VoiceCommandScope.From(rendered).Matches(OnlineState);

    private async Task<UiResult> RunVoice(VoiceUiIntent intent)
    {
        var stale = new UiResult(false, "Голосовой сеанс уже изменился.", "stale_voice");
        if (closed || authorization == null || !intent.IsCurrent(OnlineState) || !pendingVoice.Add(intent)) return stale;
        try
        {
            var result = await authorization.ExecuteVoiceAsync(new(intent.Action, TargetId: intent.PeerId,
                Enabled: intent.Enabled, Volume: intent.Volume, VoiceRoom: intent.TargetRoom, RingKey: intent.RingKey,
                VoiceScope: new(intent.Epoch, intent.Generation, intent.ExpectedRoom)));
            if (!closed && !result.Success && intent.IsCurrent(OnlineState)) Notify(result.Message, true);
            return result;
        }
        catch (OperationCanceledException) { return stale; }
        catch (ObjectDisposedException) { return stale; }
        finally { pendingVoice.Remove(intent); }
    }

    private async Task JoinOnlineChannel(VoiceRoomKey target, long epoch)
    {
        if (voiceSurface is not { } visible || epoch != visible.AuthEpoch || !IsRenderedVoiceCurrent(visible)) return;
        if (visible.Voice.Room == target)
        {
            ShowVoicePage(SocialPage.Voice);
            return;
        }
        if (visible.Call.RingKey != null) { Notify("Сначала завершите личный звонок.", true); return; }
        if (visible.Voice.Room is { } previous)
        {
            var confirm = Dialog("Перейти в другой канал?", Label("Alo завершит текущее голосовое подключение."), "Перейти");
            if (await ShowOnlineDialog(confirm) != ContentDialogResult.Primary || closed || !IsRenderedVoiceCurrent(visible)) return;
            if (!(await RunVoice(VoiceUiIntent.For(visible, UiAction.LeaveVoice) with { TargetRoom = previous })).Success) return;
        }
        var current = OnlineState;
        if (current.AuthEpoch != epoch || current.Call.RingKey != null || current.Voice.Room != null) return;
        ShowVoicePage(SocialPage.Voice);
        await RunVoice(VoiceUiIntent.For(current, UiAction.JoinVoice) with { TargetRoom = target });
    }

    private async Task StartOnlineCall()
    {
        if (voiceSurface is not { Selected: { Kind: ConversationKind.Direct } direct } visible ||
            !IsRenderedVoiceCurrent(visible) || OnlineState.Selected != direct) return;
        var result = await RunVoice(VoiceUiIntent.For(visible, UiAction.StartCall) with { PeerId = direct.Id });
        if (result.Success && !closed && OnlineState.AuthEpoch == visible.AuthEpoch &&
            (OnlineState.Selected == visible.Selected && socialPage == SocialPage.Chat)) ShowVoicePage(SocialPage.Call);
    }

    private async void OnlineAcceptClick(object sender, RoutedEventArgs args)
    {
        if (voiceSurface is not { } visible || !IsRenderedVoiceCurrent(visible) ||
            visible.Call.RingKey is not < 0 || visible.Call.RingKey != OnlineState.Call.RingKey) return;
        if (visible.Voice.Room is { } previous)
        {
            if (previous.SpaceId.StartsWith('-') || visible.Call.Phase != CallPhase.Incoming) return;
            var confirm = Dialog("Принять звонок?", Label("Alo выйдет из голосового канала перед звонком."), "Принять");
            if (await ShowOnlineDialog(confirm) != ContentDialogResult.Primary || closed ||
                !IsRenderedVoiceCurrent(visible) || OnlineState.Call.RingKey != visible.Call.RingKey) return;
            if (!(await RunVoice(VoiceUiIntent.For(visible, UiAction.LeaveVoice) with { TargetRoom = previous })).Success) return;
        }
        var current = OnlineState;
        if (current.AuthEpoch != visible.AuthEpoch || current.Call.RingKey != visible.Call.RingKey || current.Voice.Room != null) return;
        await RunVoice(VoiceUiIntent.For(current, UiAction.AcceptCall) with { RingKey = current.Call.RingKey });
    }

    private async void OnlineEndClick(object sender, RoutedEventArgs args)
    {
        if (voiceSurface is not { Call.RingKey: < 0 } visible) return;
        var action = visible.Call.Phase == CallPhase.Incoming ? UiAction.DeclineCall : UiAction.EndCall;
        await RunVoice(VoiceUiIntent.For(visible, action) with { RingKey = visible.Call.RingKey });
    }

    private Task OnlineLeave()
    {
        if (voiceSurface is not { Voice.Room: { } room } visible) return Task.CompletedTask;
        return room.SpaceId.StartsWith('-')
            ? RunVoice(VoiceUiIntent.For(visible, UiAction.EndCall) with { RingKey = visible.Call.RingKey })
            : RunVoice(VoiceUiIntent.For(visible, UiAction.LeaveVoice) with { TargetRoom = room });
    }

    private void ShowVoicePage(SocialPage page)
    {
        if (closed || accountPanel) return;
        socialPage = page;
        ApplyAuthorization(OnlineState);
        FrameworkElement element = page switch
        { SocialPage.Voice => OnlineVoiceView, SocialPage.Stream => OnlineStreamDock, _ => OnlineVoiceView.Visibility == Visibility.Visible ? OnlineVoiceView : DirectCallView };
        voiceTransition?.Stop();
        if (!settings.Motion || !voiceMotion.AnimationsEnabled) return;
        var fade = new DoubleAnimation { From = 0.75, To = 1, Duration = new Duration(TimeSpan.FromMilliseconds(140)) };
        Storyboard.SetTarget(fade, element);
        Storyboard.SetTargetProperty(fade, "Opacity");
        voiceTransition = new Storyboard();
        voiceTransition.Children.Add(fade);
        voiceTransition.Begin();
    }

    private void OpenVoicePanelClick(object sender, RoutedEventArgs args) =>
        ShowVoicePage(voiceSurface?.Voice.Room?.SpaceId.StartsWith('-') == true ? SocialPage.Call : SocialPage.Voice);

    private void BackFromVoiceClick(object sender, RoutedEventArgs args)
    {
        socialPage = SocialPage.Chat;
        ApplyAuthorization(OnlineState);
    }

    private void ClosePeerMenu()
    {
        var flyout = peerMenu;
        peerMenu = null;
        peerMenuRow = null;
        peerAnchor = null;
        flyout?.Hide();
    }

    private void VoiceRowUnloaded(object sender, RoutedEventArgs args)
    {
        if (ReferenceEquals(sender, peerAnchor)) ClosePeerMenu();
    }

    private void OnlinePeerClick(object? sender, VoiceRowVisual row)
    {
        if (sender is not ParticipantRow anchor || anchor.OnlineVisual != row || voiceSurface is not { } visible ||
            !IsRenderedVoiceCurrent(visible)) return;
        ClosePeerMenu();
        var body = new StackPanel { Spacing = 10, MinWidth = 210, MaxWidth = 290 };
        body.Children.Add(new TextBlock { Text = row.Name, Style = (Style)Application.Current.Resources["AloName"], TextWrapping = TextWrapping.Wrap });
        var flyout = new Flyout { Content = body };
        peerMenu = flyout;
        peerMenuRow = row;
        peerAnchor = anchor;
        flyout.Closed += (_, _) => { if (ReferenceEquals(peerMenu, flyout)) { peerMenu = null; peerMenuRow = null; peerAnchor = null; } };
        if (!row.Self && visible.Voice.Peers.FirstOrDefault(peer => peer.Id == row.Id) is
            { Sharing: true, BroadcastId: { } broadcast, Connection: "connected", WatchSupported: true })
        {
            var watch = new Button { Content = "Смотреть трансляцию", Style = (Style)Application.Current.Resources["AloPrimaryButton"] };
            watch.Click += async (_, _) =>
            {
                if (!ReferenceEquals(peerMenu, flyout) || !IsRenderedVoiceCurrent(visible)) return;
                ClosePeerMenu();
                await WatchOnline(visible, row.Id, broadcast);
            };
            body.Children.Add(watch);
        }
        if (row.CanSetVolume && row.Volume is double value)
        {
            var level = new Slider { Header = "Громкость участника, %", Minimum = 0, Maximum = visible.Capabilities.MaxPeerVolume,
                Style = (Style)Application.Current.Resources["AloSlider"],
                StepFrequency = 1, Value = value };
            var amount = Label($"{value:0}%");
            level.ValueChanged += (_, args) => amount.Text = $"{args.NewValue:0}%";
            body.Children.Add(level);
            body.Children.Add(amount);
            var apply = new Button { Content = "Применить громкость", Style = (Style)Application.Current.Resources["AloPrimaryButton"] };
            apply.Click += async (_, _) =>
            {
                if (!ReferenceEquals(peerMenu, flyout) || VoiceUiPolicy.SetLevel(OnlineState, row, level.Value) is not { } intent) return;
                ClosePeerMenu();
                if (!(await RunVoice(intent)).Success || closed || !intent.IsCurrent(OnlineState)) return;
                var next = settings.Copy();
                next.Peers[row.Id] = next.Levels(row.Id) with { Voice = level.Value };
                Persist(next);
            };
            body.Children.Add(apply);
        }
        else if (!row.Self)
            body.Children.Add(Label("Громкость доступна после подключения участника."));
        if (row.Self || visible.Contacts.Any(contact => contact.Id == row.Id && contact.Relationship == Relationship.Friend))
        {
            var open = new Button { Content = row.Self ? "Мой профиль" : "Открыть переписку", Style = (Style)Application.Current.Resources["AloButton"] };
            open.Click += (_, _) =>
            {
                if (!ReferenceEquals(peerMenu, flyout) || !IsRenderedVoiceCurrent(visible)) return;
                ClosePeerMenu();
                if (row.Self) ShowOnlineAccount();
                else if (OnlineState.Contacts.Any(contact => contact.Id == row.Id && contact.Relationship == Relationship.Friend))
                    OpenOnlineConversation(new(ConversationKind.Direct, row.Id));
            };
            body.Children.Add(open);
        }
        flyout.ShowAt(anchor);
    }
}
