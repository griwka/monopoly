using System.ComponentModel;
namespace Alo.Client.Models;
public sealed class Participant : INotifyPropertyChanged {
 public string Id {get; init;} = ""; private string name=""; public string Name {get=>name;set{if(name==value)return;name=value;Changed(nameof(Name));}} private string avatar="",frame="none"; public string Avatar {get=>avatar;set{if(avatar==value)return;avatar=value;Changed(nameof(Avatar));}} public string Frame {get=>frame;set{if(frame==value)return;frame=value;Changed(nameof(Frame));}}
 private bool speaking, muted, deafened, sharing;
 private double volume=100, streamVolume=100;
 public bool Speaking {get=>speaking;set=>Set(ref speaking,value,nameof(Speaking));}
 public bool Muted {get=>muted;set=>Set(ref muted,value,nameof(Muted));}
 public bool Deafened {get=>deafened;set=>Set(ref deafened,value,nameof(Deafened));}
 public bool Sharing {get=>sharing;set=>Set(ref sharing,value,nameof(Sharing));}
 public double Volume {get=>volume;set {if(volume==value)return;volume=value;Changed(nameof(Volume));}}
 public double StreamVolume {get=>streamVolume;set {if(streamVolume==value)return;streamVolume=value;Changed(nameof(StreamVolume));}}
 public bool AudibleSpeaking=>Speaking&&!Muted;
 public string Status=>string.Join(" · ", new[]{AudibleSpeaking?"Говорит":null,Muted?"Микрофон выкл.":null,Deafened?"Звук выкл.":null,Sharing?"Показывает экран":null}.Where(x=>x!=null).DefaultIfEmpty("В канале"));
 private void Set(ref bool field,bool value,string name){if(field==value)return;field=value;Changed(name);Changed(nameof(Status));Changed(nameof(AudibleSpeaking));}
 public event PropertyChangedEventHandler? PropertyChanged;
 private void Changed(string name)=>PropertyChanged?.Invoke(this,new PropertyChangedEventArgs(name));
}
public sealed record CaptureSource(string Id,string Name,string Details,string Preview,bool Monitor, bool Camera=false);
public sealed record CaptureOptions(string SourceId,string Resolution,int Fps,bool IncludeAudio,int BitrateMbps=6,
    StreamEncoderMode Encoder=StreamEncoderMode.Auto);
