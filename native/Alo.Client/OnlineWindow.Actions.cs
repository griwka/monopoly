using Alo.Client.Models;
using Alo.Client.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using System.Text.Json;

namespace Alo.Client;

public sealed partial class OnlineWindow
{
    private int? reply;
    private long? activeRing, dismissed;
    private static Item[] Inputs()=>new[]{new Item(-1,"По умолчанию")}.Concat(Enumerable.Range(0,NAudio.Wave.WaveInEvent.DeviceCount).Select(i=>new Item(i,NAudio.Wave.WaveInEvent.GetCapabilities(i).ProductName))).ToArray();
    [System.Runtime.InteropServices.DllImport("winmm.dll")] private static extern uint waveOutGetNumDevs();
    [System.Runtime.InteropServices.DllImport("winmm.dll",CharSet=System.Runtime.InteropServices.CharSet.Unicode)] private static extern uint waveOutGetDevCapsW(nuint device,nint caps,uint size);
    private static Item[] Outputs(){
        var values=new List<Item>{new(-1,"По умолчанию")};var cap=System.Runtime.InteropServices.Marshal.AllocHGlobal(84);
        try{for(int i=0;i<waveOutGetNumDevs();i++)if(waveOutGetDevCapsW((nuint)i,cap,84)==0)values.Add(new(i,System.Runtime.InteropServices.Marshal.PtrToStringUni(cap+8)??i.ToString()));}
        finally{System.Runtime.InteropServices.Marshal.FreeHGlobal(cap);} return values.ToArray();
    }
    private VoiceRoom OpenVoice(long sid,long rid,JsonElement ice){
        var input=Inputs().FirstOrDefault(d=>d.Name==preferences.InputDeviceName)?.Id??-1;var output=Outputs().FirstOrDefault(d=>d.Name==preferences.OutputDeviceName)?.Id??-1;
        var call=new VoiceRoom(api,selfId,sid,rid,ice,true,input,output){Gain=preferences.MicGain/100,NoiseSuppression=preferences.NoiseSuppression};call.Frame+=ShowFrame;return call;
    }
    private bool checkingRing;
    private readonly SettingsStore settingsStore=SettingsStore.Local();
    private SettingsState preferences=SettingsStore.Local().Load().Value;
    private readonly SoundService sounds=new();
    private async Task Cue(string id){if(smoke)return;try{await sounds.PlayAsync(id,preferences);}catch(FileNotFoundException){}}
    private async void Dial(object sender,RoutedEventArgs e)=>await Run(async()=>{
        if(activeRing is long current){await Call("hangup",new{key=current});activeRing=null;CallButton.Content="Позвонить";return;}if(voice!=null||peer==0)return;
        var ring=await Call("dial",new{peer});activeRing=ring.GetProperty("key").GetInt64();CallButton.Content="Отменить вызов";RoomTitle.Text="Вызываем собеседника…";await Cue("outgoing-call");
    });
    private async Task CheckRing()
    {
        if(checkingRing||api.Token==null)return;checkingRing=true;
        try{
            var ring=await Call("ring");
            if(!ring.TryGetProperty("key",out var key)){if(activeRing!=null){if(voice?.Space<0){voice.Dispose();voice=null;ClearVoice();}activeRing=null;CallButton.Content="Позвонить";RoomTitle.Text="Звонок завершён";await Cue("call-ended");}return;}
            long k=key.GetInt64();bool accepted=ring.GetProperty("accepted").GetBoolean();
            if(ring.GetProperty("incoming").GetBoolean()&&!accepted&&dismissed!=k){
                if(voice!=null){await Call("hangup",new{key=k});return;}
                dismissed=k;await Cue("incoming-call");var answer=await Dialog("Входящий звонок",ring.GetProperty("name").GetString()!,"Ответить").ShowAsync();
                if(answer!=ContentDialogResult.Primary){await Call("hangup",new{key=k});return;}
                await Call("answer",new{key=k});accepted=true;
            }
            activeRing=k;
            if(accepted&&voice==null){
                var info=await Call("voice",new{sid=k,rid=k});
                try{voice=OpenVoice(k,k,info.GetProperty("iceServers"));}catch{await Call("hangup",new{key=k});throw;}
                VoiceTools.Visibility=Visibility.Visible;VoiceButton.Content="Завершить звонок";Spaces.IsEnabled=VoiceRooms.IsEnabled=false;RoomTitle.Text=ring.GetProperty("name").GetString();await Cue("call-connected");
            }
        }finally{checkingRing=false;}
    }
    private async void Upload(object sender,RoutedEventArgs e)=>await Run(async()=>{
        if(peer==0&&room==0)return;
        var picker=new FileOpenPicker();picker.FileTypeFilter.Add("*");WinRT.Interop.InitializeWithWindow.Initialize(picker,WinRT.Interop.WindowNative.GetWindowHandle(this));
        var file=await picker.PickSingleFileAsync();if(file==null)return;
        using var stream=await file.OpenStreamForReadAsync();if(stream.Length<1||stream.Length>8*1024*1024)throw new InvalidOperationException("Можно отправить файл размером от 1 байта до 8 МиБ.");
        var bytes=new byte[(int)stream.Length];await stream.ReadExactlyAsync(bytes,lifetime.Token);var content=Convert.ToBase64String(bytes);var name=file.Name;
        if(peer!=0)await Call("direct_upload",new{peer,content,name,reply});else await Call("upload",new{sid=space,rid=room,content,name});
        reply=null;await Cue("file-complete");await RefreshMessages();
    });
    private async void MessageClick(object sender,ItemClickEventArgs e){
        if(e.ClickedItem is not Line m)return;
        var list=new ComboBox{Header=m.Name,ItemsSource=new[]{"Ответить",m.Liked?"Снять реакцию":"Поставить реакцию"}.Concat(m.File!=null?new[]{"Сохранить файл"}:Array.Empty<string>()).Concat(m.Author==selfId&&peer==0?new[]{"Удалить сообщение"}:Array.Empty<string>()).ToArray(),SelectedIndex=0};
        if(await Dialog("Сообщение",list,"Продолжить").ShowAsync()!=ContentDialogResult.Primary)return;
        await Run(async()=>{
            switch(list.SelectedItem as string){
                case "Ответить":reply=m.Id;Composer.PlaceholderText="Ответ для "+m.Name;Composer.Focus(FocusState.Programmatic);return;
                case "Сохранить файл":
                    var save=new FileSavePicker{SuggestedFileName=Path.GetFileNameWithoutExtension(m.File)};var extension=Path.GetExtension(m.File);if(string.IsNullOrWhiteSpace(extension)||extension.Length>12||!extension.Skip(1).All(char.IsLetterOrDigit))extension=".bin";
                    save.FileTypeChoices.Add("Вложение",[extension]);WinRT.Interop.InitializeWithWindow.Initialize(save,WinRT.Interop.WindowNative.GetWindowHandle(this));var file=await save.PickSaveFileAsync();if(file==null)return;
                    var result=peer!=0?await Call("direct_download",new{peer,mid=m.Id}):await Call("download",new{sid=space,rid=room,mid=m.Id});var raw=Convert.FromBase64String(result.GetProperty("content").GetString()!);
                    await Windows.Storage.FileIO.WriteBytesAsync(file,raw);await Cue("file-complete");return;
                case "Удалить сообщение":await Call("delete_message",new{sid=space,rid=room,mid=m.Id});break;
                default:if(peer!=0)await Call("direct_react",new{peer,mid=m.Id,on=!m.Liked});else await Call("react",new{sid=space,rid=room,mid=m.Id,on=!m.Liked});await Cue("reaction");break;
            }await RefreshMessages();
        });
    }
    private async void Mix(object sender,RoutedEventArgs e){
        if(voice is not {} call)return;var panel=new StackPanel{Spacing=8};var levels=new Dictionary<int,(Slider Voice,Slider Game)>();
        foreach(var (id,name) in call.Names){var old=preferences.Levels(id.ToString());panel.Children.Add(new TextBlock{Text=name});var a=new Slider{Header="Голос, %",Minimum=0,Maximum=100,Value=Math.Min(100,old.Voice)};var b=new Slider{Header="Трансляция, %",Minimum=0,Maximum=100,Value=Math.Min(100,old.Stream)};panel.Children.Add(a);panel.Children.Add(b);levels.Add(id,(a,b));}
        if(await Dialog("Громкость участников",new ScrollViewer{Content=panel,MaxHeight=400},"Сохранить").ShowAsync()!=ContentDialogResult.Primary)return;
        await Run(()=>{var next=preferences.Copy();foreach(var (id,l) in levels){next.Peers[id.ToString()]=new(l.Voice.Value,l.Game.Value);call.SetLevel(id,l.Voice.Value/100,l.Game.Value/100);}settingsStore.Save(next);preferences=next;return Task.CompletedTask;});
    }
    private async void Manage(object sender,RoutedEventArgs e){
        if(space==0||voice!=null)return;
        var kind=new ComboBox{ItemsSource=new[]{"Создать текстовый канал","Создать голосовой канал","Переименовать сообщество","Переименовать выбранный текстовый канал","Обновить код приглашения"},SelectedIndex=0};
        var name=new TextBox{Header="Название",MaxLength=50};var panel=new StackPanel{Spacing=8};panel.Children.Add(kind);panel.Children.Add(name);
        if(await Dialog("Настройки сообщества",panel,"Сохранить").ShowAsync()!=ContentDialogResult.Primary)return;
        await Run(async()=>{switch(kind.SelectedIndex){
            case 0:case 1:await Call("room",new{sid=space,name=name.Text,kind=kind.SelectedIndex==0?"text":"voice"});break;
            case 2:await Call("rename_space",new{sid=space,name=name.Text});break;
            case 3:await Call("rename_room",new{sid=space,rid=room,name=name.Text});break;
            case 4:await Call("rotate_invite",new{sid=space});break;
        }await OpenHome(space);});
    }
    private async void Preferences(object sender,RoutedEventArgs e){
        var name=new TextBox{Header="Имя",Text=Profile.Text};var level=new Slider{Header="Громкость событий, %",Minimum=0,Maximum=100,Value=preferences.EventVolume};
        var theme=new ComboBox{Header="Тема",ItemsSource=SettingsRules.ThemeIds,SelectedItem=preferences.Theme};var panel=new StackPanel{Spacing=8};panel.Children.Add(name);panel.Children.Add(theme);panel.Children.Add(level);
        var input=new ComboBox{Header="Микрофон (для следующего подключения)",ItemsSource=Inputs(),DisplayMemberPath="Name"};input.SelectedItem=((Item[])input.ItemsSource).FirstOrDefault(d=>d.Name==preferences.InputDeviceName)??((Item[])input.ItemsSource)[0];
        var output=new ComboBox{Header="Динамики или наушники",ItemsSource=Outputs(),DisplayMemberPath="Name"};output.SelectedItem=((Item[])output.ItemsSource).FirstOrDefault(d=>d.Name==preferences.OutputDeviceName)??((Item[])output.ItemsSource)[0];
        var gain=new Slider{Header="Усиление микрофона, %",Minimum=0,Maximum=200,Value=preferences.MicGain};var noise=new CheckBox{Content="Шумоподавление RNNoise",IsChecked=preferences.NoiseSuppression};panel.Children.Add(input);panel.Children.Add(output);panel.Children.Add(gain);panel.Children.Add(noise);
        var soundNames=JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"Assets","Sounds","manifest.json"))).RootElement.GetProperty("sounds").EnumerateArray().ToDictionary(x=>x.GetProperty("id").GetString()!,x=>x.GetProperty("name").GetString());
        var toggles=new Dictionary<string,CheckBox>();foreach(var id in SettingsRules.SoundIds){var row=new StackPanel{Orientation=Orientation.Horizontal};var toggle=new CheckBox{Content=soundNames.GetValueOrDefault(id)??id,IsChecked=preferences.SoundEnabled(id)};var preview=new Button{Content="Прослушать"};preview.Click+=async(_,_)=>await sounds.PlayAsync(id,preferences with{EventVolume=level.Value},true);row.Children.Add(toggle);row.Children.Add(preview);panel.Children.Add(row);toggles.Add(id,toggle);}
        if(await Dialog("Профиль и настройки",new ScrollViewer{Content=panel,MaxHeight=460},"Сохранить").ShowAsync()!=ContentDialogResult.Primary)return;
        await Run(async()=>{if(name.Text!=Profile.Text){var user=(await Call("spaces")).GetProperty("user");await Call("account",new{name=name.Text,bio=user.TryGetProperty("bio",out var bio)?bio.GetString():"",status=user.TryGetProperty("status",out var st)?st.GetString():"В сети",@private=user.TryGetProperty("private",out var priv)&&priv.GetInt32()!=0});Profile.Text=name.Text;}
            var next=preferences with{InputDeviceName=(input.SelectedItem as Item)?.Name,OutputDeviceName=(output.SelectedItem as Item)?.Name,MicGain=gain.Value,NoiseSuppression=noise.IsChecked==true,EventVolume=level.Value,Theme=(string)theme.SelectedItem,Sounds=toggles.ToDictionary(x=>x.Key,x=>x.Value.IsChecked==true)};settingsStore.Save(next);preferences=next;if(voice!=null){voice.Gain=next.MicGain/100;voice.NoiseSuppression=next.NoiseSuppression;}ThemeService.Apply(Page,ThemeService.Read(preferences.Theme));});
    }
}



