using System.Collections.Immutable;
using Alo.Client.Models;
using Alo.Client.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Alo.Client;

public sealed partial class MainWindow
{
    private ConversationKey? searchConversation;
    private CancellationTokenSource? onlineTyping;

    private void ResetOnlineDraft()
    {
        CancelOnlineTyping();
        SetOnlineComposer("");
        ClearOnlineReply();
        lastTyping = long.MinValue;
        revealMessage = null;
    }

    private void CancelOnlineTyping()
    {
        var pending = onlineTyping;
        onlineTyping = null;
        pending?.Cancel();
    }

    private void SetOnlineComposer(string value)
    {
        changingComposer = true;
        Composer.Text = value;
        changingComposer = false;
        draftRevision++;
    }

    private void ClearOnlineReply()
    {
        onlineReply = null;
        draftRevision++;
        ReplyBar.Visibility = Visibility.Collapsed;
    }

    private async void OnlineComposerChanged(object sender, TextChangedEventArgs args)
    {
        if (changingComposer) return;
        draftRevision++;
        if (!Composer.FocusState.Equals(FocusState.Unfocused) &&
            OnlineState.Selected is { Kind: ConversationKind.Channel } key && socialPage == SocialPage.Chat &&
            !string.IsNullOrWhiteSpace(Composer.Text) && SocialReady)
        {
            long now = Environment.TickCount64;
            if (lastTyping != long.MinValue && now - lastTyping < 2000) return;
            lastTyping = now;
            CancelOnlineTyping();
            using var pending = new CancellationTokenSource();
            onlineTyping = pending;
            try { await OnlineCommand(new(UiAction.Typing, Conversation: key), quiet: true, cancellationToken: pending.Token); }
            finally { if (ReferenceEquals(onlineTyping, pending)) onlineTyping = null; }
        }
    }

    private async Task SendOnlineText()
    {
        var text = Composer.Text.Trim();
        if (text.Length == 0 || !SocialReady || OnlineState.Selected is not { } key) return;
        var intent = CaptureSocialIntent();
        long revision = draftRevision;
        var request = new UiRequest(UiAction.SendMessage, Text: text, Conversation: key, Reply: onlineReply);
        var result = await OnlineCommand(request);
        if (!closed && result.Success && revision == draftRevision && intent.IsCurrent(OnlineState, socialIntent))
        {
            SetOnlineComposer("");
            ClearOnlineReply();
        }
    }

    private async Task SendOnlineMarker()
    {
        if (!SocialReady || OnlineState.Selected is not { } key) return;
        var intent = CaptureSocialIntent();
        long revision = draftRevision;
        var picker = new StackPanel { Spacing = 8 };
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var rows = new StackPanel { Spacing = 6 };
        picker.Children.Add(tabs);
        picker.Children.Add(new ScrollViewer { Content = rows, MaxHeight = 290 });
        var dialog = Dialog("Эмодзи и стикеры Alo", picker);
        UiRequest? selected = null;
        void ShowMarkers(bool sticker)
        {
            rows.Children.Clear();
            var dir = sticker ? "Stickers" : "Emoji";
            var ids = sticker ? SocialState.StickerIds : SocialState.EmojiIds;
            foreach (var group in ids.Chunk(5))
            {
                var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                foreach (var id in group)
                {
                    var button = new Button { Content = new Image { Source = ImageFrom($"{dir}/{id}.png"), Width = 36, Height = 36 } };
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, id);
                    ToolTipService.SetToolTip(button, id);
                    button.Click += (_, _) =>
                    {
                        selected = new(sticker ? UiAction.SendSticker : UiAction.SendMessage, Conversation: key,
                            Reply: onlineReply, Emoji: sticker ? null : id, Sticker: sticker ? id : null);
                        dialog.Hide();
                    };
                    line.Children.Add(button);
                }
                rows.Children.Add(line);
            }
        }
        tabs.Children.Add(ActionButton("Эмодзи Alo", () => ShowMarkers(false)));
        tabs.Children.Add(ActionButton("Стикеры Alo", () => ShowMarkers(true)));
        ShowMarkers(false);
        await ShowOnlineDialog(dialog);
        if (selected == null || !intent.IsCurrent(OnlineState, socialIntent)) return;
        var result = await OnlineCommand(selected);
        if (!closed && result.Success && revision == draftRevision && intent.IsCurrent(OnlineState, socialIntent))
            ClearOnlineReply();
    }

    private void RenderOnlineHistory(AppSnapshot snapshot, CommunitySnapshot? space)
    {
        bool follow = renderedSocial?.Selected != snapshot.Selected ||
            ChatScroll.VerticalOffset >= ChatScroll.ScrollableHeight - 40;
        Messages.Children.Clear();
        onlineRows.Clear();
        Welcome.Text = snapshot.Selected.HasValue ? ConversationTitle(snapshot, space) : space?.Owner == null && space != null
            ? "Загрузка каналов…" : space != null ? "Выберите текстовый канал"
            : snapshot.Communities.IsEmpty ? "У вас пока нет сообществ" : "Выберите сообщество";
        if (space?.Owner != null && snapshot.Selected == null && !space.Rooms.Any(room => !room.Voice))
            Welcome.Text = "В сообществе пока нет текстовых каналов";
        if (snapshot.Selected is not { } key) { HistoryIntro.Text = ""; return; }
        if (!snapshot.Histories.TryGetValue(key, out var history)) { HistoryIntro.Text = "Загрузка сообщений…"; return; }
        PruneFilePreviews(history);
        HistoryIntro.Text = history.IsEmpty ? "Пока нет сообщений" : "Последние сообщения";
        foreach (var message in history)
        {
            var row = new StackPanel { Spacing = 5, Padding = new Thickness(10, 4, 10, 4) };
            var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            heading.Children.Add(Label(message.Who, "AloMessageName"));
            if (message.TimestampUtc is { } time) heading.Children.Add(Label(time.ToLocalTime().ToString("HH:mm")));
            row.Children.Add(heading);
            if (message.QuoteText is { } quote) row.Children.Add(Label("↳ " + quote));
            var asset = message.Emoji is { } emoji ? $"Emoji/{emoji}.png" :
                message.Sticker is { } sticker ? $"Stickers/{sticker}.png" : null;
            if (asset != null)
            {
                var visual = new Image { Source = ImageFrom(asset), Width = message.Sticker != null ? 96 : 32,
                    HorizontalAlignment = HorizontalAlignment.Left };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(visual, "Сообщение: " + (message.Sticker ?? message.Emoji));
                row.Children.Add(visual);
            }
            else if (message.Attachment is { } attachment)
                row.Children.Add(OnlineAttachmentCard(message.Key, attachment));
            else row.Children.Add(new TextBlock { Text = message.Text, TextWrapping = TextWrapping.Wrap, Foreground = B("AloText") });
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            actions.Children.Add(ActionButton("Ответить", () =>
            {
                if (OnlineState.Selected != message.Key.Conversation) return;
                onlineReply = message.Key;
                draftRevision++;
                ReplyLabel.Text = "Ответ " + message.Who + ": " + Short(message.Text);
                ReplyBar.Visibility = Visibility.Visible;
                Composer.Focus(FocusState.Programmatic);
            }));
            var reaction = ActionButton(message.Likes is > 0 ? $"♥ {message.Likes}" : "♡",
                async () => await OnlineCommand(new(UiAction.React, Enabled: message.Liked != true, Message: message.Key)));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(reaction, message.Likes is > 0 ? $"Сердце, {message.Likes}" : "Поставить сердце");
            if (message.Liked == true) reaction.Foreground = B("AloAccent");
            reaction.IsEnabled = message.Liked.HasValue;
            actions.Children.Add(reaction);
            if (key.Kind == ConversationKind.Channel && message.AuthorId == snapshot.Account?.SelfId)
                actions.Children.Add(ActionButton("Удалить", async () =>
                {
                    var intent = CaptureSocialIntent();
                    if (await ShowOnlineDialog(Dialog("Удалить сообщение?", Label(Short(message.Text)), "Удалить"))
                        == ContentDialogResult.Primary && intent.IsCurrent(OnlineState, socialIntent))
                        await OnlineCommand(new(UiAction.DeleteMessage, Message: message.Key));
                }));
            row.Children.Add(actions);
            Messages.Children.Add(row);
            onlineRows[message.Key] = row;
        }
        if (revealMessage is { } target && onlineRows.TryGetValue(target, out var scrollTarget))
        {
            scrollTarget.StartBringIntoView();
            revealMessage = null;
        }
        else if (follow && Messages.Children.LastOrDefault() is FrameworkElement last)
            last.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 1, AnimationDesired = false });
    }

    private void searchReset()
    {
        searchConversation = null;
        SearchRows.Children.Clear();
        queryRevision++;
    }

    private void ShowOnlineSearch()
    {
        var key = OnlineState.Selected;
        var sid = OnlineState.SelectedSpaceId;
        if (sid == null && key?.Kind != ConversationKind.Direct) return;
        ChangeSocialPage(SocialPage.Search, sid, null);
        searchConversation = key;
        SearchInput.Header = key?.Kind == ConversationKind.Direct
            ? "Поиск в загруженных сообщениях (до 100)" : "Поиск по сообщениям сообщества";
        SearchInput.Focus(FocusState.Programmatic);
    }

    private async Task SearchOnline()
    {
        var text = SearchInput.Text.Trim();
        if (text.Length == 0) return;
        long query = ++queryRevision;
        var intent = CaptureSocialIntent();
        ImmutableArray<SearchHit>? hits;
        if (searchConversation is { Kind: ConversationKind.Direct } direct)
            hits = OnlineState.Histories.TryGetValue(direct, out var history)
                ? history.Where(item => item.Text.Contains(text, StringComparison.OrdinalIgnoreCase))
                    .Select(item => new SearchHit(item.Key, "Личная переписка", item.Who, item.Text)).ToImmutableArray()
                : [];
        else
            hits = (await OnlineCommand(new(UiAction.Search, TargetId: intent.Space, Text: text))).SearchHits;
        if (closed || hits == null || query != queryRevision || !intent.IsCurrent(OnlineState, socialIntent)) return;
        SearchRows.Children.Clear();
        foreach (var item in hits.Value)
            SearchRows.Children.Add(NavButton($"{item.Channel} · {item.Who} — {Short(item.Body)}", false,
                async () => await OpenSearchHit(item, intent, query)));
        if (hits.Value.IsEmpty) SearchRows.Children.Add(Label("Ничего не найдено"));
    }

    private async Task OpenSearchHit(SearchHit hit, UiIntent intent, long query)
    {
        if (!intent.IsCurrent(OnlineState, socialIntent) || query != queryRevision) return;
        if (OnlineState.Histories.TryGetValue(hit.Key.Conversation, out var history)
            && history.Any(item => item.Key == hit.Key))
        {
            OpenOnlineConversation(hit.Key.Conversation);
            if (onlineRows.TryGetValue(hit.Key, out var row)) row.StartBringIntoView();
            else revealMessage = hit.Key;
            return;
        }
        if (hit.Key.Conversation.Kind != ConversationKind.Channel) return;
        var result = await OnlineCommand(new(UiAction.ReadSearchContext, Message: hit.Key));
        if (result.SearchContext is not { } context || closed || query != queryRevision || !intent.IsCurrent(OnlineState, socialIntent)) return;
        SearchRows.Children.Clear();
        SearchRows.Children.Add(Label("Контекст найденного сообщения", "AloSection"));
        foreach (var line in context)
            SearchRows.Children.Add(new TextBlock { Text = line.Who + " — " + line.Body, TextWrapping = TextWrapping.Wrap, Foreground = B("AloText") });
        SearchRows.Children.Add(ActionButton("Открыть канал", () => OpenOnlineConversation(hit.Key.Conversation)));
    }

    private void ShowOnlineFriends() => ChangeSocialPage(SocialPage.Friends, OnlineState.SelectedSpaceId, null);

    private void SelectOnlineFriendFilter() => onlineFriendFilter?.Focus(FocusState.Programmatic);

    private void RenderOnlineFriends(AppSnapshot state)
    {
        FriendsRows.Children.Clear();
        IncomingRows.Children.Clear();
        OutgoingRows.Children.Clear();
        var filter = onlineFriendFilter?.Text ?? "";
        foreach (var contact in state.Contacts.Where(item => item.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)))
        {
            var (group, description, action, title) = contact.Relationship switch
            {
                Relationship.Friend => (FriendsRows, "Друг", UiAction.RemoveFriend, "Удалить из друзей"),
                Relationship.Received => (IncomingRows, "Входящая заявка", UiAction.DeclineFriend, "Отклонить"),
                Relationship.Sent => (OutgoingRows, "Исходящая заявка", UiAction.CancelFriendRequest, "Отменить заявку"),
                Relationship.New => (FriendsRows, "Общее сообщество", UiAction.SendFriendRequest, "Отправить заявку"),
                _ => (FriendsRows, "Связь неизвестна", (UiAction?)null, "")
            };
            var card = ContactCard(contact.Name, description + " · Присутствие неизвестно");
            if (contact.Relationship == Relationship.Friend)
                card.Children.Add(ActionButton("Написать", () => OpenOnlineConversation(new(ConversationKind.Direct, contact.Id)), true));
            if (contact.Relationship == Relationship.Received)
                card.Children.Add(ActionButton("Принять", async () => await OnlineCommand(new(UiAction.AcceptFriend, TargetId: contact.Id)), true));
            if (action.HasValue)
                card.Children.Add(ActionButton(title, async () =>
                {
                    var intent = CaptureSocialIntent();
                    if (action == UiAction.RemoveFriend && await ShowOnlineDialog(Dialog("Удалить из друзей?", Label(contact.Name), "Удалить"))
                        != ContentDialogResult.Primary) return;
                    if (intent.IsCurrent(OnlineState, socialIntent))
                        await OnlineCommand(new(action.Value, TargetId: contact.Id));
                }));
            group.Children.Add(card);
        }
        if (FriendsRows.Children.Count == 0) FriendsRows.Children.Add(Label("В этом списке пока нет контактов"));
    }
}
