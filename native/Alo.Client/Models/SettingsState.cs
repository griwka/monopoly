using System.Text.Json;
namespace Alo.Client.Models;
public sealed record PeerLevels(double Voice=100,double Stream=100);
public enum StreamEncoderMode { Auto, Hardware, Software }
public sealed record SettingsState {
 public int Version {get;init;}=1;
 public double EventVolume {get;init;}=20;
 public Dictionary<string,bool> Sounds {get;init;}=new();
 public string Microphone {get;init;}="default-mic";
 public string? InputDeviceName {get;init;}
 public string? OutputDeviceName {get;init;}
 public string Output {get;init;}="default-output";
 public double MicGain {get;init;}=100;
 public double OutputVolume {get;init;}=100;
 public bool NoiseSuppression {get;init;}=true;
 public string Theme {get;init;}="original";
 public bool Motion {get;init;}=true;
 public string? AccentHex {get;init;}
 public bool DoNotDisturb {get;init;}
 public Dictionary<string,LocalProfileDecor> OnlineDecor {get;init;}=new(StringComparer.Ordinal);
 public string Resolution {get;init;}="1080p";
 public int Fps {get;init;}=60;
 public int Bitrate {get;init;}=6;
 public bool ShareAudio {get;init;}=false;
 public StreamEncoderMode StreamEncoder {get;init;}=StreamEncoderMode.Auto;
 public Dictionary<string,PeerLevels> Peers {get;init;}=new();
 public Dictionary<string,ProfileData> Profiles {get;init;}=new(StringComparer.OrdinalIgnoreCase);
 public bool SoundEnabled(string id)=>!Sounds.TryGetValue(id,out var enabled)||enabled;
 public PeerLevels Levels(string id)=>Peers.TryGetValue(id,out var value)?value:new();
 public SettingsState Copy()=>this with {Sounds=new(Sounds),Peers=new(Peers),Profiles=new(Profiles,StringComparer.OrdinalIgnoreCase),OnlineDecor=new(OnlineDecor,StringComparer.Ordinal)};
}
public static class SettingsRules {
 public static readonly string[] SoundIds=["startup","message-in","message-out","mention","dm","reaction","friend-request","incoming-call","outgoing-call","call-connected","call-ended","call-declined","voice-join","voice-leave","mic-on","mic-off","deafen-on","deafen-off","stream-start","stream-stop","record-start","record-stop","file-complete","connection-lost","reconnected","error","ui-click","success"];
 public static readonly string[] ThemeIds=["amoled","contrast","ember","forest","glacier","lavender","light","matcha","midnight","original","paper","rose"];
 public static readonly string[] Microphones=["default-mic","usb-mic","headset-mic"];
 public static readonly string[] Outputs=["default-output","headset-output","speakers"];
 public static int[] Rates(string resolution,int fps)=>resolution switch {"480p"=>[2,3],"720p"=>[4,6],"1080p"=>[6,8,12],"1440p" when fps==60=>[21,32],"1440p"=>[12,16],_=>[]};
 public static bool Range(double v,double max)=>double.IsFinite(v)&&v>=0&&v<=max;
 public static bool ValidAccent(string? hex) =>
    hex is null || hex.Length == 7 && hex[0] == '#' && hex.Skip(1).All(Uri.IsHexDigit);
 public static bool ValidDeviceName(string? name) =>
    name is null || name.Length is > 0 and <= 256 && !name.Any(char.IsControl);
 public static bool ValidDecor(LocalProfileDecor? decor) => decor != null &&
    (decor.Banner == null || SocialState.BannerIds.Contains(decor.Banner, StringComparer.Ordinal)) &&
    (decor.Effect == null || OnlineProfileRules.EffectIds.Contains(decor.Effect, StringComparer.Ordinal));
 public static bool ShouldPlay(string id, SettingsState state, string? serverStatus, bool preview = false) =>
    SoundIds.Contains(id, StringComparer.Ordinal) && state.EventVolume > 0 &&
    (preview || !state.DoNotDisturb && serverStatus != "Не беспокоить" && state.SoundEnabled(id));
 public static double PlaybackFactor(double master, double peer, bool deafened) =>
    deafened ? 0 : Math.Clamp(master, 0, 100) * Math.Clamp(peer, 0, 100) / 10_000;
 public static bool Valid(SettingsState? s)=>s!=null&&s.Version==1&&Enum.IsDefined(s.StreamEncoder)&&ValidAccent(s.AccentHex)&&ValidDeviceName(s.InputDeviceName)&&ValidDeviceName(s.OutputDeviceName)
    &&s.OnlineDecor!=null&&s.OnlineDecor.All(pair=>pair.Key.Length is >0 and <=2048 && ValidDecor(pair.Value))&&Range(s.EventVolume,100)&&Range(s.MicGain,200)&&Range(s.OutputVolume,100)&&Microphones.Contains(s.Microphone)&&Outputs.Contains(s.Output)&&ThemeIds.Contains(s.Theme)&&(s.Fps is 30 or 60)&&Rates(s.Resolution,s.Fps).Contains(s.Bitrate)&&s.Sounds!=null&&s.Sounds.Keys.All(id=>SoundIds.Contains(id))&&s.Peers!=null&&s.Peers.Values.All(p=>p!=null&&Range(p.Voice,200)&&Range(p.Stream,200))&&s.Profiles!=null&&s.Profiles.Values.All(p=>p!=null&&!string.IsNullOrWhiteSpace(p.Name)&&p.Name.Length<=32&&p.Bio!=null&&p.Bio.Length<=160&&SocialState.AvatarIds.Contains(p.Avatar)&&SocialState.BannerIds.Contains(p.Banner)&&SocialState.FrameIds.Contains(p.Frame)&&SocialState.StatusIds.Contains(p.Status));
}
public sealed class SettingsStore {
 public string PathName {get;}
 public SettingsStore(string path)=>PathName=path;
 public static SettingsStore Local()
 {
    var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Alo");
    if (Environment.GetEnvironmentVariable("ALO_SMOKE_PORT") != null)
    {
        var testDirectory = Environment.GetEnvironmentVariable("ALO_SMOKE_SETTINGS_DIR");
        if (string.IsNullOrEmpty(testDirectory) || !Path.IsPathFullyQualified(testDirectory))
            throw new InvalidOperationException("Set ALO_SMOKE_SETTINGS_DIR to an absolute path for isolated window tests.");
        directory = testDirectory;
    }

    return new SettingsStore(Path.Combine(directory, "demo-settings.json"));
 }
 public (SettingsState Value,string? Warning) Load(){try{if(!File.Exists(PathName))return(new(),null);var s=JsonSerializer.Deserialize<SettingsState>(File.ReadAllText(PathName));if(s!=null)s=s with {
   AccentHex=SettingsRules.ValidAccent(s.AccentHex)?s.AccentHex:null,
   StreamEncoder=Enum.IsDefined(s.StreamEncoder)?s.StreamEncoder:StreamEncoderMode.Auto,
   OnlineDecor=s.OnlineDecor?.Where(pair=>pair.Key.Length is >0 and <=2048 && SettingsRules.ValidDecor(pair.Value))
       .ToDictionary(pair=>pair.Key,pair=>pair.Value,StringComparer.Ordinal)??new(StringComparer.Ordinal)
 };if(!SettingsRules.Valid(s))return(new(),"Настройки повреждены или несовместимы. Используются значения по умолчанию.");return(s!.Copy(),null);}catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException){return(new(),"Не удалось прочитать настройки. Используются значения по умолчанию.");}}
 public void Save(SettingsState s){if(!SettingsRules.Valid(s))throw new ArgumentException("Некорректные настройки.");var path=Path.GetFullPath(PathName);Directory.CreateDirectory(Path.GetDirectoryName(path)!);var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";try{File.WriteAllText(temp,JsonSerializer.Serialize(s,new JsonSerializerOptions{WriteIndented=true}));File.Move(temp,path,true);}finally{if(File.Exists(temp))File.Delete(temp);}}
}

