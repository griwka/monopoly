using System.Runtime.InteropServices.WindowsRuntime;
using Alo.Client.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using System.Net;
using System.Text.Json;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace Alo.Client;

public sealed partial class OnlineWindow : Window
{
    public sealed record Item(int Id, string Name);
    public sealed record Line(int Id, string Name, string Body, string? File, string? Quote, bool Liked, int Author);
    private readonly AloApi api;
    private readonly bool smoke=App.TestPort!=null;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly CredentialStore? vault;
    private readonly CancellationTokenSource lifetime = new();
    private bool working, polling, savingSelection;
    private int space, room, peer;
    private long revision;
    private VoiceRoom? voice;
    private int selfId, watching;
    private int framePending;
    private void ShowFrame(int id,SIPSorceryMedia.Abstractions.VideoSample frame){
        if(id!=watching||Interlocked.Exchange(ref framePending,1)!=0)return;
        if(!DispatcherQueue.TryEnqueue(()=>{try{if(watching!=id)return;var bmp=new Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap((int)frame.Width,(int)frame.Height);using var dest=bmp.PixelBuffer.AsStream();var bgra=new byte[checked((int)(frame.Width*frame.Height*4))];int stride=frame.Sample.Length/(int)frame.Height;
            for(int y=0;y<frame.Height;y++)for(int x=0;x<frame.Width;x++){int src=y*stride+3*x,dst=(y*(int)frame.Width+x)*4;bgra[dst]=frame.Sample[src];bgra[dst+1]=frame.Sample[src+1];bgra[dst+2]=frame.Sample[src+2];bgra[dst+3]=255;}dest.Write(bgra);bmp.Invalidate();Player.Source=bmp;}finally{Interlocked.Exchange(ref framePending,0);}}))Interlocked.Exchange(ref framePending,0);
    }
    private async void ToggleVoice(object sender,RoutedEventArgs e)=>await Run(async()=>{
        if(voice!=null){var old=voice;voice=null;try{await Call("voice",new {sid=old.Space});}finally{old.Dispose();ClearVoice();if(old.Space<0)await Call("hangup",new{key=old.Space});}return;}
        if(VoiceRooms.SelectedItem is not Item r)return;
        var info=await Call("voice",new {sid=space,rid=r.Id});try{voice=OpenVoice(space,r.Id,info.GetProperty("iceServers"));}catch{await Call("voice",new {sid=space});throw;}
        VoiceButton.Content="Выйти из звонка";VoiceTools.Visibility=Visibility.Visible;Spaces.IsEnabled=false;VoiceRooms.IsEnabled=false;
    });
    private void ClearVoice(){watching=0;Player.Source=null;Player.Visibility=Visibility.Collapsed;VoiceButton.Content="Подключиться";MuteButton.IsChecked=DeafButton.IsChecked=false;VoiceTools.Visibility=Visibility.Collapsed;ShareButton.Content="Показать экран";Spaces.IsEnabled=true;VoiceRooms.IsEnabled=true;}
    private void Mute(object sender,RoutedEventArgs e){if(voice!=null)voice.SetMuted(((Microsoft.UI.Xaml.Controls.Primitives.ToggleButton)sender).IsChecked==true);}
    private void Deafen(object sender,RoutedEventArgs e){voice?.SetDeaf(((Microsoft.UI.Xaml.Controls.Primitives.ToggleButton)sender).IsChecked==true);}
    private async void Share(object sender,RoutedEventArgs e){
        var call=voice;if(call==null)return;if(call.Broadcast!=null){await call.StopStream();ShareButton.Content="Показать экран";return;}
        var picker=new ComboBox{Header="Источник",ItemsSource=MonitorCapture.Screens(),DisplayMemberPath="Name",SelectedIndex=0};var quality=new ComboBox{Header="Качество",ItemsSource=new[]{"720p · 30 FPS · 2,5 Мбит/с","1080p · 60 FPS · 10 Мбит/с","1440p · 60 FPS · 21 Мбит/с","1440p · 60 FPS · 32 Мбит/с"},SelectedIndex=0};var panel=new StackPanel{Spacing=8};panel.Children.Add(picker);panel.Children.Add(quality);var audio=new CheckBox{Content="Передавать системный звук"};panel.Children.Add(audio);
        if(await Dialog("Показ экрана",panel,"Начать показ").ShowAsync()!=ContentDialogResult.Primary||voice!=call||picker.SelectedItem is not MonitorCapture.Monitor monitor)return;
        var q=new[]{(720,30,2500u),(1080,60,10000u),(1440,60,21000u),(1440,60,32000u)}[quality.SelectedIndex];await call.StartShareAsync(monitor,q.Item1,q.Item2,q.Item3,audio.IsChecked==true,lifetime.Token);ShareButton.Content="Остановить показ";
    }
    private async void Watch(object sender,RoutedEventArgs e){
        var call=voice;if(call==null)return;if(watching!=0){call.Watch(watching,false);watching=0;Player.Visibility=Visibility.Collapsed;return;}
        var sources=call.Streams.ToArray();var choice=new ComboBox{Header="Участник",ItemsSource=sources.Select(id=>new Item(id,call.Names.GetValueOrDefault(id)??id.ToString())).ToArray(),DisplayMemberPath="Name",SelectedIndex=0};
        if(sources.Length==0){RoomTitle.Text="Сейчас никто не показывает экран";return;}
        if(await Dialog("Смотреть трансляцию",choice,"Смотреть").ShowAsync()==ContentDialogResult.Primary&&voice==call&&choice.SelectedItem is Item item){watching=item.Id;call.Watch(item.Id,true);Player.Visibility=Visibility.Visible;}
    }
    private Line[] lines = [];

    public OnlineWindow() : this(new AloApi(new Uri("http://127.0.0.1:" + int.Parse(App.TestPort!))), null, null) { }

    internal OnlineWindow(AloApi transport, CredentialStore? vault, IDisposable? lease)
    {
        api = transport;
        this.vault = vault;
        InitializeComponent();ThemeService.Apply(Page,ThemeService.Read(preferences.Theme));
        var placeTestWindow=Environment.GetCommandLineArgs().Contains("--smoke-window");
        if(placeTestWindow&&!smoke)throw new InvalidOperationException("Set ALO_SMOKE_PORT for the isolated window test.");
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory,"Assets","Windows","app.ico"));
        if(placeTestWindow){
            var areas=Microsoft.UI.Windowing.DisplayArea.FindAll();
            var target=Microsoft.UI.Windowing.DisplayArea.Primary;
            // Index the WinRT vector directly. Its IEnumerable projection can fail with E_NOINTERFACE.
            for(int index=0;index<areas.Count;index++)
            {
                var area=areas[index];
                if(area.IsPrimary)continue;
                target=area;
                break;
            }
            var bounds=target.WorkArea;
            AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(bounds.X,bounds.Y,Math.Min(1100,bounds.Width),Math.Min(720,bounds.Height)));
            App.RecordStartup(target.IsPrimary ? "Using primary monitor" : "Using secondary monitor");
        }
        Page.Loaded += async (_,_) => await Run(async () => {
            if(vault==null)return;
            api.Token = vault.Read();
            if (api.Token == null) throw new InvalidOperationException("Сначала войдите через обычный запуск Alo.");
            await OpenHome();
        });
        timer.Tick += async (_,_) => { if (!working && !polling) { polling=true; try { await RefreshMessages(); await CheckRing(); } catch(Exception e) { Error(e); } finally { polling=false; } } };
        Closed += (_,_) =>
        {
            timer.Stop();
            lifetime.Cancel();
            try { voice?.Dispose(); sounds.Dispose(); api.Dispose(); }
            finally { lease?.Dispose(); }
        };
    }
    private void Error(Exception e) { if(lifetime.IsCancellationRequested)return; Notice.Message=e is InvalidOperationException or HttpRequestException { StatusCode: not null } ? e.Message : "Не удалось связаться с сервером или открыть данные профиля."; Notice.IsOpen=true; }
    private async Task Run(Func<Task> action)
    {
        if(working || lifetime.IsCancellationRequested)return;
        working=true; Page.IsHitTestVisible=false; Notice.IsOpen=false;
        try { await action(); } catch(Exception e) { Error(e); } finally { working=false; Page.IsHitTestVisible=true; }
    }
    private async Task<JsonElement> Call(string action, object? data=null) => await api.Call(action,data,lifetime.Token);
    private async Task LoginWith(bool password)
    {
        if (vault != null) throw new InvalidOperationException("Вход и регистрация доступны при обычном запуске Alo.");
        var name=NameInput.Text.Trim();
        if(name.Length==0)return;
        var result=password ? await Call("login",new {login=name,password=PasswordInput.Password}) : await Call("register",new {name});
        PasswordInput.Password=""; api.Token=result.GetProperty("token").GetString();
        await OpenHome();
    }
    private async void Register(object sender,RoutedEventArgs e)=>await Run(()=>LoginWith(false));
    private async void SignIn(object sender,RoutedEventArgs e)=>await Run(()=>LoginWith(true));
    private async Task OpenHome(int preferred=0)
    {
        var result=await Call("spaces"); selfId=result.GetProperty("user").GetProperty("id").GetInt32(); Profile.Text=result.GetProperty("user").GetProperty("name").GetString();
        Login.Visibility=Visibility.Collapsed; Home.Visibility=Visibility.Visible;
        var items=Items(result,"spaces"); savingSelection=true;
        try { Spaces.ItemsSource=items; Spaces.SelectedItem=items.FirstOrDefault(x=>x.Id==preferred)??items.FirstOrDefault(); }
        finally { savingSelection=false; }
        await LoadRooms(); timer.Start();
    }
    private static Item[] Items(JsonElement body,string key)=>body.GetProperty(key).EnumerateArray().Select(x=>new Item(x.GetProperty("id").GetInt32(),x.GetProperty("name").GetString()!)).ToArray();
    private async Task LoadRooms()
    {
        space=(Spaces.SelectedItem as Item)?.Id??0; room=peer=0; revision++; ResetHistory();
        var items=Array.Empty<Item>();
        if(space!=0) { var result=await Call("state",new {sid=space}); VoiceRooms.ItemsSource=result.GetProperty("rooms").EnumerateArray().Where(x=>x.GetProperty("kind").GetString()=="voice").Select(x=>new Item(x.GetProperty("id").GetInt32(),x.GetProperty("name").GetString()!)).ToArray();VoiceRooms.SelectedIndex=0; items=result.GetProperty("rooms").EnumerateArray().Where(x=>x.GetProperty("kind").GetString()=="text").Select(x=>new Item(x.GetProperty("id").GetInt32(),x.GetProperty("name").GetString()!)).ToArray(); }
        savingSelection=true; try { Rooms.ItemsSource=items; Rooms.SelectedItem=items.FirstOrDefault(); } finally { savingSelection=false; }
        InviteButton.IsEnabled=space!=0; await LoadRoom();
    }
    private void ResetHistory(){ reply=null;Composer.PlaceholderText="Написать сообщение";CallButton.Visibility=peer!=0?Visibility.Visible:Visibility.Collapsed; lines=[]; History.ItemsSource=lines; }
    private async Task LoadRoom()
    {
        var selected=Rooms.SelectedItem as Item; room=selected?.Id??0; peer=0; revision++; ResetHistory();
        RoomTitle.Text=selected==null?"Выбери или создай сообщество":"# "+selected.Name;
        Composer.IsEnabled=room!=0; await RefreshMessages();
    }
    private async void SpaceChanged(object sender,SelectionChangedEventArgs e){if(!savingSelection)await Run(LoadRooms);}
    private async void RoomChanged(object sender,SelectionChangedEventArgs e){if(!savingSelection)await Run(LoadRoom);}
    private async Task RefreshMessages()
    {
        if(room==0 && peer==0){if(voice is { } only)await only.Sync(await Call("state",new {sid=only.Space}),lifetime.Token);return;}
        var version=++revision;
        var result=peer!=0?await Call("direct",new {peer}):await Call("state",new {sid=space,rid=room});
        if(voice is { } call && !lifetime.IsCancellationRequested){var state=peer==0&&space==call.Space?result:await Call("state",new {sid=call.Space});if(voice==call){await call.Sync(state,lifetime.Token);call.CheckCapture();foreach(var id in call.Names.Keys){var level=preferences.Levels(id.ToString());call.SetLevel(id,Math.Min(1,level.Voice/100),Math.Min(1,level.Stream/100));}PeopleInVoice.Text=call.Participants;if(watching!=0&&!call.Streams.Contains(watching)){watching=0;Player.Visibility=Visibility.Collapsed;}}}
        if(version!=revision || lifetime.IsCancellationRequested)return;
        var next=result.GetProperty("messages").EnumerateArray().Select(x=>new Line(x.GetProperty("id").GetInt32(),x.GetProperty("name").GetString()!,x.GetProperty("body").GetString()!,x.GetProperty("filename").GetString(),x.GetProperty("quote").GetString(),x.GetProperty("liked").GetInt32()!=0,x.GetProperty("uid").GetInt32())).ToArray();
        if(next.SequenceEqual(lines))return; lines=next; History.ItemsSource=lines;
        if(lines.Length>0)History.ScrollIntoView(lines[^1]);
    }
    private async void Send(object sender,RoutedEventArgs e)=>await Run(SendText);
    private async void ComposerKey(object sender,KeyRoutedEventArgs e){if(e.Key==VirtualKey.Enter){e.Handled=true;await Run(SendText);}}
    private async Task SendText(){var text=Composer.Text.Trim();if(text.Length==0 || room==0 && peer==0)return;
        if(peer!=0)await Call("direct_send",new {peer,text,reply}); else await Call("send",new {sid=space,rid=room,text,reply}); Composer.Text="";reply=null;Composer.PlaceholderText="Написать сообщение";await Cue("message-out"); await RefreshMessages();}
    private ContentDialog Dialog(string title,object content,string confirm)=>new(){XamlRoot=Page.XamlRoot,Title=title,Content=content,PrimaryButtonText=confirm,CloseButtonText="Закрыть",RequestedTheme=ElementTheme.Dark};
    private async Task<string?> Ask(string title){var field=new TextBox();Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(field,"PromptInput");var d=Dialog(title,field,"Продолжить");return await d.ShowAsync()==ContentDialogResult.Primary?field.Text.Trim():null;}
    private async void Create(object sender,RoutedEventArgs e){var name=await Ask("Название сообщества");if(!string.IsNullOrEmpty(name))await Run(async()=>await OpenHome((await Call("create",new {name})).GetProperty("id").GetInt32()));}
    private async void Join(object sender,RoutedEventArgs e){var invite=await Ask("Код приглашения");if(!string.IsNullOrEmpty(invite))await Run(async()=>await OpenHome((await Call("join",new {invite})).GetProperty("id").GetInt32()));}
    private async void Invite(object sender,RoutedEventArgs e){await Run(async()=>{var result=await Call("invite",new {sid=space});var data=new DataPackage();data.SetText(result.GetProperty("invite").GetString());Clipboard.SetContent(data);RoomTitle.Text="Код приглашения скопирован";});}
    private async void Bind(object sender,RoutedEventArgs e){var login=new TextBox{Header="Логин"};var pass=new PasswordBox{Header="Пароль от 12 символов"};var panel=new StackPanel();panel.Children.Add(login);panel.Children.Add(pass);
        if(await Dialog("Вход на другом устройстве",panel,"Сохранить").ShowAsync()==ContentDialogResult.Primary)await Run(async()=>{await Call("bind_login",new {login=login.Text,password=pass.Password});pass.Password="";});}
    private async void Friends(object sender,RoutedEventArgs e)
    {
        await Run(async()=>{var data=await Call("contacts");var people=data.GetProperty("people").EnumerateArray().ToArray();
            var choice=new ListView{MaxHeight=350,ItemsSource=people.Select(x=>x.GetProperty("name").GetString()+" · "+(x.GetProperty("status").GetString() switch {"friend"=>"Друг","received"=>"Входящая заявка","sent"=>"Заявка отправлена",_=>"Добавить в друзья"})).ToArray()};
            Page.IsHitTestVisible=true;
            if(await Dialog("Друзья и заявки",choice,"Открыть").ShowAsync()!=ContentDialogResult.Primary||choice.SelectedIndex<0)return;
            var person=people[choice.SelectedIndex];var id=person.GetProperty("id").GetInt32();
            if(person.GetProperty("status").GetString()=="friend"){peer=id;room=0;revision++;savingSelection=true;try{Rooms.SelectedItem=null;}finally{savingSelection=false;}ResetHistory();RoomTitle.Text=person.GetProperty("name").GetString();Composer.IsEnabled=true;await RefreshMessages();}
            else if(person.GetProperty("status").GetString()!="sent")await Call("friend",new {peer=id});
        });
    }
}









