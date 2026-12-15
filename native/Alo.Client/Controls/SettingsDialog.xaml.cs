using Alo.Client.Models;
using Alo.Client.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Text.Json;
namespace Alo.Client.Controls;
public sealed partial class SettingsDialog:ContentDialog {
 public sealed record Choice(string Id,string Name);
 private readonly IAloCommands? commands; private readonly SettingsState original; private readonly SoundService sounds; private readonly Func<SettingsState,Task<UiResult>> commit;
 private readonly Dictionary<string,ToggleSwitch> soundToggles=new(); private bool pending, initialized; public bool GoToProfile {get;private set;}
 private readonly Choice[] mics=[new("default-mic","По умолчанию (демо)"),new("usb-mic","USB-микрофон (демо)"),new("headset-mic","Микрофон гарнитуры (демо)")];
 private readonly Choice[] outputs=[new("default-output","По умолчанию (демо)"),new("headset-output","Наушники (демо)"),new("speakers","Динамики (демо)")];
 public SettingsDialog(SettingsState state, IAloCommands commands, SoundService sounds, Func<SettingsState,Task<UiResult>> commit)
    : this(state, sounds, commit, commands, null, 0, null, null) { }

 internal SettingsDialog(SettingsState state, SoundService sounds, Func<SettingsState,Task<UiResult>> commit,
    SessionCoordinator owner, long epoch, string name, Action stopAutomatic)
    : this(state, sounds, commit, null, owner, epoch, name, stopAutomatic) { }

 private SettingsDialog(SettingsState state, SoundService sounds, Func<SettingsState,Task<UiResult>> commit,
    IAloCommands? commands, SessionCoordinator? owner, long epoch, string? name, Action? stopAutomatic)
 {
    this.commands=commands;original=state.Copy();this.sounds=sounds;this.commit=commit;
    audioOwner=owner;authEpoch=epoch;this.stopAutomatic=stopAutomatic;
    InitializeComponent();
    if (owner == null)
    {
        MicDevice.ItemsSource=mics;MicDevice.SelectedValue=state.Microphone;
        OutputDevice.ItemsSource=outputs;OutputDevice.SelectedValue=state.Output;
    }
    else ConfigureOnline(name);
    Gain.Value=state.MicGain;GainValue.Text=$"{state.MicGain:0}%";OutputLevel.Value=state.OutputVolume;OutputValue.Text=$"{state.OutputVolume:0}%";
    Noise.IsOn=state.NoiseSuppression;EventLevel.Value=state.EventVolume;EventValue.Text=$"{state.EventVolume:0}%";
    Dnd.IsOn=state.DoNotDisturb;AccentInput.Text=state.AccentHex??"";MotionSwitch.IsOn=state.Motion;
    ThemePicker.ItemsSource=SettingsRules.ThemeIds.Select(ThemeService.Read).OrderBy(t=>t.Id=="original"?0:1).ThenBy(t=>t.Name).ToArray();
    ThemePicker.SelectedValue=state.Theme;ResolutionPicker.SelectedItem=state.Resolution;
    FpsPicker.SelectedItem=state.Fps.ToString();FillBitrates();BitratePicker.SelectedItem=state.Bitrate.ToString();
    EncoderPicker.SelectedIndex=(int)state.StreamEncoder;
    ShareAudio.IsOn=state.ShareAudio;BuildSounds();initialized=true;PageSelector.SelectedIndex=0;UpdateTheme();
    Closing+=OnClosing;
    Closed+=(_,_)=>{dialogClosed=true;sounds.Stop();};
 }
 private void OutputLevelChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs args)
 {
    if (OutputValue != null) OutputValue.Text = $"{args.NewValue:0}%";
 }
 private void SectionChanged(object sender,SelectionChangedEventArgs e){if(!initialized)return;var panels=new[]{VoiceSettings,SoundSettings,ThemeSettings,StreamSettings,ProfileSettings};for(int i=0;i<panels.Length;i++)panels[i].Visibility=PageSelector.SelectedIndex==i?Visibility.Visible:Visibility.Collapsed;StatusBar.IsOpen=false;SettingsScroll.ChangeView(null,0,null,true);}
 private void BuildSounds(){using var doc=JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"Assets","Sounds","manifest.json")));string? category=null;foreach(var s in doc.RootElement.GetProperty("sounds").EnumerateArray().OrderBy(x=>x.GetProperty("category").GetString())){string id=s.GetProperty("id").GetString()!,name=s.GetProperty("name").GetString()!,group=s.GetProperty("category").GetString()!;if(category!=group){category=group;SoundRows.Children.Add(new TextBlock{Text=group,Style=(Style)Application.Current.Resources["AloSection"]});}var grid=new Grid{ColumnSpacing=12};grid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});grid.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});grid.ColumnDefinitions.Add(new ColumnDefinition{Width=GridLength.Auto});var label=new TextBlock{Text=name,TextWrapping=TextWrapping.Wrap,VerticalAlignment=VerticalAlignment.Center,Foreground=(Brush)Application.Current.Resources["AloText"]};grid.Children.Add(label);var toggle=new ToggleSwitch{IsOn=original.SoundEnabled(id),OnContent="Вкл.",OffContent="Выкл.",MinWidth=95};Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle,name+": звук события");Grid.SetColumn(toggle,1);grid.Children.Add(toggle);soundToggles.Add(id,toggle);var play=new Button{Content="▶",Style=(Style)Application.Current.Resources["AloButton"],VerticalAlignment=VerticalAlignment.Center};Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(play,"Прослушать: "+name);ToolTipService.SetToolTip(play,"Прослушать: "+name);play.Click+=async(_,_)=>await PreviewSound(id,EventLevel.Value);Grid.SetColumn(play,2);grid.Children.Add(play);SoundRows.Children.Add(new Border{Background=(Brush)Application.Current.Resources["AloPanel"],CornerRadius=new CornerRadius(8),Padding=new Thickness(10),Child=grid});}}
 private async Task PreviewSound(string id,double volume)
 {
    if (dialogClosed || pending) return;
    if (volume <= 0) { sounds.Stop(); Status("Увеличьте громкость для прослушивания.",false); return; }
    stopAutomatic?.Invoke();
    try { await sounds.PlayAsync(id,original with {EventVolume=volume},true); if(!dialogClosed)Status("Прослушивание · "+volume.ToString("0")+"%",false); }
    catch(Exception) { if(!dialogClosed)Status("Не удалось воспроизвести сигнал. Проверьте устройство вывода.",true); }
 }
 public void FitHeight(double height){if(height>0)SettingsScroll.MaxHeight=Math.Clamp(height-260,140,495);}
 private void GainChanged(object sender,Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e){if(GainValue!=null)GainValue.Text=$"{e.NewValue:0}%";}
 private void EventLevelChanged(object sender,Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e){if(EventValue!=null)EventValue.Text=$"{e.NewValue:0}%";if(initialized)sounds.SetVolume(e.NewValue);}
 private void EnableSoundsClick(object sender,RoutedEventArgs e){foreach(var t in soundToggles.Values)t.IsOn=true;}
 private void DisableSoundsClick(object sender,RoutedEventArgs e){foreach(var t in soundToggles.Values)t.IsOn=false;sounds.Stop();}
 private void StopSoundClick(object sender,RoutedEventArgs e)=>sounds.Stop();
 private void ThemeChanged(object sender,SelectionChangedEventArgs e){if(initialized)UpdateTheme();}
 private void UpdateTheme(){if(ThemePicker.SelectedItem is not ThemePreset preset)return;var hex=AccentInput.Text.Trim();
 var t=ThemeService.WithAccent(preset,SettingsRules.ValidAccent(hex)?hex:null);PreviewBackground.Background=ThemeService.Brush(t,"bg");PreviewSidebar.Background=ThemeService.Brush(t,"side");PreviewChannel.Foreground=PreviewName.Foreground=PreviewMessage.Foreground=ThemeService.Brush(t,"text");PreviewVoice.Foreground=ThemeService.Brush(t,"muted");PreviewAccent.Background=ThemeService.Brush(t,"accent");PreviewSend.Foreground=new SolidColorBrush(ThemeService.AccentInk(t));}
 private void QualityChanged(object sender,SelectionChangedEventArgs e){if(initialized)FillBitrates();}
 private void FillBitrates(){if(!int.TryParse(FpsPicker.SelectedItem as string,out int fps))return;var rates=SettingsRules.Rates(ResolutionPicker.SelectedItem as string??"1080p",fps).Select(n=>n.ToString()).ToArray();var old=BitratePicker.SelectedItem as string;BitratePicker.ItemsSource=rates;BitratePicker.SelectedItem=rates.Contains(old)?old:rates.FirstOrDefault();}
 private void Status(string text,bool error){StatusBar.Message=text;StatusBar.Severity=error?InfoBarSeverity.Error:InfoBarSeverity.Informational;StatusBar.IsOpen=true;}
 private void Busy(bool value){pending=value;PendingBar.Visibility=value?Visibility.Visible:Visibility.Collapsed;IsPrimaryButtonEnabled=!value;TestMic.IsEnabled=TestOutput.IsEnabled=PageSelector.IsEnabled=!value;}
 private async void TestMicClick(object sender,RoutedEventArgs e){if(pending)return;if(audioOwner!=null){await RunDeviceTest(true);return;}Busy(true);MicMeter.Value=0;try{var r=await commands!.ExecuteAsync(new(UiAction.TestMicrophone,TargetId:MicDevice.SelectedValue as string,DemoFailure:MicDenied.IsChecked==true?"permission_denied":MicLost.IsChecked==true?"device_lost":null));if(!r.Success){Status("Микрофон недоступен. Нажмите «Выбрать другой» или проверьте разрешения Windows. "+r.Message,true);return;}for(int i=0;i<8;i++){MicMeter.Value=Math.Min(100,(20+i*9%53)*Gain.Value/100);await Task.Delay(130);}MicMeter.Value=0;Status("Проверка завершена. Уровень был имитирован; реальный микрофон не использован.",false);}catch(Exception){Status("Проверка не удалась. Выберите другой микрофон.",true);}finally{Busy(false);}}
 private void OtherMicClick(object sender,RoutedEventArgs e){if(pending)return;if(audioOwner!=null){LoadDevices();return;}MicDevice.SelectedIndex=(MicDevice.SelectedIndex+1)%mics.Length;MicDenied.IsChecked=MicLost.IsChecked=false;MicMeter.Value=0;Status("Выбрано другое демонстрационное устройство. Повторите проверку.",false);}
 private async void TestOutputClick(object sender,RoutedEventArgs e){if(pending)return;if(audioOwner!=null){await RunDeviceTest(false);return;}Busy(true);try{var r=await commands!.ExecuteAsync(new(UiAction.TestOutput,TargetId:OutputDevice.SelectedValue as string));if(r.Success)await sounds.PlayAsync("success",original with {EventVolume=OutputLevel.Value},true);else Status(r.Message,true);}catch(Exception){Status("Не удалось проверить выход.",true);}finally{Busy(false);}}
 private void OpenProfileClick(object sender,RoutedEventArgs e){if(pending)return;GoToProfile=true;Hide();}
 private SettingsState Draft()=>original with {
    Microphone=audioOwner==null?(string)MicDevice.SelectedValue:original.Microphone,
    Output=audioOwner==null?(string)OutputDevice.SelectedValue:original.Output,
    InputDeviceName=audioOwner==null?original.InputDeviceName:DeviceName(MicDevice),
    OutputDeviceName=audioOwner==null?original.OutputDeviceName:DeviceName(OutputDevice),
    AccentHex=string.IsNullOrWhiteSpace(AccentInput.Text)?null:AccentInput.Text.Trim().ToUpperInvariant(),
    StreamEncoder=(StreamEncoderMode)EncoderPicker.SelectedIndex,
    DoNotDisturb=Dnd.IsOn,MicGain=Gain.Value,OutputVolume=OutputLevel.Value,NoiseSuppression=Noise.IsOn,EventVolume=EventLevel.Value,Sounds=soundToggles.ToDictionary(p=>p.Key,p=>p.Value.IsOn),Theme=(string)ThemePicker.SelectedValue,Motion=MotionSwitch.IsOn,Resolution=(string)ResolutionPicker.SelectedItem,Fps=int.Parse((string)FpsPicker.SelectedItem),Bitrate=int.Parse((string)BitratePicker.SelectedItem),ShareAudio=ShareAudio.IsOn};
 private async void SaveClick(ContentDialog sender,ContentDialogButtonClickEventArgs e){e.Cancel=true;if(pending)return;var d=e.GetDeferral();try{Busy(true);var next=Draft();if(!SettingsRules.Valid(next)){Status("Проверьте значения настроек.",true);return;}var result=await commit(next);if(!result.Success){Status(result.Message,true);return;}e.Cancel=false;}catch(Exception){Status("Не удалось сохранить настройки. Повторите попытку.",true);}finally{Busy(false);d.Complete();}}
}
