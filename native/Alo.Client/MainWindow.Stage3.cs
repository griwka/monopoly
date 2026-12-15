using Alo.Client.Models;
using Alo.Client.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.ApplicationModel.DataTransfer;

namespace Alo.Client;

public sealed partial class MainWindow
{
    private string? replyId, selectedEmoji;
    private readonly Dictionary<string,FrameworkElement> messageRows = new();
    private int typingGeneration;
    private static string[] EmojiNames => SocialState.EmojiIds;
    private static string[] StickerNames => SocialState.StickerIds;
    private static Style S(string name) => (Style)Application.Current.Resources[name];
    private static TextBlock Label(string text, string style="AloMutedText") => new(){Text=text,Style=S(style),TextWrapping=TextWrapping.Wrap};
    private Button ActionButton(string text, Action action, bool primary=false)
    {
        var b=new Button{Content=text,Style=S(primary?"AloPrimaryButton":"AloButton"),HorizontalAlignment=HorizontalAlignment.Left};
        b.Click+=(_,_)=>action();return b;
    }
    private void HideSocialViews(){FriendsView.Visibility=DirectCallView.Visibility=SearchView.Visibility=Microsoft.UI.Xaml.Visibility.Collapsed;}
    private void ShowSocial(FrameworkElement view,string title,string subtitle,string icon)
    {
        RestoreWatchLayout();HideSocialViews();ChatView.Visibility=VoiceView.Visibility=ProfileView.Visibility=CallControls.Visibility=Microsoft.UI.Xaml.Visibility.Collapsed;
        view.Visibility=Microsoft.UI.Xaml.Visibility.Visible;HeaderTitle.Text=title;HeaderSub.Text=subtitle;HeaderIcon.Source=ImageFrom("Icons/01-interface/"+icon+".png");RefreshNavigation();
    }
    private async void NicknameClick(object sender,RoutedEventArgs e)=>await Authenticate(false);
    private async void PasswordClick(object sender,RoutedEventArgs e)=>await Authenticate(true);
    private async Task Authenticate(bool password)
    {
        if (authorization != null) { await AuthenticateOnline(password); return; }
        if(busy)return;busy=true;AuthError.IsOpen=false;AuthProgress.Visibility=Microsoft.UI.Xaml.Visibility.Visible;NicknameButton.IsEnabled=PasswordButton.IsEnabled=false;
        try {
            var r=await commands.ExecuteAsync(new(password?UiAction.SignInPassword:UiAction.SignInNickname,Text:AuthName.Text,DemoPassword:password?AuthPassword.Password:null));
            if(!r.Success){AuthError.Message=r.Message;AuthError.IsOpen=true;return;}
            RestoreDemoProfile(AuthName.Text);AuthError.Severity=InfoBarSeverity.Error;AuthPassword.Password="";RefreshProfile();AuthView.Visibility=Microsoft.UI.Xaml.Visibility.Collapsed;Shell.Visibility=Microsoft.UI.Xaml.Visibility.Visible;OpenRoom(CurrentCommunity.Rooms.First(x=>!x.Voice).Id);Notify(r.Message);
        }catch(Exception){AuthError.Message="Не удалось войти. Повторите попытку.";AuthError.IsOpen=true;}
        finally{AuthPassword.Password="";busy=false;AuthProgress.Visibility=Microsoft.UI.Xaml.Visibility.Collapsed;NicknameButton.IsEnabled=PasswordButton.IsEnabled=true;}
    }
    private async void SignOutClick(object sender,RoutedEventArgs e)
    {
        if(joined||Social.Call is {Phase:not CallPhase.Ended}){Notify("Сначала завершите разговор и показ.",true);return;}
        if(!await Run(new(UiAction.SignOut)))return;demoAccount=null;ClearReply();Composer.Text="";ResumeCallButton.Visibility=Microsoft.UI.Xaml.Visibility.Collapsed;AuthName.Text=Social.Profile.Name;AuthError.IsOpen=false;AuthView.Visibility=Microsoft.UI.Xaml.Visibility.Visible;Shell.Visibility=Microsoft.UI.Xaml.Visibility.Collapsed;
    }
    private void RefreshProfile()
    {
        var p=Social.Profile;me.Name=p.Name;me.Avatar=p.Avatar;me.Frame=p.Frame;BottomName.Text=CallSelfName.Text=ProfileName.Text=p.Name;BottomStatus.Text=p.Status;ProfileStatus.Text="● "+p.Status;ProfileBio.Text=p.Bio;
        CallSelfAvatar.Source=BottomAvatar.Source=ProfileAvatar.Source=ImageFrom("Avatars/"+p.Avatar+".png");ProfileBanner.Source=ImageFrom("Banners/"+p.Banner+".png");ProfileFrame.Source=p.Frame=="none"?null:ImageFrom("Frames/"+p.Frame+".png");
        ToolTipService.SetToolTip(BottomName,p.Name);ToolTipService.SetToolTip(ProfileName,p.Name);
    }
    private Button NavButton(string title,bool selected,Action click)
    {
        var label=new TextBlock{Text=title,TextTrimming=TextTrimming.CharacterEllipsis,MaxLines=1};
        var b=ActionButton(title,click);b.Content=label;b.HorizontalAlignment=HorizontalAlignment.Stretch;b.HorizontalContentAlignment=HorizontalAlignment.Left;b.Background=B(selected?"AloSelection":"AloSidebar");b.BorderThickness=new Thickness(0);ToolTipService.SetToolTip(b,title);return b;
    }
    private void RefreshNavigation()
    {
        var c=CurrentCommunity;community=c.Name;CommunityName.Text=c.Name;CommunityRole.Text=c.Owner?"Владелец сообщества":"Участник сообщества";
        CommunitySettingsButton.Visibility=AddChannelButton.Visibility=c.Owner?Microsoft.UI.Xaml.Visibility.Visible:Microsoft.UI.Xaml.Visibility.Collapsed;
        CommunityRail.Children.Clear();foreach(var item in Social.Communities){var b=ActionButton(item.Name[..1].ToUpperInvariant(),()=>SelectCommunity(item.Id));b.Width=b.Height=48;b.CornerRadius=new CornerRadius(14);b.Background=B(item.Id==communityId?"AloSelection":"AloPanel");b.Foreground=B("AloAccent");ToolTipService.SetToolTip(b,item.Name);Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b,item.Name);CommunityRail.Children.Add(b);}
        TextChannelList.Children.Clear();foreach(var r in c.Rooms.Where(x=>!x.Voice))TextChannelList.Children.Add(NavButton("#  "+r.Name,r.Id==roomId&&ChatView.Visibility==Microsoft.UI.Xaml.Visibility.Visible,()=>OpenRoom(r.Id)));
        VoiceChannelList.Children.Clear();var selectedVoice=c.Rooms.Any(r=>r.Id==voiceRoomId)?voiceRoomId:c.Rooms.First(r=>r.Voice).Id;
        foreach(var r in c.Rooms.Where(x=>x.Voice)){VoiceChannelList.Children.Add(NavButton("◖  "+r.Name,joined&&r.Id==voiceRoomId,async()=>await Join(r.Id)));if(r.Id==selectedVoice)VoiceChannelList.Children.Add(VoiceRows);}
        VoiceGriwka.Visibility=joined&&c.Rooms.Any(r=>r.Id==voiceRoomId)?Microsoft.UI.Xaml.Visibility.Visible:Microsoft.UI.Xaml.Visibility.Collapsed;
        DmList.Children.Clear();foreach(var f in Social.Friends)DmList.Children.Add(NavButton(f.Name,roomId==SocialState.Dm(f.Id),async()=>await OpenDm(f.Id)));
    }
    private bool CanSwitchCommunity(string id)
    {
        if(joined&&id!=communityId){Notify("Сначала выйдите из текущего голосового канала.",true);return false;}return true;
    }
    private void SelectCommunity(string id){if(!CanSwitchCommunity(id))return;communityId=id;community=CurrentCommunity.Name;OpenRoom(CurrentCommunity.Rooms.First(r=>!r.Voice).Id);}
    private void OpenRoom(string id)
    {
        if(!Social.HasRoom(id))return;var c=Social.Communities.FirstOrDefault(x=>x.Rooms.Any(r=>r.Id==id));if(c!=null){if(!CanSwitchCommunity(c.Id))return;communityId=c.Id;community=c.Name;}
        if(roomId!=id){ClearReply();Composer.Text="";typingGeneration++;TypingLabel.Visibility=Microsoft.UI.Xaml.Visibility.Collapsed;}roomId=id;ShowChat();
    }
    private async void CreateClick(object sender,RoutedEventArgs e)
    {
        if (authorization != null) { await EditOnlineCommunity(UiAction.CreateCommunity); return; }
        if(joined){Notify("Выйдите из голосового канала перед созданием сообщества.",true);return;}var name=await Ask("Создать сообщество","Название (до 48 символов)");if(name==null)return;var r=await Execute(new(UiAction.CreateCommunity,Text:name));if(r.Success&&r.DataId!=null){SelectCommunity(r.DataId);Notify(r.Message);}
    }
    private async void JoinCommunityClick(object sender,RoutedEventArgs e)
    {
        if (authorization != null) { await EditOnlineCommunity(UiAction.JoinCommunity); return; }
        if(joined){Notify("Сначала выйдите из голосового канала.",true);return;}var code=await Ask("Вступить в сообщество","Код приглашения (демо: ALO-GUEST)");if(code==null)return;var r=await Execute(new(UiAction.JoinCommunity,Text:code));if(r.Success&&r.DataId!=null){SelectCommunity(r.DataId);Notify(r.Message);}
    }
    private async void InviteClick(object sender,RoutedEventArgs e)
    {
        if (authorization != null) { await ShowOnlineInvite(); return; }
        var r=await Execute(new(UiAction.Invite,TargetId:communityId));if(!r.Success)return;var panel=new StackPanel{Spacing=10};panel.Children.Add(Label("Код приглашения. Действует только в демонстрации."));panel.Children.Add(new TextBox{Text=r.Message,IsReadOnly=true});
        if(await Dialog("Пригласить друзей",panel,"Копировать").ShowAsync()==ContentDialogResult.Primary){var data=new DataPackage();data.SetText(r.Message);Clipboard.SetContent(data);Notify("Код скопирован.");}
    }
    private async void AddChannelClick(object sender,RoutedEventArgs e)
    {
        if (authorization != null) { await EditOnlineChannel(); return; }
        var id=communityId;var name=new TextBox{Header="Название",MaxLength=48};var voice=new CheckBox{Content="Голосовой канал"};var panel=new StackPanel{Spacing=12};panel.Children.Add(name);panel.Children.Add(voice);
        if(await Dialog("Добавить канал",panel,"Создать").ShowAsync()!=ContentDialogResult.Primary)return;var r=await Execute(new(UiAction.CreateChannel,TargetId:id,Text:name.Text,Enabled:voice.IsChecked==true));if(r.Success){RefreshNavigation();if(voice.IsChecked!=true&&r.DataId!=null)OpenRoom(r.DataId);Notify(r.Message);}
    }
    private async void CommunitySettingsClick(object sender,RoutedEventArgs e)
    {
        if (authorization != null) { await ManageOnlineCommunity(); return; }
        var c=CurrentCommunity;if(!c.Owner)return;var name=new TextBox{Header="Название сообщества",Text=c.Name,MaxLength=48};var rooms=c.Rooms.ToArray();var choice=new ComboBox{Header="Канал для переименования",ItemsSource=rooms,DisplayMemberPath="Name",SelectedIndex=0,HorizontalAlignment=HorizontalAlignment.Stretch};var rename=new TextBox{Header="Новое название канала (необязательно)",MaxLength=48};var panel=new StackPanel{Spacing=12};panel.Children.Add(name);panel.Children.Add(choice);panel.Children.Add(rename);
        if(await Dialog("Настройки сообщества",panel,"Сохранить").ShowAsync()!=ContentDialogResult.Primary)return;
        if(name.Text.Trim()!=c.Name){if(!await Run(new(UiAction.UpdateCommunity,TargetId:c.Id,Text:name.Text)))return;RefreshNavigation();}
        if(choice.SelectedItem is ChatRoom r&&!string.IsNullOrWhiteSpace(rename.Text)&&!await Run(new(UiAction.RenameChannel,TargetId:c.Id,RoomId:r.Id,Text:rename.Text)))return;
        voiceChannel=Social.RoomTitle(voiceRoomId);RefreshNavigation();if(VoiceView.Visibility==Microsoft.UI.Xaml.Visibility.Visible)ShowVoice();else if(ChatView.Visibility==Microsoft.UI.Xaml.Visibility.Visible)ShowChat();Notify("Настройки сообщества сохранены в демо.");
    }
    private void FriendsClick(object sender,RoutedEventArgs e){if(authorization != null) ShowOnlineFriends(); else ShowFriends();}
    private void ShowFriends()
    {
        ShowSocial(FriendsView,"Друзья","Контакты и заявки","friends");FriendsRows.Children.Clear();IncomingRows.Children.Clear();OutgoingRows.Children.Clear();
        foreach(var f in Social.Friends){var card=ContactCard(f.Name,f.Online?"В сети":"Не в сети");card.Children.Add(ActionButton("Написать",async()=>await OpenDm(f.Id),true));card.Children.Add(ActionButton("Профиль",async()=>await ContactProfile(f)));card.Children.Add(ActionButton("Позвонить",async()=>await StartDirect(f.Id,false)));card.Children.Add(ActionButton("Демо: входящий",async()=>await StartDirect(f.Id,true)));FriendsRows.Children.Add(card);}
        foreach(var f in Social.Incoming){var card=ContactCard(f.Name,"Входящий запрос");card.Children.Add(ActionButton("Принять",async()=>{if(await Run(new(UiAction.AcceptFriend,TargetId:f.Id))){RefreshNavigation();ShowFriends();Notify("Друг добавлен.");}},true));card.Children.Add(ActionButton("Отклонить",async()=>{if(await Run(new(UiAction.DeclineFriend,TargetId:f.Id)))ShowFriends();}));IncomingRows.Children.Add(card);}
        foreach(var f in Social.Outgoing)OutgoingRows.Children.Add(ContactCard(f.Name,"Ожидает принятия"));
        if(IncomingRows.Children.Count==0)IncomingRows.Children.Add(Label("Нет новых заявок"));if(OutgoingRows.Children.Count==0)OutgoingRows.Children.Add(Label("Нет отправленных заявок"));
    }
    private StackPanel ContactCard(string name,string subtitle)
    {
        var p=new StackPanel{Spacing=8,Padding=new Thickness(14),Background=B("AloPanel"),CornerRadius=new CornerRadius(12)};p.Children.Add(Label(name,"AloMessageName"));p.Children.Add(Label(subtitle));return p;
    }
    private async Task ContactProfile(Contact f){var panel=ContactCard(f.Name,f.Online?"В сети":"Не в сети");panel.Children.Add(Label("Друг · демонстрационный профиль"));if(await Dialog("Профиль",panel,"Написать").ShowAsync()==ContentDialogResult.Primary)await OpenDm(f.Id);}
    private async void AddFriendClick(object sender,RoutedEventArgs e){if(authorization!=null){SelectOnlineFriendFilter();return;}var name=await Ask("Добавить друга","Ник пользователя");if(name==null)return;if(await Run(new(UiAction.SendFriendRequest,Text:name))){ShowFriends();Notify("Заявка отправлена.");}}
    private async Task OpenDm(string id){var r=await Execute(new(UiAction.OpenDm,TargetId:id));if(r.Success&&r.DataId!=null)OpenRoom(r.DataId);}
    private void ResumeCallClick(object sender,RoutedEventArgs e)
    {
        if (authorization == null) ShowDirectCall();
        else if (OnlineState.Call.RingKey is < 0) ShowVoicePage(SocialPage.Call);
    }
    private async void HeaderCallClick(object sender,RoutedEventArgs e){if(authorization!=null){await StartOnlineCall();return;}if(Social.Call is {Phase:not CallPhase.Ended}){ShowDirectCall();return;}if(roomId.StartsWith("dm:")&&ChatView.Visibility==Microsoft.UI.Xaml.Visibility.Visible)await StartDirect(roomId[3..],false);else await Join(CurrentCommunity.Rooms.First(r=>r.Voice).Id);}
    private async Task StartDirect(string peer,bool incoming)
    {
        if(joined){Notify("Сначала выйдите из голосового канала.",true);return;}if(await Run(new(incoming?UiAction.SimulateIncomingCall:UiAction.StartCall,TargetId:peer)))ShowDirectCall();
    }
    private void ShowDirectCall()
    {
        var call=Social.Call;if(call==null)return;ResumeCallButton.Visibility=call.Phase==CallPhase.Ended?Microsoft.UI.Xaml.Visibility.Collapsed:Microsoft.UI.Xaml.Visibility.Visible;ResumeCallButton.Content="Звонок: "+Social.DisplayName(call.PeerId);ShowSocial(DirectCallView,"Личный звонок","Демонстрация состояний","call");DirectPeerName.Text=Social.DisplayName(call.PeerId);DirectCallActions.Children.Clear();DirectCallStatus.Text=call.Phase switch{CallPhase.Incoming=>"Входящий звонок",CallPhase.Outgoing=>"Вызов отправлен · ожидаем ответа",CallPhase.Connecting=>"Соединяемся…",CallPhase.Active=>"● На связи",_=>"Звонок завершён"};
        if(call.Phase is CallPhase.Incoming or CallPhase.Outgoing){DirectCallActions.Children.Add(ActionButton(call.Phase==CallPhase.Incoming?"Ответить":"Демо: собеседник ответил",async()=>{DirectCallStatus.Text="Соединяемся…";await Run(new(UiAction.AcceptCall,TargetId:call.PeerId));ShowDirectCall();},true));DirectCallActions.Children.Add(ActionButton(call.Phase==CallPhase.Incoming?"Отклонить":"Отменить вызов",async()=>{if(await Run(new(UiAction.DeclineCall,TargetId:call.PeerId)))ShowDirectCall();}));}
        else if(call.Phase==CallPhase.Active){DirectCallActions.Children.Add(ActionButton(me.Muted?"Включить микрофон":"Выключить микрофон",async()=>{if(await Run(new(UiAction.SetMicrophone,Enabled:me.Muted,TargetId:call.PeerId))){me.Muted=!me.Muted;ShowDirectCall();}}));DirectCallActions.Children.Add(ActionButton(me.Deafened?"Включить звук":"Выключить звук",async()=>{if(await Run(new(UiAction.SetDeafen,Enabled:!me.Deafened,TargetId:call.PeerId))){me.Deafened=!me.Deafened;ShowDirectCall();}}));DirectCallActions.Children.Add(ActionButton("Завершить звонок",async()=>{if(await Run(new(UiAction.EndCall,TargetId:call.PeerId)))ShowDirectCall();}));}
        else DirectCallActions.Children.Add(ActionButton("Вернуться в переписку",async()=>await OpenDm(call.PeerId),true));
    }
    private async void EditProfileClick(object sender,RoutedEventArgs e)
    {
        var p=Social.Profile;var name=new TextBox{Header="Ник",Text=p.Name,MaxLength=32};var bio=new TextBox{Header="О себе",Text=p.Bio,MaxLength=160};
        ComboBox Pick(string label,IEnumerable<string> options,string value)=>new(){Header=label,ItemsSource=options.ToArray(),SelectedItem=value,HorizontalAlignment=HorizontalAlignment.Stretch};
        var status=Pick("Статус",SocialState.StatusIds,p.Status);var avatar=Pick("Аватар",SocialState.AvatarIds,p.Avatar);var banner=Pick("Обложка",SocialState.BannerIds,p.Banner);var frame=Pick("Рамка",SocialState.FrameIds,p.Frame);
        var image=new Image{Height=90,Stretch=Stretch.Uniform};var face=new Image{Width=64,Height=64};var ring=new Image{Width=82,Height=82};var stack=new Grid{Width=82,Height=82};stack.Children.Add(face);stack.Children.Add(ring);
        void Preview(){if(avatar.SelectedItem is string a)face.Source=ImageFrom("Avatars/"+a+".png");if(banner.SelectedItem is string b)image.Source=ImageFrom("Banners/"+b+".png");ring.Source=frame.SelectedItem is string f&&f!="none"?ImageFrom("Frames/"+f+".png"):null;}
        foreach(var cb in new[]{avatar,banner,frame})cb.SelectionChanged+=(_,_)=>Preview();Preview();var panel=new StackPanel{Spacing=10};foreach(var control in new UIElement[]{image,stack,name,bio,status,avatar,banner,frame})panel.Children.Add(control);
        if(await Dialog("Редактировать профиль",new ScrollViewer{Content=panel,MaxHeight=480},"Сохранить").ShowAsync()!=ContentDialogResult.Primary)return;
        var next=new ProfileData(name.Text,bio.Text,(string)status.SelectedItem,(string)avatar.SelectedItem,(string)banner.SelectedItem,(string)frame.SelectedItem);if(await Run(new(UiAction.UpdateProfile,Profile:next))){var saved=RememberProfile();RefreshProfile();ShowProfile();Notify(saved?"Профиль обновлён и сохранён.":"Профиль изменён только в текущем сеансе. Не удалось записать настройки.",!saved);}
    }
    private void RenderMessages(){Messages.Children.Clear();messageRows.Clear();foreach(var m in History)AddMessageVisual(m);if(Messages.Children.Count==0)Messages.Children.Add(Label("Здесь пока нет сообщений. Напишите первым."));}
    private void AddMessageVisual(ChatMessage m)
    {
        var row=new Grid{ColumnSpacing=12,Padding=new Thickness(4),CornerRadius=new CornerRadius(9)};row.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(38)});row.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        var who=Social.DisplayName(m.AuthorId);var face=new Border{Width=38,Height=38,CornerRadius=new CornerRadius(13),Background=B("AloAvatar"),VerticalAlignment=VerticalAlignment.Top,Child=m.AuthorId==SocialState.Self?new Image{Source=ImageFrom("Avatars/"+Social.Profile.Avatar+".png")} : new TextBlock{Text=who[..1].ToUpperInvariant(),FontWeight=Microsoft.UI.Text.FontWeights.Bold,Foreground=B("AloAccent"),HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center}};
        var body=new StackPanel{Spacing=5};var header=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};var name=Label(who,"AloMessageName");name.MaxWidth=180;name.TextWrapping=TextWrapping.NoWrap;ToolTipService.SetToolTip(name,who);header.Children.Add(name);header.Children.Add(Label(m.Time));body.Children.Add(header);
        if(m.ReplyTo!=null){var replied=Social.Messages.FirstOrDefault(x=>x.Id==m.ReplyTo);var quote=ActionButton(replied==null?"↳ Сообщение удалено":"↳ "+Social.DisplayName(replied.AuthorId)+": "+Short(replied.Text),()=>FocusMessage(m.ReplyTo));quote.IsEnabled=replied!=null;body.Children.Add(quote);}
        if(m.Text.Length>0)body.Children.Add(new TextBlock{Text=m.Text,TextWrapping=TextWrapping.Wrap,FontSize=14,Foreground=B("AloText")});
        if(m.Emoji!=null)body.Children.Add(new Image{Source=ImageFrom("Emoji/"+m.Emoji+".png"),Width=36,Height=36,HorizontalAlignment=HorizontalAlignment.Left});
        if(m.Sticker!=null)body.Children.Add(new Image{Source=ImageFrom("Stickers/"+m.Sticker+".png"),Width=128,Height=128,HorizontalAlignment=HorizontalAlignment.Left});
        if(m.Attachment is { } a){var attachment=new StackPanel{Spacing=6,Background=B("AloPanel"),Padding=new Thickness(10),CornerRadius=new CornerRadius(10)};if(a.IsPhoto&&a.PreviewAsset!=null)attachment.Children.Add(new Image{Source=ImageFrom(a.PreviewAsset),Height=130,Stretch=Stretch.Uniform,HorizontalAlignment=HorizontalAlignment.Left});var fileRow=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};fileRow.Children.Add(new Image{Source=ImageFrom("Icons/04-file-types/"+(a.IsPhoto?"image":"pdf")+".png"),Width=30,Height=30});fileRow.Children.Add(Label(a.Name+" · "+(a.Bytes/1024)+" КБ","AloName"));attachment.Children.Add(fileRow);attachment.Children.Add(ActionButton(m.Downloaded?"Получено (демо)":"Скачать",async()=>await Download(m),true));body.Children.Add(attachment);}
        if(m.Reaction!=null){var reaction=ActionButton("♥ 1",async()=>await React(m));reaction.Foreground=B("AloAccent");body.Children.Add(reaction);}
        var actions=new StackPanel{Orientation=Orientation.Horizontal,Spacing=6};actions.Children.Add(ActionButton("Ответить",()=>BeginReply(m)));actions.Children.Add(ActionButton("♥",async()=>await React(m)));if(m.AuthorId==SocialState.Self)actions.Children.Add(ActionButton("Удалить",async()=>await DeleteMessage(m)));body.Children.Add(actions);
        row.Children.Add(face);Grid.SetColumn(body,1);row.Children.Add(body);Messages.Children.Add(row);messageRows[m.Id]=row;
    }
    private static string Short(string text)=>text.Length<=50?text:text[..50]+"…";
    private void BeginReply(ChatMessage m){replyId=m.Id;ReplyLabel.Text="Ответ для "+Social.DisplayName(m.AuthorId)+": "+Short(m.Text);ReplyBar.Visibility=Microsoft.UI.Xaml.Visibility.Visible;Composer.Focus(FocusState.Programmatic);}
    private void ClearReply(){replyId=null;selectedEmoji=null;ReplyBar.Visibility=Microsoft.UI.Xaml.Visibility.Collapsed;}
    private void CancelReplyClick(object sender,RoutedEventArgs e){if(authorization!=null) ClearOnlineReply();else ClearReply();}
    private async Task React(ChatMessage m){if(await Run(new(UiAction.React,TargetId:m.Id,Text:"heart")))RenderMessages();}
    private async Task DeleteMessage(ChatMessage m){if(await Dialog("Удалить сообщение?",Label("Сообщение исчезнет из демонстрационного чата."),"Удалить").ShowAsync()!=ContentDialogResult.Primary)return;if(await Run(new(UiAction.DeleteMessage,TargetId:m.Id))){if(replyId==m.Id)ClearReply();RenderMessages();}}
    private async void SendClick(object sender,RoutedEventArgs e)=>await Send();
    private async void ComposerKeyDown(object sender,KeyRoutedEventArgs e){if(e.Key==VirtualKey.Enter){e.Handled=true;await Send();}}
    private async Task Send(){var text=Composer.Text.Trim();if(authorization!=null){await SendOnlineText();return;}if(text.Length==0&&selectedEmoji==null)return;var room=roomId;var result=await Execute(new(UiAction.SendMessage,TargetId:room,Text:text,ReplyId:replyId,Emoji:selectedEmoji));if(!result.Success)return;if(roomId==room){Composer.Text="";ClearReply();RenderMessages();FocusMessage(result.DataId);AnimateNewMessage(result.DataId);if(room.StartsWith("dm:"))_ = TypingDemo(room);}}
    private async Task TypingDemo(string room){var token=++typingGeneration;TypingLabel.Text=Social.DisplayName(room[3..])+" печатает… (демо)";TypingLabel.Visibility=Microsoft.UI.Xaml.Visibility.Visible;await Task.Delay(1800);if(token==typingGeneration)TypingLabel.Visibility=Microsoft.UI.Xaml.Visibility.Collapsed;}
    private void FocusMessage(string? id){if(id!=null&&messageRows.TryGetValue(id,out var visual)){if(visual is Grid grid)grid.Background=B("AloSelection");ChatScroll.UpdateLayout();visual.StartBringIntoView();}}
    private void SearchClick(object sender,RoutedEventArgs e){if(authorization!=null){ShowOnlineSearch();return;}ShowSocial(SearchView,"Поиск","По сообщениям и вложениям","search");SearchInput.Focus(FocusState.Programmatic);}
    private async void SearchKeyDown(object sender,KeyRoutedEventArgs e){if(e.Key==VirtualKey.Enter){e.Handled=true;await SearchMessages();}}
    private async void SearchSubmitClick(object sender,RoutedEventArgs e)=>await SearchMessages();
    private async Task SearchMessages(){if(authorization!=null){await SearchOnline();return;}var q=SearchInput.Text.Trim();if(!await Run(new(UiAction.Search,Text:q)))return;SearchRows.Children.Clear();var found=Social.Search(q).ToArray();foreach(var m in found){var text=Social.RoomTitle(m.RoomId)+" · "+Social.DisplayName(m.AuthorId)+" — "+Short(m.Text.Length>0?m.Text:m.Attachment?.Name??"Стикер");var b=NavButton(text,false,()=>{OpenRoom(m.RoomId);if(roomId==m.RoomId)FocusMessage(m.Id);});SearchRows.Children.Add(b);}if(found.Length==0)SearchRows.Children.Add(Label("Ничего не найдено"));}
    private async void EmojiClick(object sender,RoutedEventArgs e)
    {
        if (authorization != null) { await SendOnlineMarker(); return; }
        var grid=new StackPanel{Spacing=10};var dialog=Dialog("Эмодзи и стикеры Alo",new ScrollViewer{Content=grid,MaxHeight=410});string? sticker=null,emoji=null;
        void Add(string title,string[] names,string dir,bool isSticker){grid.Children.Add(Label(title,"AloSection"));for(int i=0;i<names.Length;i+=4){var line=new StackPanel{Orientation=Orientation.Horizontal,Spacing=6};foreach(var name in names.Skip(i).Take(4)){var b=new Button{Content=new Image{Source=ImageFrom(dir+"/"+name+".png"),Width=44,Height=44}};ToolTipService.SetToolTip(b,name);Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b,name);b.Click+=(_,_)=>{if(isSticker)sticker=name;else emoji=name;dialog.Hide();};line.Children.Add(b);}grid.Children.Add(line);}}
        Add("Эмодзи",EmojiNames,"Emoji",false);Add("Стикеры",StickerNames,"Stickers",true);await dialog.ShowAsync();if(sticker!=null){var r=await Execute(new(UiAction.SendSticker,TargetId:roomId,Sticker:sticker,ReplyId:replyId));if(r.Success){ClearReply();RenderMessages();FocusMessage(r.DataId);}}else if(emoji!=null){selectedEmoji=emoji;ReplyBar.Visibility=Microsoft.UI.Xaml.Visibility.Visible;ReplyLabel.Text=(replyId!=null?"Ответ + ":"")+"Эмодзи Alo: "+emoji;Composer.Focus(FocusState.Programmatic);}
    }
    private async void AttachmentClick(object sender,RoutedEventArgs e)
    {
        if (authorization != null) { await PickOnlineFiles(); return; }
        var select=new ComboBox{Header="Демонстрационный файл",ItemsSource=new[]{"Alo-design.pdf","Alo-preview.png"},SelectedIndex=0,HorizontalAlignment=HorizontalAlignment.Stretch};var fail=new CheckBox{Content="Демо: ошибка передачи"};var panel=new StackPanel{Spacing=10};panel.Children.Add(select);panel.Children.Add(fail);panel.Children.Add(Label("Файлы условные. Доступ к диску и загрузка на сервер не выполняются."));if(await Dialog("Отправить вложение",panel,"Отправить").ShowAsync()!=ContentDialogResult.Primary)return;
        var photo=select.SelectedIndex==1;var a=photo?new AttachmentInfo("Alo-preview.png",128000,true,"Banners/ember-orbit.png"):new AttachmentInfo("Alo-design.pdf",2400000);var room=roomId;var id=replyId;
        var result=await Transfer(new(UiAction.UploadAttachment,TargetId:room,ReplyId:id,Attachment:a,DemoFailure:fail.IsChecked==true?"transfer_failed":null),"Отправка "+a.Name);if(result.Success&&roomId==room){ClearReply();RenderMessages();FocusMessage(result.DataId);}
    }
    private async Task Download(ChatMessage m){var fail=new CheckBox{Content="Демо: ошибка загрузки"};if(await Dialog("Скачать "+m.Attachment!.Name,fail,"Скачать").ShowAsync()!=ContentDialogResult.Primary)return;var r=await Transfer(new(UiAction.DownloadAttachment,TargetId:m.Id,DemoFailure:fail.IsChecked==true?"transfer_failed":null),"Скачивание "+m.Attachment.Name);if(r.Success)RenderMessages();}
    private async Task<UiResult> Transfer(UiRequest request,string title)
    {
        if(busy)return new(false,"Другая операция выполняется.","busy");busy=true;var progress=new ProgressBar{Minimum=0,Maximum=100,Value=0};var message=Label("0%");var panel=new StackPanel{Spacing=10};panel.Children.Add(progress);panel.Children.Add(message);var dialog=Dialog(title,panel,"Готово");dialog.IsPrimaryButtonEnabled=false;dialog.CloseButtonText="";bool pending=true;UiResult result=new(false,"Отменено","cancelled");dialog.Closing+=(_,a)=>{if(pending)a.Cancel=true;};
        async Task Work(){try{for(int i=0;i<=80;i+=20){progress.Value=i;message.Text=i+"%";await Task.Delay(90);}result=await commands.ExecuteAsync(request);CommandSound(request,result);if(result.Success){progress.Value=100;message.Text="100% · "+result.Message;}else message.Text=result.Message+" Закройте окно и повторите действие.";}catch(Exception){result=new(false,"Ошибка передачи.","error");message.Text=result.Message;}finally{pending=false;dialog.IsPrimaryButtonEnabled=true;}}
        dialog.Opened+=async(_,_)=>await Work();try{await dialog.ShowAsync();}catch(Exception){result=new(false,"Не удалось открыть окно передачи.","error");}finally{busy=false;}Notify(result.Message,!result.Success);return result;
    }
}
