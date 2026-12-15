using Alo.Client.Services.Streaming;
using System.Collections.Immutable;
using Alo.Client.Models;
namespace Alo.Client.Services;
public enum UiAction { JoinVoice, LeaveVoice, SetMicrophone, SetDeafen, SetPeerVolume, SendMessage, StartShare, ChangeShare, StopShare, WatchShare, StopWatching, CreateCommunity, Invite, Settings, OpenProfile, Search, StartRecording, StopRecording, SetViewerVolume, ReconnectVoice, SignInNickname, SignInPassword, SignOut, JoinCommunity, UpdateCommunity, CreateChannel, RenameChannel, SendFriendRequest, AcceptFriend, DeclineFriend, OpenDm, UploadAttachment, DownloadAttachment, SendSticker, React, DeleteMessage, UpdateProfile, StartCall, SimulateIncomingCall, AcceptCall, DeclineCall, EndCall, SaveSettings, TestMicrophone, TestOutput, RotateInvite, CancelFriendRequest, RemoveFriend, Typing, ReadSearchContext, UpdateProfileStyle }
public sealed record UiRequest(UiAction Action,string? TargetId=null,string? Text=null,bool? Enabled=null,double? Volume=null,double? StreamVolume=null,CaptureOptions? Capture=null,string? StreamId=null,string? DemoFailure=null,string? RoomId=null,string? ReplyId=null,AttachmentInfo? Attachment=null,string? Emoji=null,string? Sticker=null,ProfileData? Profile=null,string? DemoPassword=null,SettingsState? Preferences=null,
    ConversationKey? Conversation=null, MessageKey? Message=null, MessageKey? Reply=null, VoiceRoomKey? VoiceRoom=null, long? RingKey=null, VoiceCommandScope? VoiceScope=null, StreamCommandScope? StreamScope=null, AccountEdit? AccountEdit=null, StyleEdit? StyleEdit=null)
{
    internal SourceLease? Source { get; init; }
    internal string? RecordingFolder { get; init; }
}
public readonly record struct StreamCommandScope(long Share, long View, long Record)
{
    internal static StreamCommandScope From(ShareSnapshot s) => new(s.Generation, s.Viewer?.Generation ?? 0, s.Recording?.Generation ?? 0);
}
public readonly record struct VoiceCommandScope(long Epoch, long Generation, VoiceRoomKey? Room)
{
    internal static VoiceCommandScope From(AppSnapshot s) => new(s.AuthEpoch, s.Voice.Generation, s.Voice.Room);
    internal bool Matches(AppSnapshot s) => s.Auth == AuthPhase.SignedIn && this == From(s);
}
public sealed record UiResult(bool Success,string Message,string Code="ok",string? DataId=null, string? InviteCode=null,
    ImmutableArray<SearchHit>? SearchHits=null, ImmutableArray<ContextLine>? SearchContext=null);
public interface IAloCommands { Task<UiResult> ExecuteAsync(UiRequest request,CancellationToken cancellationToken=default); }
public sealed class DemoCommands:IAloCommands {
 public SocialState Social {get;}
 private readonly int delayMs;
 public DemoCommands(SocialState? social=null,int delayMs=320){Social=social??new();this.delayMs=delayMs;}
 public async Task<UiResult> ExecuteAsync(UiRequest r,CancellationToken cancellationToken=default) {
  await Task.Delay(delayMs,cancellationToken);
  cancellationToken.ThrowIfCancellationRequested();
  if(!Social.SignedIn && r.Action is not (UiAction.SignInNickname or UiAction.SignInPassword))return new(false,"Сначала войдите в Alo.","unauthorized");
  if(r.DemoFailure is "transfer_failed")return new(false,"Передача не удалась. Повторите попытку.","transfer_failed");
  if(r.DemoFailure is "permission_denied")return new(false,"Доступ отклонён. Выберите другой источник или повторите попытку.","permission_denied");
  if(r.DemoFailure is "source_lost")return new(false,"Источник больше недоступен. Выберите другой источник.","source_lost");
  if(r.DemoFailure is "device_lost")return new(false,"Микрофон недоступен. Выберите другое устройство.","device_lost");
  if(r.DemoFailure is "ended")return new(false,"Ведущий завершил показ. Вы остаётесь в голосовом канале.","ended");
  if(r.Action==UiAction.SendMessage && string.IsNullOrWhiteSpace(r.Text) && r.Emoji==null)return new(false,"Введите сообщение.","invalid_input");
  if(r.Action is UiAction.StartShare or UiAction.ChangeShare){
   if(r.Capture is null || r.Capture.SourceId is not ("monitor-1" or "monitor-2" or "window-1" or "window-2" or "camera-1"))return new(false,"Выберите источник.","invalid_source");
   var c=r.Capture;
   if(c.Fps is not (30 or 60))return new(false,"Выберите 30 или 60 кадров/с.","invalid_quality");
   int[] rates=c.Resolution switch {"480p"=>[2,3],"720p"=>[4,6],"1080p"=>[6,8,12],"1440p" when c.Fps==60=>[21,32],"1440p"=>[12,16],_=>[]};
   if(!rates.Contains(c.BitrateMbps))return new(false,c.Resolution=="1440p"&&c.Fps==60?"Выберите 21 или 32 Мбит/с для 1440p60.":"Выберите допустимый профиль качества.","invalid_quality");
  }
  if((r.Action is UiAction.WatchShare or UiAction.StopWatching or UiAction.SetViewerVolume) && string.IsNullOrEmpty(r.StreamId))return new(false,"Трансляция не найдена.","not_found");
  if(r.Volume is <0 or >200 || r.StreamVolume is <0 or >200)return new(false,"Недопустимый уровень громкости.","invalid_input");
  if(r.Action is UiAction.JoinVoice or UiAction.LeaveVoice or UiAction.ReconnectVoice){if(!Social.Communities.Any(c=>c.Rooms.Any(room=>room.Id==r.TargetId&&room.Voice)))return new(false,"Голосовой канал не найден.","not_found");}
  if((r.Action is UiAction.SetMicrophone or UiAction.SetDeafen)&&r.Enabled==null)return new(false,"Не задано состояние устройства.","invalid_input");
  if(r.Action==UiAction.SaveSettings)return SettingsRules.Valid(r.Preferences)?new(true,"Настройки приняты."):new(false,"Проверьте параметры настроек.","invalid_input");
  if(r.Action==UiAction.TestMicrophone)return SettingsRules.Microphones.Contains(r.TargetId)?new(true,"Демонстрационная проверка микрофона."):new(false,"Выберите другой микрофон.","device_lost");
  if(r.Action==UiAction.TestOutput)return SettingsRules.Outputs.Contains(r.TargetId)?new(true,"Демонстрационная проверка выхода."):new(false,"Выберите другое устройство.","device_lost");
  var result=Social.Apply(r);return new(result.Ok,result.Message,result.Code,result.Id);
 }
}
