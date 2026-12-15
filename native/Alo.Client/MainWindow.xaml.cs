using Alo.Client.Controls;
using Alo.Client.Models;
using Alo.Client.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;
using Windows.Graphics;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
namespace Alo.Client;

public sealed partial class MainWindow : Window
{
    private readonly IAloCommands commands = null!;
    private SocialState Social {get;} = null!;
    private readonly Participant me = null!;
    private readonly Participant artem = null!;
    private readonly Participant mira = null!;
    private bool joined=false, members=true, watching, busy, recording, reconnecting, sourceDialogOpen, expandedWatch;
    private const string RemoteStreamId="artem-demo-stream";
    private bool remoteAvailable=true;
    private string community="Monopoliya", channel="общий", voiceChannel="Игровая";
    private CaptureOptions? capture;
    private string? captureName;
    private string communityId="monopoliya", roomId="monopoliya-general", voiceRoomId="monopoliya-voice";
    private Community CurrentCommunity => Social.Communities.First(c=>c.Id==communityId);
    private IEnumerable<ChatMessage> History=>Social.History(roomId);
    private readonly StackPanel VoiceRows = null!;
    private readonly Controls.ParticipantRow VoiceArtem = null!;
    private readonly Controls.ParticipantRow VoiceGriwka = null!;

    public MainWindow():this(new SocialState(),null){}
    public MainWindow(SocialState social, IAloCommands? adapter)
    {
        Social=social;commands=adapter??new DemoCommands(social);
        settingsStore=SettingsStore.Local();
        me = new() { Id="self", Name="Griwka" };
        artem = new() { Id="artem", Name="artem", Speaking=true };
        mira = new() { Id="mira", Name="Mira" };
        VoiceRows = new() { Margin = new Thickness(16, 0, 0, 0), Spacing = 2 };
        VoiceArtem = new();
        VoiceGriwka = new();
        InitializeWindow();
        Root.SizeChanged+=(_,_)=>Layout();
        Root.KeyDown+=(_,e)=>{if(onlineFullscreen&&e.Key==VirtualKey.Escape){RestoreOnlineFullscreen();e.Handled=true;return;}if(expandedWatch&&e.Key==VirtualKey.Escape){RestoreWatchLayout();e.Handled=true;}};
        VoiceRows.Children.Add(VoiceArtem);
        VoiceRows.Children.Add(VoiceGriwka);
        foreach(var (row,participant) in new[]{(VoiceArtem,artem),(VoiceGriwka,me),(MemberArtem,artem),(MemberGriwka,me),(MemberMira,mira)})
        { row.SetParticipant(participant, row==MemberArtem||row==MemberGriwka||row==MemberMira);row.ParticipantClicked+=PeerClick; }
        me.PropertyChanged+=(_,_)=>UpdateVoice();
        artem.Sharing=true;artem.PropertyChanged+=(_,_)=>UpdateVoice();
        InitializeSettings(); RefreshNavigation(); RefreshProfile(); ShowChat(); UpdateVoice();
        Shell.Visibility=Microsoft.UI.Xaml.Visibility.Collapsed;
    }

    private void InitializeWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar=true; SetTitleBar(TitleDrag);
        var hwnd=WinRT.Interop.WindowNative.GetWindowHandle(this);
        var dpi=GetDpiForWindow(hwnd); if(dpi==0)dpi=96;
        var work=DisplayArea.GetFromWindowId(AppWindow.Id,DisplayAreaFallback.Nearest)?.WorkArea;
        AppWindow.Resize(new SizeInt32(Math.Min((int)(1360*dpi/96),work?.Width??int.MaxValue),Math.Min((int)(860*dpi/96),work?.Height??int.MaxValue)));
        AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory,"Assets","Windows","app.ico"));
        var title=AppWindow.TitleBar;
        title.ButtonBackgroundColor=Microsoft.UI.Colors.Transparent;
        title.ButtonInactiveBackgroundColor=Microsoft.UI.Colors.Transparent;
        title.ButtonForegroundColor=Microsoft.UI.Colors.White;
        title.ButtonInactiveForegroundColor=Microsoft.UI.Colors.Gray;
    }
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    private static Brush B(string key)=>(Brush)Application.Current.Resources[key];
    private static BitmapImage ImageFrom(string path)=>new(new Uri("ms-appx:///Assets/"+path));
    private void Layout(){var w=Root.ActualWidth;if(w<=0)return; RailWidth.Width=new GridLength(w<850?64:74);SideWidth.Width=new GridLength(w<850?216:254);MemberWidth.Width=new GridLength(members&&w>=1000?210:0);}
    private void Notify(string text,bool error=false){Feedback.Message=text;Feedback.Severity=error?InfoBarSeverity.Error:InfoBarSeverity.Informational;Feedback.IsOpen=true;}
    private async Task<UiResult> Execute(UiRequest request){if(busy)return new(false,"Дождитесь завершения операции.","busy");busy=true;CommandProgress.Visibility=Microsoft.UI.Xaml.Visibility.Visible;try{var r=await commands.ExecuteAsync(request);CommandSound(request,r);if(!r.Success)Notify(r.Message,true);return r;}catch(Exception){Notify("Не удалось выполнить действие. Повторите попытку.",true);return new(false,"Не удалось выполнить действие.","error");}finally{busy=false;CommandProgress.Visibility=Microsoft.UI.Xaml.Visibility.Collapsed;}}
    private async Task<bool> Run(UiRequest request)=>(await Execute(request)).Success;
    private void ShowChat(){RestoreWatchLayout();HideSocialViews();ChatView.Visibility=Microsoft.UI.Xaml.Visibility.Visible;VoiceView.Visibility=ProfileView.Visibility=CallControls.Visibility=Microsoft.UI.Xaml.Visibility.Collapsed;var dm=roomId.StartsWith("dm:");channel=Social.RoomTitle(roomId);HeaderTitle.Text=dm?channel:"# "+channel;HeaderSub.Text=dm?"Личные сообщения":"Пространство / "+community;HeaderIcon.Source=ImageFrom("Icons/01-interface/"+(dm?"chat":"text-channel")+".png");Welcome.Text=dm?"Переписка с "+channel:"Добро пожаловать в #"+channel;Composer.PlaceholderText=dm?"Написать сообщение":"Написать # "+channel;RefreshNavigation();RenderMessages();}
    private void ShowVoice(){HideSocialViews();VoiceSubtitle.Text=voiceChannel+" · локальная демонстрация";ChatView.Visibility=ProfileView.Visibility=Microsoft.UI.Xaml.Visibility.Collapsed;VoiceView.Visibility=CallControls.Visibility=Microsoft.UI.Xaml.Visibility.Visible;HeaderTitle.Text=voiceChannel;HeaderSub.Text="Голосовая комната · демо";HeaderIcon.Source=ImageFrom("Icons/01-interface/voice-channel.png");RefreshNavigation();UpdateVoice();}
    private void UpdateVoice(){if(MyCardState==null)return; VoiceConnectionLabel.Text=reconnecting?"● Восстановление связи":"● Голос подключён";VoiceConnectionLabel.Foreground=B(reconnecting?"AloAccent":"AloGreen"); VoicePanel.Visibility=joined?Microsoft.UI.Xaml.Visibility.Visible:Microsoft.UI.Xaml.Visibility.Collapsed;VoiceGriwka.Visibility=joined&&CurrentCommunity.Rooms.Any(r=>r.Id==voiceRoomId)?Microsoft.UI.Xaml.Visibility.Visible:Microsoft.UI.Xaml.Visibility.Collapsed;MyCardState.Text=joined?me.Status:"Не подключён";MyCardState.Foreground=B(me.AudibleSpeaking?"AloGreen":me.Muted||me.Deafened?"AloRed":"AloMuted");MyCard.BorderBrush=B(me.AudibleSpeaking?"AloGreen":"AloLine");MicIcon.Source=MicMiniIcon.Source=ImageFrom("Icons/02-voice-stream/"+(me.Muted?"mic-off":"mic")+".png");SoundIcon.Source=SoundMiniIcon.Source=ImageFrom("Icons/02-voice-stream/"+(me.Deafened?"deafen":"headphones")+".png");ArtemCardState.Text=artem.Status;ArtemCardState.Foreground=B(artem.AudibleSpeaking?"AloGreen":"AloMuted");ArtemCard.BorderBrush=B(artem.AudibleSpeaking?"AloGreen":"AloLine");VoicePanelStatus.Text=voiceChannel+(me.Muted?" · микрофон выкл.":"")+(me.Deafened?" · звук выкл.":"")+(me.Sharing?" · LIVE":"");}
    private void ChatClick(object sender,RoutedEventArgs e){OpenRoom(CurrentCommunity.Rooms.First(r=>!r.Voice).Id);}
    private async void VoiceClick(object sender,RoutedEventArgs e)=>await Join(CurrentCommunity.Rooms.First(r=>r.Voice).Id);
    private async Task Join(string target){if(Social.Call is {Phase:not CallPhase.Ended}){Notify("Завершите личный вызов перед входом в канал.",true);return;}var room=CurrentCommunity.Rooms.FirstOrDefault(r=>r.Id==target&&r.Voice);if(room==null)return;if(joined&&target==voiceRoomId){ShowVoice();return;}if(joined&&(capture!=null||watching)){Notify("Остановите показ и закройте просмотр перед сменой канала.",true);return;}if(!await Run(new(UiAction.JoinVoice,TargetId:target)))return;voiceRoomId=target;voiceChannel=room.Name;joined=true;reconnecting=false;ConnectionBar.IsOpen=false;ShowVoice();}
    private async void LeaveClick(object sender,RoutedEventArgs e){if(authorization!=null){await OnlineLeave();return;}if(!await Run(new(UiAction.LeaveVoice,TargetId:voiceRoomId)))return;joined=false;capture=null;recording=false;reconnecting=false;ConnectionBar.IsOpen=false;me.Sharing=false;me.Speaking=false;ResetViewer();ShareBar.IsOpen=false;SharePreview.Visibility=Microsoft.UI.Xaml.Visibility.Collapsed;RecordButton.Content="Запись (демо)";UpdateVoice();ShowChat();Notify("Вы вышли из голосового канала.");}
    private async void MicClick(object sender,RoutedEventArgs e){if(authorization!=null){if(voiceSurface is { } s && VoiceUiPolicy.ToggleMic(s) is { } intent)await RunVoice(intent);return;}if(!joined)return;var muted=!me.Muted;if(await Run(new(UiAction.SetMicrophone,Enabled:!muted))){me.Muted=muted;UpdateVoice();}}
    private async void SoundClick(object sender,RoutedEventArgs e){if(authorization!=null){if(voiceSurface is { } s && VoiceUiPolicy.ToggleDeafen(s) is { } intent)await RunVoice(intent);return;}if(!joined)return;var off=!me.Deafened;if(await Run(new(UiAction.SetDeafen,Enabled:off))){me.Deafened=off;UpdateVoice();}}
    private void NormalClick(object sender,RoutedEventArgs e){me.Speaking=false;me.Muted=false;me.Deafened=false;}
    private void SpeakingClick(object sender,RoutedEventArgs e){me.Muted=false;me.Deafened=false;me.Speaking=true;}
    private void MutedClick(object sender,RoutedEventArgs e){me.Muted=true;me.Speaking=false;}
    private async void ShareClick(object sender,RoutedEventArgs e){if(authorization!=null){await ToggleOnlineShare();return;}if(busy||sourceDialogOpen)return;if(!joined||reconnecting){Notify("Сначала подключитесь к голосовому каналу или восстановите связь.");return;}var d=new SourcePicker(commands,capture,settings){XamlRoot=Root.XamlRoot};sourceDialogOpen=true;ContentDialogResult choice;try{choice=await d.ShowAsync();}finally{sourceDialogOpen=false;}if(choice!=ContentDialogResult.Primary||d.Result is null)return;capture=d.Result;_ = PlayEvent("stream-start");captureName=d.SourceName;me.Sharing=true;SharePreview.Visibility=Microsoft.UI.Xaml.Visibility.Visible;ShareBar.IsOpen=true;ShareBar.Message="Вы показываете экран (демо)";ShareDescription.Text=$"{captureName} · {capture.Resolution}{capture.Fps} · {capture.BitrateMbps} Мбит/с · звук {(capture.IncludeAudio?"включён":"выключен")}";ShareImage.Source=ImageFrom("Sources/source-"+(capture.SourceId=="monitor-2"?"2":capture.SourceId=="window-1"?"3":capture.SourceId=="window-2"?"4":capture.SourceId=="camera-1"?"5":"1")+".png");UpdateShareMeta();ShowVoice();}
    private async void StopShareClick(object sender,RoutedEventArgs e){if(capture==null||!await Run(new(UiAction.StopShare)))return;capture=null;recording=false;RecordButton.Content="Запись (демо)";me.Sharing=false;SharePreview.Visibility=Microsoft.UI.Xaml.Visibility.Collapsed;ShareBar.IsOpen=false;Notify("Показ остановлен. Голосовой канал остаётся подключён.");}
    private void UpdateShareMeta(){ShareMeta.Text="● LIVE · 2 зрителя (демо)"+(recording?" · ● Идёт запись (имитация)":"")+" · без реального захвата";RecordButton.Content=recording?"Остановить запись":"Запись (демо)";}
    private async void RecordClick(object sender,RoutedEventArgs e){if(capture==null)return;if(await Run(new(recording?UiAction.StopRecording:UiAction.StartRecording,TargetId:"self"))){recording=!recording;UpdateShareMeta();Notify(recording?"Имитация записи началась.":"Имитация записи завершена. Видео не создано.");}}
    private void PeerSpeakingClick(object sender,RoutedEventArgs e){artem.Speaking=!artem.Speaking;}
    private async void ReconnectClick(object sender,RoutedEventArgs e){if(authorization!=null){if(voiceSurface is { Voice.Phase: VoicePhase.Faulted } s)await RunVoice(VoiceUiIntent.For(s,UiAction.ReconnectVoice));return;}if(!joined||busy)return;if(!reconnecting){reconnecting=true;_ = PlayEvent("connection-lost");UpdateVoice();ConnectionBar.Message="Связь потеряна (демо). Нажмите ещё раз для восстановления.";ConnectionBar.IsOpen=true;artem.Speaking=false;me.Speaking=false;return;}ConnectionBar.Message="Восстанавливаем соединение…";if(await Run(new(UiAction.ReconnectVoice,TargetId:voiceRoomId))){reconnecting=false;ConnectionBar.IsOpen=false;UpdateVoice();artem.Speaking=true;Notify("Связь восстановлена (демо).");}else ConnectionBar.Message="Не удалось восстановить связь. Повторите попытку.";}
    private async void WatchClick(object sender,RoutedEventArgs e){if(!joined||busy)return;if(watching){if(await Run(new(UiAction.StopWatching,TargetId:artem.Id,StreamId:RemoteStreamId)))ResetViewer();return;}if(reconnecting){Notify("Восстановите соединение перед просмотром.",true);return;}if(!remoteAvailable){Notify("Трансляция завершена.",true);return;}WatchButton.IsEnabled=false;WatchButton.Content="Подключение к трансляции…";try{if(await Run(new(UiAction.WatchShare,TargetId:artem.Id,StreamId:RemoteStreamId))){watching=true;ViewerVolume.Value=artem.StreamVolume;WatchPreview.Visibility=Microsoft.UI.Xaml.Visibility.Visible;WatchButton.Content="Закрыть просмотр";}else WatchButton.Content="Смотреть трансляцию artem (демо)";}finally{WatchButton.IsEnabled=true;}}
    private void ResetViewer(){watching=false;WatchPreview.Visibility=Microsoft.UI.Xaml.Visibility.Collapsed;WatchButton.Content=remoteAvailable?"Смотреть трансляцию artem (демо)":"Трансляция завершена";RestoreWatchLayout();}
    private async void ViewerVolumeClick(object sender,RoutedEventArgs e){if(!watching)return;var value=ViewerVolume.Value;if(await Run(new(UiAction.SetViewerVolume,TargetId:artem.Id,StreamId:RemoteStreamId,StreamVolume:value))){if(!SavePeerLevels(artem,artem.Volume,value))return;Notify($"Громкость трансляции: {value:0}%");}}
    private void ExpandWatchClick(object sender,RoutedEventArgs e){if(!watching||expandedWatch)return;expandedWatch=true;FullViewer.Visibility=Microsoft.UI.Xaml.Visibility.Visible;AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);}
    private void ExitFullClick(object sender,RoutedEventArgs e)=>RestoreWatchLayout();
    private void RestoreWatchLayout(){if(!expandedWatch)return;expandedWatch=false;FullViewer.Visibility=Microsoft.UI.Xaml.Visibility.Collapsed;AppWindow.SetPresenter(AppWindowPresenterKind.Overlapped);Layout();}
    private void RemoteEndedClick(object sender,RoutedEventArgs e){remoteAvailable=false;artem.Sharing=false;ResetViewer();WatchButton.IsEnabled=false;RemoteRestartButton.Visibility=Microsoft.UI.Xaml.Visibility.Visible;Notify("Ведущий завершил показ. Вы остаётесь в голосовом канале.");}
    private void RemoteRestartClick(object sender,RoutedEventArgs e){remoteAvailable=true;artem.Sharing=true;WatchButton.IsEnabled=true;RemoteRestartButton.Visibility=Microsoft.UI.Xaml.Visibility.Collapsed;WatchButton.Content="Смотреть трансляцию artem (демо)";}
    private void MembersClick(object sender,RoutedEventArgs e){members=!members;Layout();}
    private void ProfileClick(object sender,RoutedEventArgs e){if(authorization!=null) ShowOnlineAccount();else ShowProfile();}
    private void ShowProfile(){RestoreWatchLayout();HideSocialViews();ChatView.Visibility=VoiceView.Visibility=CallControls.Visibility=Microsoft.UI.Xaml.Visibility.Collapsed;ProfileView.Visibility=Microsoft.UI.Xaml.Visibility.Visible;HeaderTitle.Text="Мой профиль";HeaderSub.Text="Персонализация";HeaderIcon.Source=ImageFrom("Icons/01-interface/profile.png");RefreshProfile();RefreshNavigation();}
    private async void PeerClick(object? sender,Participant p){if(p.Id==me.Id){ShowProfile();return;}await PeerVolume(p);}
    private async void ArtemVolumeClick(object sender,RoutedEventArgs e)=>await PeerVolume(artem);
    private async Task PeerVolume(Participant p){var v=new Slider{Minimum=0,Maximum=200,Value=p.Volume,Header="Голос собеседника, %",MinWidth=300,HorizontalAlignment=HorizontalAlignment.Stretch,StepFrequency=1};var s=new Slider{Minimum=0,Maximum=200,Value=p.StreamVolume,Header="Звук трансляции, %",HorizontalAlignment=HorizontalAlignment.Stretch,StepFrequency=1};var panel=new StackPanel{Spacing=12};panel.Children.Add(v);panel.Children.Add(s);var d=Dialog(p.Name,panel,"Сохранить");if(await d.ShowAsync()==ContentDialogResult.Primary&&await Run(new(UiAction.SetPeerVolume,TargetId:p.Id,Volume:v.Value,StreamVolume:s.Value))){if(!SavePeerLevels(p,v.Value,s.Value))return;if(p==artem)ViewerVolume.Value=p.StreamVolume;Notify($"{p.Name}: голос {v.Value:0}%, трансляция {s.Value:0}%");}}
    private ContentDialog Dialog(string title,object content,string primary="Готово")=>new(){Title=title,Content=content,PrimaryButtonText=primary,CloseButtonText="Отмена",DefaultButton=ContentDialogButton.Primary,XamlRoot=Root.XamlRoot,Background=B("AloSidebar")};
    private async Task<string?> Ask(string title,string header){var t=new TextBox{Header=header,MinWidth=260};return await Dialog(title,t,"Подтвердить").ShowAsync()==ContentDialogResult.Primary?t.Text.Trim():null;}
    
}
