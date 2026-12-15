using Alo.Client.Models;
using Alo.Client.Services;
using Alo.Client.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
namespace Alo.Client;

public sealed partial class MainWindow {
 private readonly SettingsStore settingsStore;
 private SettingsState settings=new();
 private SoundService? soundService;
 private SettingsDialog? activeSettings;
 private bool automaticDnd;
 private long previewEpoch = -1;
 private bool settingsOpen,closed;
 private string? demoAccount,settingsWarning;
 private SoundService Sounds => soundService ??= new SoundService(CreateSoundTrace());
 private Action<string>? CreateSoundTrace()
 {
    if (authorization == null || App.TestPort == null ||
        Environment.GetEnvironmentVariable("ALO_M05_SOUND_TRACE") is not { Length: > 0 } path ||
        !Path.IsPathFullyQualified(path)) return null;
    var sync = new object();
    return line =>
    {
        lock (sync)
        {
            try { File.AppendAllText(path, line + Environment.NewLine); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    };
 }
 private void InitializeSettings(bool demo = true)
 {
    var result = settingsStore.Load();
    settings = result.Value;
    settingsWarning = result.Warning;
    ApplyTheme();
    if (!demo) return;
    foreach(var p in new[]{artem,mira}){var v=settings.Levels(p.Id);p.Volume=v.Voice;p.StreamVolume=v.Stream;}
    Closed+=(_,_)=>{closed=true;soundService?.Dispose();};
    Root.Loaded+=async(_,_)=>{if(settingsWarning!=null){AuthError.Severity=InfoBarSeverity.Warning;AuthError.Message=settingsWarning;AuthError.IsOpen=true;}if(App.TestPort==null)await PlayEvent("startup");};
 }
 private void ApplyTheme(){var t=ThemeService.WithAccent(ThemeService.Read(settings.Theme),settings.AccentHex);ThemeService.Apply(Root,t);AppWindow.TitleBar.ButtonForegroundColor=ThemeService.Parse(t.Colors["text"]);AppWindow.TitleBar.ButtonInactiveForegroundColor=ThemeService.Parse(t.Colors["muted"]);}
 private bool Persist(SettingsState value,bool notify=true){try{settingsStore.Save(value);settings=value.Copy();return true;}catch(Exception){if(notify)Notify("Не удалось записать настройки. Проверьте доступ к локальной папке Alo.",true);return false;}}
 private async Task<UiResult> CommitSettings(SettingsState next){try{var r=await commands.ExecuteAsync(new(UiAction.SaveSettings,Preferences:next.Copy()));if(!r.Success)return r;if(!Persist(next,false))return new(false,"Не удалось сохранить настройки. Проверьте доступ к папке Alo.","storage_error");ApplyTheme();return new(true,"Настройки сохранены.");}catch(Exception){return new(false,"Не удалось применить настройки.","error");}}
 private async void SettingsClick(object sender,RoutedEventArgs e)
 {
    if(settingsOpen||sourceDialogOpen||busy||closed)return;
    settingsOpen=true;
    try
    {
        using var sample = new SoundService(CreateSoundTrace());
        var online = authorization;
        var snapshot = online?.Coordinator.Snapshot;
        SettingsDialog dialog;
        if (online != null && snapshot?.Account is { } account)
        {
            previewEpoch=snapshot.AuthEpoch;
            dialog=new(settings,sample,draft=>SaveOnlineSettings(snapshot.AuthEpoch,draft),online.Coordinator,
                snapshot.AuthEpoch,account.Profile.Name,()=>soundService?.Stop());
        }
        else if (online == null)
            dialog=new(settings,commands,sample,CommitSettings);
        else return;
        activeSettings=dialog;
        dialog.XamlRoot=Root.XamlRoot;
        dialog.FitHeight(Root.ActualHeight);
        var result=online!=null?await ShowOnlineDialog(dialog):await dialog.ShowAsync();
        if (closed) return;
        if (dialog.GoToProfile)
        {
            if(online==null)ShowProfile();
            else if(snapshot?.AuthEpoch==OnlineState.AuthEpoch)ShowOnlineAccount();
        }
        else if(result==ContentDialogResult.Primary)Notify("Настройки сохранены.");
    }
    catch(Exception) { if(!closed)Notify("Не удалось открыть настройки. Проверьте ресурсы приложения.",true); }
    finally { activeSettings=null;settingsOpen=false;previewEpoch=-1; }
 }

 private async Task<UiResult> SaveOnlineSettings(long epoch, SettingsState draft)
 {
    if (closed || OnlineState.AuthEpoch != epoch) return new(false,"Сеанс изменился.","stale_session");
    var next=SettingsDraftMerge.Merge(settings,draft,true);
    if(!Persist(next,false)) return new(false,"Не удалось сохранить настройки.","storage_error");
    ApplyTheme();
    soundService?.Stop();
    soundService?.SetVolume(next.EventVolume);
    UpdateNotificationMode(OnlineState);
    await authorization!.Coordinator.ApplyVoicePreferences(epoch,next);
    return new(true,"Настройки сохранены.");
 }

 private void UpdateNotificationMode(AppSnapshot snapshot)
 {
    bool silent = settings.DoNotDisturb || snapshot.Account?.ServerStatus == "Не беспокоить";
    if (silent && !automaticDnd)
    {
        pendingSounds.Clear();
        soundService?.Stop();
    }
    automaticDnd = silent;
    if (activeSettings != null && previewEpoch != -1 && previewEpoch != snapshot.AuthEpoch)
        _ = activeSettings.DrainForClose();
 }

 private async Task PlayEvent(string id)
 {
    if(closed || activeSettings?.IsPreviewing == true ||
        !SettingsRules.ShouldPlay(id,settings,authorization?.Coordinator.Snapshot.Account?.ServerStatus))return;
    try{await Sounds.PlayAsync(id,settings);}catch(Exception){/* Audio failure must not invalidate an otherwise successful command. */}
 }
 private void CommandSound(UiRequest request,UiResult result){if(!result.Success){_ = PlayEvent("error");return;}var id=request.Action switch{UiAction.JoinVoice=>"voice-join",UiAction.LeaveVoice=>"voice-leave",UiAction.SetMicrophone=>request.Enabled==true?"mic-on":"mic-off",UiAction.SetDeafen=>request.Enabled==true?"deafen-on":"deafen-off",UiAction.SendMessage or UiAction.SendSticker=>"message-out",UiAction.React=>"reaction",UiAction.StartShare=>"stream-start",UiAction.StopShare=>"stream-stop",UiAction.StartRecording=>"record-start",UiAction.StopRecording=>"record-stop",UiAction.ReconnectVoice=>"reconnected",UiAction.StartCall=>"outgoing-call",UiAction.SimulateIncomingCall=>"incoming-call",UiAction.AcceptCall=>"call-connected",UiAction.DeclineCall=>"call-declined",UiAction.EndCall=>"call-ended",UiAction.DownloadAttachment or UiAction.UploadAttachment=>"file-complete",UiAction.AcceptFriend or UiAction.CreateCommunity=>"success",_=>null};if(id!=null)_=PlayEvent(id);}
 private bool SavePeerLevels(Participant p,double voice,double stream){var next=settings.Copy();next.Peers[p.Id]=new(voice,stream);if(!Persist(next))return false;p.Volume=voice;p.StreamVolume=stream;return true;}
 private void RestoreDemoProfile(string login){if(commands is not DemoCommands)return;demoAccount=login.Trim();var p=settings.Profiles.TryGetValue(demoAccount,out var saved)?saved:new ProfileData(login.Trim(),"На связи","В сети","classic","ember-orbit","none");Social.Apply(new(UiAction.UpdateProfile,Profile:p));}
 private bool RememberProfile(){if(demoAccount==null||commands is not DemoCommands)return true;var next=settings.Copy();next.Profiles[demoAccount]=Social.Profile;return Persist(next);}
 private void AnimateNewMessage(string? id){if(!settings.Motion||id==null||!messageRows.TryGetValue(id,out var row)||!new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)return;var animation=new DoubleAnimation{From=0.25,To=1,Duration=new Duration(TimeSpan.FromMilliseconds(240)),EnableDependentAnimation=true};var sb=new Storyboard();Storyboard.SetTarget(animation,row);Storyboard.SetTargetProperty(animation,"Opacity");sb.Children.Add(animation);sb.Begin();}
}
