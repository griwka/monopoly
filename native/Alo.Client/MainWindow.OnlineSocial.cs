using Microsoft.UI.Xaml.Media;
using Alo.Client.Models;
using Alo.Client.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace Alo.Client;

public sealed partial class MainWindow
{
    private enum SocialPage { Chat, Friends, Search, Voice, Call, Stream }
    private SocialPage socialPage;
    private bool accountPanel;
    private bool onlineDialogOpen;
    private long socialEpoch = -1;
    private long socialIntent;
    private long draftRevision;
    private long queryRevision;
    private bool changingComposer;
    private bool skipChannelAutoselect;
    private long lastTyping = long.MinValue;
    private string? pendingSpace;
    private long pendingSpaceIntent;
    private ConversationKey? suspendedConversation;
    private MessageKey? onlineReply;
    private MessageKey? revealMessage;
    private readonly Dictionary<MessageKey, FrameworkElement> onlineRows = new();
    private AppSnapshot? renderedSocial;
    private TextBox? onlineFriendFilter;
    private readonly SocialSoundCursor soundCursor = new();
    private static bool SocialSoundsEnabled => Environment.GetEnvironmentVariable("ALO_M05_MUTE_TEST_SOUNDS") != "1"
        || App.TestPort == null;

    private ImageSource? chatHeaderIcon;
    private ImageSource OnlineChatHeaderIcon => chatHeaderIcon ??= ImageFrom("Icons/01-interface/text-channel.png");
    private AppSnapshot OnlineState => authorization!.Coordinator.Snapshot;
    private CommunitySnapshot? OnlineCommunity => OnlineState.Communities.FirstOrDefault(x => x.Id == OnlineState.SelectedSpaceId);
    private bool SocialReady => authorization is { CanUseSocial: true } && !authAction && !accountPanel;

    private void InitializeOnlineSocial()
    {
        authorization!.SocialAccessChanged += RefreshSocialAccess;
        MemberRows.Children.Clear();
        HeaderCallButton.IsEnabled = false;
        InitializeOnlineVoice();
        AttachmentButton.IsEnabled = false;
        InitializeFileShelf();
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(OnlineInviteButton, "Пригласить друзей");
        SendButton.Content = new SymbolIcon(Symbol.Send) { Foreground = B("AloAccentInk") };
        DemoDateDivider.Visibility = Visibility.Collapsed;
        HistoryIntro.Text = "";
        VoicePanel.Visibility = CallControls.Visibility = ResumeCallButton.Visibility = Visibility.Collapsed;
        SearchInput.MaxLength = 160;
        Composer.MaxLength = 4000;
        Composer.TextChanged += OnlineComposerChanged;
        SearchInput.TextChanged += (_, _) => queryRevision++;
        Root.SizeChanged += (_, _) => Layout();
        AddFriendButton.Content = "Найти среди контактов";
        onlineFriendFilter = new TextBox { PlaceholderText = "Фильтр по имени" };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(onlineFriendFilter, "Фильтр по имени");
        onlineFriendFilter.TextChanged += (_, _) => RenderOnlineFriends(OnlineState);
        FriendsContent.Children.Insert(FriendsContent.Children.IndexOf(AddFriendButton) + 1, onlineFriendFilter);
    }

    private void RefreshSocialAccess() => DispatcherQueue.TryEnqueue(() =>
    {
        if (!closed) ApplyAuthorization(OnlineState);
    });

    private void ApplyOnlineSocial(AppSnapshot snapshot, bool visible)
    {
        if (socialEpoch != snapshot.AuthEpoch)
        {
            ClearFileShelf();
            ResetOnlineVoice();
            socialEpoch = snapshot.AuthEpoch;
            socialIntent++;
            searchReset();
            pendingSpace = null;
            suspendedConversation = null;
            accountPanel = false;
            socialPage = SocialPage.Chat;
            ResetOnlineDraft();
            renderedSocial = null;
        }
        if (!visible || snapshot.Account is not { } account) return;
        if (pendingSpace != null && pendingSpaceIntent == socialIntent &&
            snapshot.Communities.Any(space => space.Id == pendingSpace))
        {
            var target = pendingSpace;
            pendingSpace = null;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!closed && socialEpoch == OnlineState.AuthEpoch && pendingSpaceIntent == socialIntent)
                    OpenOnlineSpace(target);
            });
        }

        var prior = renderedSocial;
        bool selectionChanged = prior?.Selected != snapshot.Selected;
        if (selectionChanged) ResetOnlineDraft();
        var space = snapshot.Communities.FirstOrDefault(x => x.Id == snapshot.SelectedSpaceId);
        if (socialPage == SocialPage.Chat && !skipChannelAutoselect && snapshot.Selected == null &&
            space?.Owner != null && space.Rooms.FirstOrDefault(room => !room.Voice) is { } first)
        {
            var intent = CaptureSocialIntent();
            DispatcherQueue.TryEnqueue(() =>
            {
                if (intent.IsCurrent(OnlineState, socialIntent) && !closed && socialPage == SocialPage.Chat)
                    OpenOnlineConversation(new(ConversationKind.Channel, first.Id, space.Id));
            });
        }
        ChatView.Visibility = socialPage == SocialPage.Chat ? Visibility.Visible : Visibility.Collapsed;
        SearchView.Visibility = socialPage == SocialPage.Search ? Visibility.Visible : Visibility.Collapsed;
        FriendsView.Visibility = socialPage == SocialPage.Friends ? Visibility.Visible : Visibility.Collapsed;
        BottomName.Text = account.Profile.Name;
        BottomAvatar.Source = ImageFrom("Avatars/" + (account.Profile.Avatar ?? "classic") + ".png");
        HeaderTitle.Text = socialPage switch
        {
            SocialPage.Friends => "Друзья",
            SocialPage.Search => "Поиск сообщений",
            SocialPage.Voice => "Голосовой канал",
            SocialPage.Call => "Личный звонок",
            SocialPage.Stream => "Трансляция",
            _ => ConversationTitle(snapshot, space)
        };
        HeaderIcon.Source = socialPage is SocialPage.Voice or SocialPage.Call ? VoiceIcon("participants") : OnlineChatHeaderIcon;
        HeaderSub.Text = snapshot.Connection == ConnectionPhase.Online ? space?.Name ?? "" : "Нет связи с сервером";
        Composer.PlaceholderText = snapshot.Selected.HasValue ? "Написать сообщение" : "Выберите переписку";
        HeaderSearchButton.IsEnabled = space != null || snapshot.Selected?.Kind == ConversationKind.Direct;
        OnlineInviteButton.IsEnabled = space?.Owner != null && SocialReady;
        CommunitySettingsButton.Visibility = AddChannelButton.Visibility = space?.Owner == true ? Visibility.Visible : Visibility.Collapsed;
        CommunitySettingsButton.IsEnabled = AddChannelButton.IsEnabled = SocialReady;
        Composer.IsEnabled = SendButton.IsEnabled = EmojiButton.IsEnabled =
            snapshot.Selected.HasValue && socialPage == SocialPage.Chat && snapshot.Connection == ConnectionPhase.Online;
        if (!SocialReady)
            SendButton.IsEnabled = EmojiButton.IsEnabled = false;
        AttachmentButton.IsEnabled = SocialReady && snapshot.Selected.HasValue && socialPage == SocialPage.Chat;
        TypingLabel.Text = snapshot.TypingNames is { IsEmpty: false } typing ? string.Join(", ", typing) + " печатает…" : "";
        TypingLabel.Visibility = TypingLabel.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

        if (prior == null || selectionChanged || prior.SelectedSpaceId != snapshot.SelectedSpaceId ||
            prior.Communities != snapshot.Communities || prior.Contacts != snapshot.Contacts ||
            prior.UnreadDirect != snapshot.UnreadDirect || prior.Connection != snapshot.Connection || prior.Voice.Room != snapshot.Voice.Room)
            RenderOnlineNavigation(snapshot, space);
        if (prior == null || prior.SelectedSpaceId != snapshot.SelectedSpaceId || prior.SelectedMembers != snapshot.SelectedMembers)
            RenderOnlineMembers(snapshot, space);
        if (socialPage == SocialPage.Friends && (prior == null || prior.Contacts != snapshot.Contacts ||
            prior.Connection != snapshot.Connection))
            RenderOnlineFriends(snapshot);
        if (socialPage == SocialPage.Chat && (prior == null || selectionChanged || prior.Histories != snapshot.Histories
            || prior.SelectedSpaceId != snapshot.SelectedSpaceId || prior.Communities != snapshot.Communities))
            RenderOnlineHistory(snapshot, space);

        RenderOnlineVoice(snapshot);
        renderedSocial = snapshot;
    }

    private static string ConversationTitle(AppSnapshot snapshot, CommunitySnapshot? space) => snapshot.Selected switch
    {
        { Kind: ConversationKind.Direct } key => snapshot.Contacts.FirstOrDefault(x => x.Id == key.Id)?.Name ?? "Личная переписка",
        { Kind: ConversationKind.Channel } key => "# " + (space?.Rooms.FirstOrDefault(x => x.Id == key.Id)?.Name ?? ""),
        _ => space?.Name ?? "Ваши сообщества"
    };

    private async Task<ContentDialogResult> ShowOnlineDialog(ContentDialog dialog)
    {
        if (closed || onlineDialogOpen) return ContentDialogResult.None;
        dialog.RequestedTheme = Root.RequestedTheme;
        dialog.Background = B("AloSidebar");
        dialog.BorderBrush = B("AloLine");
        dialog.PrimaryButtonStyle = (Style)Application.Current.Resources["AloPrimaryButton"];
        dialog.CloseButtonStyle = (Style)Application.Current.Resources["AloButton"];
        dialog.SecondaryButtonStyle = dialog.CloseButtonStyle;
        onlineDialogOpen = true;
        var dismissed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnClosed(ContentDialog sender, ContentDialogClosedEventArgs args) => dismissed.TrySetResult();
        dialog.Closed += OnClosed;
        try
        {
            var result = await dialog.ShowAsync();
            await dismissed.Task;
            return result;
        }
        finally
        {
            dialog.Closed -= OnClosed;
            onlineDialogOpen = false;
        }
    }

    private async Task<string?> AskOnline(string title, string header)
    {
        var value = new TextBox { Header = header, MinWidth = 260 };
        var result = await ShowOnlineDialog(Dialog(title, value, "Подтвердить"));
        return result == ContentDialogResult.Primary ? value.Text.Trim() : null;
    }

    private void RenderOnlineNavigation(AppSnapshot snapshot, CommunitySnapshot? space)
    {
        CommunityName.Text = space?.Name ?? "Ваши сообщества";
        CommunityRole.Text = space?.Owner switch { true => "Владелец сообщества", false => "Участник сообщества", _ => "" };
        CommunityRail.Children.Clear();
        foreach (var item in snapshot.Communities)
        {
            var button = NavButton(string.Concat(item.Name.EnumerateRunes().Take(2)), item.Id == space?.Id, () => OpenOnlineSpace(item.Id));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, item.Name);
            ToolTipService.SetToolTip(button, item.Name);
            CommunityRail.Children.Add(button);
        }
        TextChannelList.Children.Clear();
        VoiceChannelList.Children.Clear();
        VoiceChannelsBelow.Children.Clear();
        var voiceList = VoiceChannelList;
        if (space?.Owner != null)
        {
            foreach (var room in space.Rooms)
            {
                var key = new ConversationKey(ConversationKind.Channel, room.Id, space.Id);
                if (room.Voice)
                {
                    var voiceKey = new VoiceRoomKey(space.Id, room.Id);
                    var button = NavButton(room.Name, snapshot.Voice.Room == voiceKey,
                        async () => await JoinOnlineChannel(voiceKey, snapshot.AuthEpoch));
                    button.IsEnabled = snapshot.Connection == ConnectionPhase.Online;
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, "Голосовой канал " + room.Name);
                    if (button.Content is TextBlock title)
                    {
                        var layout = new Grid { ColumnSpacing = 9 };
                        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                        layout.ColumnDefinitions.Add(new ColumnDefinition());
                        layout.Children.Add(new Image { Width = 18, Source = VoiceIcon("volume") });
                        Grid.SetColumn(title, 1);
                        button.Content = layout;
                        layout.Children.Add(title);
                    }
                    voiceList.Children.Add(button);
                    if (snapshot.Voice.Room == voiceKey) voiceList = VoiceChannelsBelow;
                }
                else TextChannelList.Children.Add(NavButton("# " + room.Name, snapshot.Selected == key,
                    () => OpenOnlineConversation(key)));
            }
        }
        DmHeading.Text = snapshot.UnreadDirect is > 0 and var count ? $"Личные сообщения · {count}" : "Личные сообщения";
        DmList.Children.Clear();
        foreach (var contact in snapshot.Contacts.Where(item => item.Relationship == Relationship.Friend))
        {
            var key = new ConversationKey(ConversationKind.Direct, contact.Id);
            DmList.Children.Add(NavButton(contact.Name, snapshot.Selected == key, () => OpenOnlineConversation(key)));
        }
    }

    private void RenderOnlineMembers(AppSnapshot snapshot, CommunitySnapshot? space)
    {
        MemberRows.Children.Clear();
        if (space == null) return;
        MemberRows.Children.Add(Label("Участники", "AloSection"));
        if (snapshot.SelectedMembers is not { } list)
        {
            MemberRows.Children.Add(Label("Загрузка участников…"));
            return;
        }
        foreach (var member in list)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new Image { Width = 24, Height = 24, Source = ImageFrom("Avatars/" + (member.Avatar ?? "classic") + ".png") });
            var line = Label(member.Name, "AloName");
            ToolTipService.SetToolTip(line, member.Online switch { true => "В сети", false => "Не в сети", _ => "Присутствие неизвестно" });
            row.Children.Add(line);
            MemberRows.Children.Add(row);
        }
    }

    private UiIntent CaptureSocialIntent() => new(OnlineState.AuthEpoch, OnlineState.Selected, OnlineState.SelectedSpaceId, socialIntent);

    private void ChangeSocialPage(SocialPage page, string? space, ConversationKey? target, bool auto = false)
    {
        ClearFilePreviews();
        socialIntent++;
        searchReset();
        pendingSpace = null;
        skipChannelAutoselect = !auto;
        socialPage = page;
        ClosePeerMenu();
        accountPanel = false;
        if (target != OnlineState.Selected) ResetOnlineDraft();
        authorization!.Coordinator.SelectConversation(space, target);
        renderedSocial = null;
        ApplyAuthorization(OnlineState);
    }

    private void OpenOnlineSpace(string id) => ChangeSocialPage(SocialPage.Chat, id, null, auto: true);
    private void OpenOnlineConversation(ConversationKey key) => ChangeSocialPage(SocialPage.Chat, key.SpaceId, key);

    private void ShowOnlineAccount()
    {
        suspendedConversation = OnlineState.Selected;
        ChangeSocialPage(SocialPage.Chat, OnlineState.SelectedSpaceId, null);
        accountPanel = true;
        ApplyAuthorization(OnlineState);
    }

    private void BackToSocialClick(object sender, RoutedEventArgs args)
    {
        if (suspendedConversation is { Kind: ConversationKind.Direct } dm &&
            !OnlineState.Contacts.Any(item => item.Id == dm.Id && item.Relationship == Relationship.Friend))
            suspendedConversation = null;
        ChangeSocialPage(SocialPage.Chat, OnlineState.SelectedSpaceId, suspendedConversation, auto: suspendedConversation == null);
        suspendedConversation = null;
    }

    private async Task<UiResult> OnlineCommand(UiRequest request, bool quiet = false, CancellationToken cancellationToken = default)
    {
        if (!SocialReady) return new(false, "Сеанс занят или недоступен.", "busy");
        var epoch = OnlineState.AuthEpoch;
        UiResult result;
        try { result = await authorization!.ExecuteSocialAsync(request, cancellationToken); }
        catch (OperationCanceledException) { return new(false, "Действие отменено.", "cancelled"); }
        catch (ObjectDisposedException) { return new(false, "Сеанс завершён.", "cancelled"); }
        finally
        {
            if (!closed && closeRequested && !authAction && authorization!.CanClose)
            {
                closeRequested = false;
                DispatcherQueue.TryEnqueue(() => { if (!closed) Close(); });
            }
        }
        if (!closed && OnlineState.AuthEpoch == epoch)
        {
            if (!quiet && !result.Success) Notify(result.Message, true);
            if (result.Success && SocialSoundsEnabled && OnlineState.Account?.ServerStatus != "Не беспокоить")
            {
                if (request.Action is UiAction.SendMessage or UiAction.SendSticker) _ = PlayEvent("message-out");
                if (request.Action == UiAction.React) _ = PlayEvent("reaction");
            }
        }
        return result;
    }

    private async Task EditOnlineCommunity(UiAction action)
    {
        if (!SocialReady) return;
        var intent = CaptureSocialIntent();
        var value = await AskOnline(action == UiAction.CreateCommunity ? "Создать сообщество" : "Вступить по коду",
            action == UiAction.CreateCommunity ? "Название" : "Код приглашения");
        if (value == null || !intent.IsCurrent(OnlineState, socialIntent)) return;
        var result = await OnlineCommand(new(action, Text: value));
        if (result.Success && result.DataId is { } id && intent.IsCurrent(OnlineState, socialIntent))
        {
            if (OnlineState.Communities.Any(item => item.Id == id)) OpenOnlineSpace(id);
            else { pendingSpace = id; pendingSpaceIntent = socialIntent; }
        }
    }

    private async Task EditOnlineChannel(ChatRoom? channel = null)
    {
        if (!SocialReady || OnlineCommunity is not { Owner: true } space) return;
        var intent = CaptureSocialIntent();
        var name = new TextBox { Header = "Название", Text = channel?.Name ?? "", MaxLength = 100 };
        var voice = new CheckBox { Content = "Голосовой канал" };
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(name);
        if (channel == null) stack.Children.Add(voice);
        if (await ShowOnlineDialog(Dialog(channel == null ? "Создать канал" : "Переименовать канал", stack, "Сохранить"))
            != ContentDialogResult.Primary || !intent.IsCurrent(OnlineState, socialIntent)) return;
        await OnlineCommand(channel == null
            ? new(UiAction.CreateChannel, TargetId: space.Id, Text: name.Text, Enabled: voice.IsChecked == true)
            : new(UiAction.RenameChannel, TargetId: space.Id, RoomId: channel.Id, Text: name.Text));
    }

    private async Task ManageOnlineCommunity()
    {
        if (!SocialReady || OnlineCommunity is not { Owner: true } space) return;
        var stamp = CaptureSocialIntent();
        var stack = new StackPanel { Spacing = 8 };
        int action = 0;
        ChatRoom? room = null;
        var dialog = Dialog("Настройки сообщества", stack, "Готово");
        stack.Children.Add(ActionButton("Переименовать сообщество", () => { action = 1; dialog.Hide(); }));
        stack.Children.Add(ActionButton("Обновить код приглашения", () => { action = 2; dialog.Hide(); }));
        foreach (var item in space.Rooms)
            stack.Children.Add(ActionButton("Переименовать " + item.Name, () => { room = item; dialog.Hide(); }));
        await ShowOnlineDialog(dialog);
        if (!stamp.IsCurrent(OnlineState, socialIntent)) return;
        if (room != null) { await EditOnlineChannel(room); return; }
        if (action == 1)
        {
            var name = await AskOnline("Переименовать сообщество", "Название");
            if (name != null && stamp.IsCurrent(OnlineState, socialIntent))
                await OnlineCommand(new(UiAction.UpdateCommunity, TargetId: space.Id, Text: name));
        }
        else if (action == 2 && await ShowOnlineDialog(Dialog("Обновить код?", Label("Предыдущий код перестанет действовать."), "Обновить"))
            == ContentDialogResult.Primary && stamp.IsCurrent(OnlineState, socialIntent))
        {
            var result = await OnlineCommand(new(UiAction.RotateInvite, TargetId: space.Id));
            if (result.Success && stamp.IsCurrent(OnlineState, socialIntent)) await ShowOnlineInvite();
        }
    }

    private async Task ShowOnlineInvite()
    {
        if (!SocialReady || OnlineCommunity is not { Owner: not null } space) return;
        var stamp = CaptureSocialIntent();
        var result = await OnlineCommand(new(UiAction.Invite, TargetId: space.Id));
        if (result.InviteCode is not { } code || !stamp.IsCurrent(OnlineState, socialIntent)) return;
        var field = new TextBox { Text = code, IsReadOnly = true, Header = "Код приглашения" };
        if (await ShowOnlineDialog(Dialog("Пригласить участника", field, "Скопировать")) != ContentDialogResult.Primary)
            return;
        var data = new DataPackage();
        data.SetText(code);
        Clipboard.SetContent(data);
    }

}
