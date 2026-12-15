using System.Collections.Immutable;
using Alo.Client.Models;
using Alo.Client.Services;

// Runs the actual linked production model/adapter, not a second implementation.
var demo=new DemoCommands(delayMs:0);var state=demo.Social;int passed=0,failed=0;
async Task Check(string name,Func<Task> test){try{await test();Console.WriteLine("PASS "+name);passed++;}catch(Exception e){Console.WriteLine("FAIL "+name+": "+e.Message);failed++;}}
void Assert(bool b,string reason="unexpected state"){if(!b)throw new Exception(reason);}
async Task<UiResult> Ok(UiRequest request){var r=await demo.ExecuteAsync(request);Assert(r.Success,r.Code+": "+r.Message);return r;}
async Task Error(UiRequest request,string code){var r=await demo.ExecuteAsync(request);Assert(!r.Success&&r.Code==code,$"Expected {code}, got {r.Code}");}
string community="",room="",voice="",message="",attachment="",dm="";
await Check("S3-01 unauthenticated operations blocked",()=>Error(new(UiAction.CreateCommunity,Text:"No login"),"unauthorized"));
await Check("S3-02 blank nickname rejected",()=>Error(new(UiAction.SignInNickname,Text:"  "),"invalid_input"));
await Check("S3-03 password required for password flow",()=>Error(new(UiAction.SignInPassword,Text:"Griwka"),"invalid_input"));
await Check("S3-04 nickname sign-in without invite",async()=>{await Ok(new(UiAction.SignInNickname,Text:"Griwka"));Assert(state.SignedIn&&state.Profile.Name=="Griwka");});
await Check("S3-05 initial community and chat",()=>{Assert(state.Communities.Single().Name=="Monopoliya"&&state.History("monopoliya-general").Count()==3);return Task.CompletedTask;});
await Check("S3-06 community creation with default channels",async()=>{community=(await Ok(new(UiAction.CreateCommunity,Text:"Test room"))).DataId!;var c=state.Communities.Single(x=>x.Id==community);room=c.Rooms.Single(x=>!x.Voice).Id;voice=c.Rooms.Single(x=>x.Voice).Id;Assert(c.Owner&&c.Rooms.Any(x=>x.Name=="Игровая"));});
await Check("S3-07 duplicate community rejected",()=>Error(new(UiAction.CreateCommunity,Text:"TEST ROOM"),"duplicate"));
await Check("S3-08 invalid invite code",()=>Error(new(UiAction.JoinCommunity,Text:"BAD"),"not_found"));
await Check("S3-09 valid invite guest role",async()=>{await Ok(new(UiAction.JoinCommunity,Text:"ALO-GUEST"));Assert(!state.Communities.Single(x=>x.Id=="guest").Owner);});
await Check("S3-10 repeat join does not duplicate",async()=>{await Ok(new(UiAction.JoinCommunity,Text:"alo-guest"));Assert(state.Communities.Count(x=>x.Id=="guest")==1);});
await Check("S3-11 member denied community settings",()=>Error(new(UiAction.UpdateCommunity,TargetId:"guest",Text:"Renamed"),"forbidden"));
await Check("S3-12 member denied channel creation",()=>Error(new(UiAction.CreateChannel,TargetId:"guest",Text:"test"),"forbidden"));
await Check("S3-13 owner renames community",async()=>{await Ok(new(UiAction.UpdateCommunity,TargetId:community,Text:"New room"));Assert(state.Communities.Single(x=>x.Id==community).Name=="New room");});
await Check("S3-14 add and rename text channel",async()=>{var id=(await Ok(new(UiAction.CreateChannel,TargetId:community,Text:"news"))).DataId;await Ok(new(UiAction.RenameChannel,TargetId:community,RoomId:id,Text:"новости"));Assert(state.RoomTitle(id!)=="новости");});
await Check("S3-15 add voice channel",async()=>{var id=(await Ok(new(UiAction.CreateChannel,TargetId:community,Text:"Рейд",Enabled:true))).DataId;Assert(state.Communities.Single(x=>x.Id==community).Rooms.Single(x=>x.Id==id).Voice);});
await Check("S3-16 copyable unique invite",async()=>{var r=await Ok(new(UiAction.Invite,TargetId:community));Assert(r.Message.StartsWith("ALO-")&&r.Message!="ALO-DEMO");});
await Check("S3-17 accept incoming request",async()=>{await Ok(new(UiAction.AcceptFriend,TargetId:"nika"));Assert(state.Friends.Any(x=>x.Id=="nika")&&!state.Incoming.Any(x=>x.Id=="nika"));});
await Check("S3-18 repeated acceptance rejected",()=>Error(new(UiAction.AcceptFriend,TargetId:"nika"),"not_found"));
await Check("S3-19 decline request",async()=>{state.Incoming.Add(new("decline","Decline"));await Ok(new(UiAction.DeclineFriend,TargetId:"decline"));Assert(!state.Incoming.Any(x=>x.Id=="decline")&&!state.Friends.Any(x=>x.Id=="decline"));});
await Check("S3-20 send friend request",async()=>{await Ok(new(UiAction.SendFriendRequest,Text:"Alex"));Assert(state.Outgoing.Any(x=>x.Name=="Alex"));});
await Check("S3-21 duplicate request rejected",()=>Error(new(UiAction.SendFriendRequest,Text:"alex"),"duplicate"));
await Check("S3-22 DM available for accepted friend",async()=>{dm=(await Ok(new(UiAction.OpenDm,TargetId:"nika"))).DataId!;Assert(dm=="dm:nika"&&state.HasRoom(dm));});
await Check("S3-23 nonfriend DM rejected",()=>Error(new(UiAction.OpenDm,TargetId:"unknown"),"not_found"));
await Check("S3-24 message creates stable ID and correct room",async()=>{message=(await Ok(new(UiAction.SendMessage,TargetId:room,Text:"hello test"))).DataId!;Assert(state.History(room).Single(x=>x.Id==message).AuthorId==SocialState.Self);Assert(!state.History(dm).Any());});
await Check("S3-25 blank message rejected",()=>Error(new(UiAction.SendMessage,TargetId:room,Text:"  "),"invalid_input"));
await Check("S3-26 reply references message ID",async()=>{var id=(await Ok(new(UiAction.SendMessage,TargetId:room,Text:"reply",ReplyId:message))).DataId;Assert(state.Messages.Single(x=>x.Id==id).ReplyTo==message);});
await Check("S3-27 cross-room reply rejected",()=>Error(new(UiAction.SendMessage,TargetId:dm,Text:"reply",ReplyId:message),"not_found"));
await Check("S3-28 reaction toggles and remains in model",async()=>{await Ok(new(UiAction.React,TargetId:message,Text:"heart"));Assert(state.Messages.Single(x=>x.Id==message).Reaction=="heart");await Ok(new(UiAction.React,TargetId:message,Text:"heart"));Assert(state.Messages.Single(x=>x.Id==message).Reaction==null);});
await Check("S3-29 cannot delete peer message",()=>Error(new(UiAction.DeleteMessage,TargetId:"seed-1"),"forbidden"));
await Check("S3-30 delete own message",async()=>{await Ok(new(UiAction.DeleteMessage,TargetId:message));Assert(!state.Messages.Any(x=>x.Id==message));});
await Check("S3-31 send firm emoji",async()=>{var id=(await Ok(new(UiAction.SendMessage,TargetId:dm,Emoji:"happy"))).DataId;Assert(state.Messages.Single(x=>x.Id==id).Emoji=="happy");});
await Check("S3-32 invalid emoji rejected",()=>Error(new(UiAction.SendMessage,TargetId:dm,Emoji:"unknown"),"invalid_input"));
await Check("S3-33 send firm sticker",async()=>{var id=(await Ok(new(UiAction.SendSticker,TargetId:dm,Sticker:"hello"))).DataId;Assert(state.Messages.Single(x=>x.Id==id).Sticker=="hello");});
await Check("S3-34 upload file failure no mutation",async()=>{var count=state.Messages.Count;await Error(new(UiAction.UploadAttachment,TargetId:room,Attachment:new("demo.pdf",1024),DemoFailure:"transfer_failed"),"transfer_failed");Assert(state.Messages.Count==count);});
await Check("S3-35 upload PDF",async()=>{attachment=(await Ok(new(UiAction.UploadAttachment,TargetId:room,Attachment:new("demo.pdf",1024)))).DataId!;Assert(state.Messages.Single(x=>x.Id==attachment).Attachment?.Name=="demo.pdf");});
await Check("S3-36 upload photo",async()=>{var id=(await Ok(new(UiAction.UploadAttachment,TargetId:room,Attachment:new("demo.png",512,true,"Banners/ember-orbit.png")))).DataId;Assert(state.Messages.Single(x=>x.Id==id).Attachment?.IsPhoto==true);});
await Check("S3-37 download failure preserves state",async()=>{await Error(new(UiAction.DownloadAttachment,TargetId:attachment,DemoFailure:"transfer_failed"),"transfer_failed");Assert(!state.Messages.Single(x=>x.Id==attachment).Downloaded);});
await Check("S3-38 download completion",async()=>{await Ok(new(UiAction.DownloadAttachment,TargetId:attachment));Assert(state.Messages.Single(x=>x.Id==attachment).Downloaded);});
await Check("S3-39 global search returns exact room and message",async()=>{await Ok(new(UiAction.Search,Text:"DEMO.PDF"));Assert(state.Search("DEMO.PDF").Single().RoomId==room&&state.Search("DEMO.PDF").Single().Id==attachment);});
await Check("S3-40 no search results",()=>{Assert(!state.Search("no-such-item").Any());return Task.CompletedTask;});
await Check("S3-41 profile updates name + avatar/banner/frame",async()=>{await Ok(new(UiAction.UpdateProfile,Profile:new("Griwka 2","Hello","Отошёл","gamer","lunar-orbit","orbit")));Assert(state.Profile.Frame=="orbit"&&state.DisplayName("self")=="Griwka 2");});
await Check("S3-42 invalid profile preserves old state",async()=>{await Error(new(UiAction.UpdateProfile,Profile:state.Profile with{Avatar="missing"}),"invalid_input");Assert(state.Profile.Avatar=="gamer");});
await Check("S3-43 incoming call, accept, active, end",async()=>{await Ok(new(UiAction.SimulateIncomingCall,TargetId:"artem"));Assert(state.Call?.Phase==CallPhase.Incoming);await Ok(new(UiAction.AcceptCall,TargetId:"artem"));Assert(state.Call?.Phase==CallPhase.Active);await Ok(new(UiAction.EndCall,TargetId:"artem"));Assert(state.Call?.Phase==CallPhase.Ended);});
await Check("S3-44 outgoing call cancel",async()=>{await Ok(new(UiAction.StartCall,TargetId:"mira"));Assert(state.Call?.Phase==CallPhase.Outgoing);await Error(new(UiAction.StartCall,TargetId:"artem"),"busy");await Ok(new(UiAction.DeclineCall,TargetId:"mira"));Assert(state.Call?.Phase==CallPhase.Ended);});
await Check("S3-45 incoming decline",async()=>{await Ok(new(UiAction.SimulateIncomingCall,TargetId:"mira"));await Ok(new(UiAction.DeclineCall,TargetId:"mira"));Assert(state.Call?.Phase==CallPhase.Ended);});
await Check("S2-01 join generated voice channel",()=>Ok(new(UiAction.JoinVoice,TargetId:voice)));
await Check("S2-02 invalid voice channel",()=>Error(new(UiAction.JoinVoice,TargetId:room),"not_found"));
await Check("S2-03 monitor 2 1440p60 21 Mbps",()=>Ok(new(UiAction.StartShare,Capture:new("monitor-2","1440p",60,true,21))));
await Check("S2-04 monitor 2 1440p60 32 Mbps",()=>Ok(new(UiAction.ChangeShare,Capture:new("monitor-2","1440p",60,true,32))));
await Check("S2-05 disallowed quality",()=>Error(new(UiAction.StartShare,Capture:new("monitor-2","1440p",60,true,12)),"invalid_quality"));
await Check("S2-06 unknown source",()=>Error(new(UiAction.StartShare,Capture:new("invalid","1080p",60,true,6)),"invalid_source"));
await Check("S2-07 permission error",()=>Error(new(UiAction.ChangeShare,Capture:new("window-1","1080p",60,true,6),DemoFailure:"permission_denied"),"permission_denied"));
await Check("S2-08 source disappears",()=>Error(new(UiAction.ChangeShare,Capture:new("window-1","1080p",60,true,6),DemoFailure:"source_lost"),"source_lost"));
await Check("S2-09 viewer requires stream id",()=>Error(new(UiAction.WatchShare,TargetId:"artem"),"not_found"));
await Check("S2-10 peer volume range",()=>Error(new(UiAction.SetPeerVolume,TargetId:"artem",Volume:201,StreamVolume:40),"invalid_input"));
await Check("S2-11 separate volume values",()=>Ok(new(UiAction.SetPeerVolume,TargetId:"artem",Volume:20,StreamVolume:180)));
await Check("S2-12 microphone/device failure",()=>Error(new(UiAction.SetMicrophone,Enabled:true,DemoFailure:"device_lost"),"device_lost"));
await Check("S2-13 simultaneous flags and speech semantics",()=>{var p=new Participant{Name="Griwka",Speaking=true};p.Deafened=true;p.Sharing=true;Assert(p.AudibleSpeaking&&p.Status.Contains("Показывает экран"));p.Muted=true;Assert(!p.AudibleSpeaking&&p.Deafened&&p.Sharing&&p.Status.Contains("Микрофон выкл."));return Task.CompletedTask;});
await Check("S2-14 leave valid channel",()=>Ok(new(UiAction.LeaveVoice,TargetId:voice)));
await Check("S3-46 sign out",async()=>{await Ok(new(UiAction.SignOut));Assert(!state.SignedIn);});
await Check("S3-47 local password flow",async()=>{await Ok(new(UiAction.SignInPassword,Text:"Griwka",DemoPassword:"demo-only"));Assert(state.SignedIn);});
// Stage 4: same persistence and validation classes as the client.
var tmp=Path.Combine(Path.GetTempPath(),"alo-settings-tests-"+Guid.NewGuid().ToString("N"));
var store=new SettingsStore(Path.Combine(tmp,"settings.json"));
try {
 await Check("S4-01 fresh event volume 20%",()=>{var v=store.Load();Assert(v.Warning==null&&v.Value.EventVolume==20);return Task.CompletedTask;});
 await Check("S4-02 all 28 sounds enabled on first launch",()=>{var v=new SettingsState();Assert(SettingsRules.SoundIds.Length==28&&SettingsRules.SoundIds.Distinct().Count()==28&&SettingsRules.SoundIds.All(v.SoundEnabled));return Task.CompletedTask;});
 await Check("S4-03 12 unique theme IDs",()=>{Assert(SettingsRules.ThemeIds.Length==12&&SettingsRules.ThemeIds.Distinct().Count()==12);return Task.CompletedTask;});
 await Check("S4-04 actual disk round trip preserves disabled sound and 8% existing choice",()=>{var v=new SettingsState{EventVolume=8};v.Sounds["message-in"]=false;store.Save(v);var loaded=new SettingsStore(store.PathName).Load();Assert(loaded.Warning==null&&loaded.Value.EventVolume==8&&!loaded.Value.SoundEnabled("message-in")&&loaded.Value.SoundEnabled("message-out"));return Task.CompletedTask;});
 await Check("S4-05 endpoints 0 and 100",()=>{foreach(var level in new[]{0,100}){store.Save(new SettingsState{EventVolume=level});Assert(store.Load().Value.EventVolume==level);}return Task.CompletedTask;});
 await Check("S4-06 reject out-of-range volume",()=>Error(new(UiAction.SaveSettings,Preferences:new SettingsState{EventVolume=101}),"invalid_input"));
 await Check("S4-07 reject NaN",()=>Error(new(UiAction.SaveSettings,Preferences:new SettingsState{EventVolume=double.NaN}),"invalid_input"));
 await Check("S4-08 accept 1440p60 21 and 32",async()=>{foreach(var b in new[]{21,32})await Ok(new(UiAction.SaveSettings,Preferences:new SettingsState{Resolution="1440p",Fps=60,Bitrate=b}));});
 await Check("S4-09 reject old 1440p60 bitrate",()=>Error(new(UiAction.SaveSettings,Preferences:new SettingsState{Resolution="1440p",Fps=60,Bitrate=12}),"invalid_input"));
 await Check("S4-10 save devices, gain, suppression, motion, theme, quality",()=>{var v=new SettingsState{Microphone="usb-mic",Output="headset-output",MicGain=190,OutputVolume=75,NoiseSuppression=false,Motion=false,Theme="light",Resolution="1440p",Fps=60,Bitrate=32,ShareAudio=true};store.Save(v);var a=store.Load().Value;Assert(a.Microphone==v.Microphone&&a.Output==v.Output&&a.MicGain==190&&a.OutputVolume==75&&!a.NoiseSuppression&&!a.Motion&&a.Theme=="light"&&a.Resolution=="1440p"&&a.Fps==60&&a.Bitrate==32&&a.ShareAudio);return Task.CompletedTask;});
 await Check("S4-11 separate saved peer levels",()=>{var v=new SettingsState();v.Peers["artem"]=new(35,170);store.Save(v);var a=store.Load().Value;Assert(a.Levels("artem")==new PeerLevels(35,170)&&a.Levels("mira")==new PeerLevels());return Task.CompletedTask;});
 await Check("S4-12 profile round trip case insensitive login",()=>{var v=new SettingsState();v.Profiles["Griwka"]=new("Griwka","Тест","В сети","classic","ember-orbit","none");store.Save(v);Assert(store.Load().Value.Profiles["griwka"].Bio=="Тест");return Task.CompletedTask;});
 await Check("S4-13 corrupt JSON fallback",()=>{File.WriteAllText(store.PathName,"{invalid");var a=store.Load();Assert(a.Warning!=null&&a.Value.EventVolume==20);return Task.CompletedTask;});
 await Check("S4-14 unsupported schema fallback",()=>{File.WriteAllText(store.PathName,"{\"Version\":99}");var a=store.Load();Assert(a.Warning!=null&&a.Value.EventVolume==20);return Task.CompletedTask;});
 await Check("S4-15 failed validation leaves original disk contents intact",()=>{store.Save(new SettingsState{EventVolume=47});try{store.Save(new SettingsState{EventVolume=-1});throw new Exception("invalid save accepted");}catch(ArgumentException){}Assert(store.Load().Value.EventVolume==47);return Task.CompletedTask;});
 await Check("S4-16 copy isolates draft changes",()=>{var v=new SettingsState();var c=v.Copy();c.Sounds["message-in"]=false;c.Peers["artem"]=new(30,40);Assert(v.SoundEnabled("message-in")&&v.Levels("artem").Voice==100);return Task.CompletedTask;});
 await Check("S4-17 microphone denied",()=>Error(new(UiAction.TestMicrophone,TargetId:"default-mic",DemoFailure:"permission_denied"),"permission_denied"));
 await Check("S4-18 replacement microphone accepted",()=>Ok(new(UiAction.TestMicrophone,TargetId:"usb-mic")));
 await Check("S4-19 missing microphone rejected",()=>Error(new(UiAction.TestMicrophone,TargetId:"removed"),"device_lost"));
 await Check("S4-20 output device selection",()=>Ok(new(UiAction.TestOutput,TargetId:"headset-output")));
 await Check("S4-21 invalid sound id rejected",()=>{var v=new SettingsState();v.Sounds["unknown"]=false;Assert(!SettingsRules.Valid(v));return Task.CompletedTask;});
 await Check("S4-22 invalid theme rejected",()=>Error(new(UiAction.SaveSettings,Preferences:new SettingsState{Theme="unknown"}),"invalid_input"));
 await Check("S4-23 all sounds can be disabled persistently",()=>{var v=new SettingsState{Sounds=SettingsRules.SoundIds.ToDictionary(id=>id,_=>false)};store.Save(v);Assert(SettingsRules.SoundIds.All(id=>!store.Load().Value.SoundEnabled(id)));return Task.CompletedTask;});
 await Check("S4-24 existing 0% remains silent after reload",()=>{store.Save(new SettingsState{EventVolume=0});Assert(store.Load().Value.EventVolume==0);return Task.CompletedTask;});
} finally {if(Directory.Exists(tmp))Directory.Delete(tmp,true);}
Console.WriteLine($"LEGACY RESULT: {passed} passed, {failed} failed");
var legacyPassed = passed;
var legacyFailed = failed;
var ct = CancellationToken.None;
var firstChannel = new ConversationKey(ConversationKind.Channel, "shared", "first");
var secondChannel = new ConversationKey(ConversationKind.Channel, "shared", "second");
var directConversation = new ConversationKey(ConversationKind.Direct, "shared");
var demoChannel = new ConversationKey(ConversationKind.Channel, "monopoliya-general", "monopoliya");

DemoBackend BackendWithRooms(params Community[] communities)
{
    var isolatedState = new SocialState(seedDemoData: false);
    isolatedState.Communities.AddRange(communities);
    return new DemoBackend(new DemoCommands(isolatedState, delayMs: 0));
}

await Check("M02-01 empty account without demo data", async () =>
{
    IAloBackend backend = BackendWithRooms();
    Assert((await backend.GetBootstrapAsync(ct)).Account == null);
    Assert((await backend.ExecuteAsync(new(UiAction.SignInNickname, Text: "Пустой аккаунт"), ct)).Success);
    var bootstrap = await backend.GetBootstrapAsync(ct);
    Assert(bootstrap.Account?.Profile.Name == "Пустой аккаунт" && bootstrap.Communities.IsEmpty);
    Assert((await backend.GetContactsAsync(ct)).IsEmpty);
});
await Check("M02-02 community without channels", async () =>
{
    var backend = BackendWithRooms(new Community("empty", "Пустое", true, "", rooms: []));
    Assert((await backend.GetCommunityAsync("empty", ct)).Rooms.IsEmpty);
});
await Check("M02-03 voice-only community", async () =>
{
    var backend = BackendWithRooms(new Community("voice-only", "Голос", true, "", [new("v", "Голос", true)]));
    Assert((await backend.GetCommunityAsync("voice-only", ct)).Rooms.Single().Voice);
});
await Check("M02-04 text-only community", async () =>
{
    var backend = BackendWithRooms(new Community("text-only", "Чат", true, "", [new("room", "Чат")]));
    Assert(!(await backend.GetCommunityAsync("text-only", ct)).Rooms.Single().Voice);
});
await Check("M02-05 channel and direct keys with same ID", () =>
{
    Assert(firstChannel != directConversation);
    return Task.CompletedTask;
});
await Check("M02-06 channel keys across communities", () =>
{
    Assert(firstChannel != secondChannel);
    return Task.CompletedTask;
});
await Check("M02-07 scoped message IDs and histories", async () =>
{
    var source = new SocialState(seedDemoData: false);
    source.Communities.Add(new("first", "Первое", true, "", [new("shared", "Чат")]));
    source.Communities.Add(new("second", "Второе", false, "", [new("shared", "Чат")]));
    source.Friends.Add(new("shared", "Друг"));
    source.Messages.AddRange([
        new("same", "shared", "author", "Автор", "Первое", "14:00") { Conversation = firstChannel },
        new("same", "shared", "author", "Автор", "Второе", "14:00") { Conversation = secondChannel },
        new("same", "dm:shared", "author", "Автор", "Личное", "14:00"),
        new("unscoped", "shared", "author", "Автор", "Область неизвестна", "14:00")
    ]);
    var backend = new DemoBackend(new DemoCommands(source, delayMs: 0));
    var first = (await backend.GetHistoryAsync(firstChannel, ct)).Single();
    var second = (await backend.GetHistoryAsync(secondChannel, ct)).Single();
    var direct = (await backend.GetHistoryAsync(directConversation, ct)).Single();
    Assert(first.Text == "Первое" && second.Text == "Второе" && direct.Text == "Личное");
    Assert(new[] { first.Key, second.Key, direct.Key }.Distinct().Count() == 3);
    Assert(first.Key.Id == second.Key.Id && second.Key.Id == direct.Key.Id);
    Assert((await backend.ExecuteAsync(new(UiAction.React, TargetId: "same", Text: "heart"), ct)).Code == "ambiguous_target");
    Assert(source.Messages.All(message => message.Reaction == null));
});
await Check("M02-08 string voice room keys", () =>
{
    var roomKey = new VoiceRoomKey("monopoliya", "monopoliya-voice");
    var snapshot = new VoiceSnapshot(VoicePhase.Connected, 1, roomKey, false, false, [],
        new(SharePhase.Off, null, null, null, null, null));
    Assert(snapshot.Room?.RoomId == "monopoliya-voice");
    Assert(roomKey != new VoiceRoomKey("another", "monopoliya-voice"));
    return Task.CompletedTask;
});
await Check("M02-09 owner and ordinary membership", async () =>
{
    var backend = BackendWithRooms(new("owned", "Свое", true, ""), new("guest", "Чужое", false, ""));
    Assert((await backend.GetCommunityAsync("owned", ct)).Owner == true);
    Assert((await backend.GetCommunityAsync("guest", ct)).Owner == false);
});
await Check("M02-10 self ID belongs to data source", async () =>
{
    var backend = new DemoBackend(new DemoCommands(delayMs: 0));
    Assert((await backend.ExecuteAsync(new(UiAction.SignInNickname, Text: "Тест"), ct)).Success);
    var bootstrap = await backend.GetBootstrapAsync(ct);
    var snapshot = new AppSnapshot(1, 0, AuthPhase.SignedIn, ConnectionPhase.Unknown,
        bootstrap.Account! with { SelfId = "external-user" }, [], [], null,
        ImmutableDictionary<ConversationKey, ImmutableArray<MessageSnapshot>>.Empty,
        new(VoicePhase.Idle, 0, null, null, null, [], new(SharePhase.Off, null, null, null, null, null)),
        new(null, null, null, CallPhase.None, null), backend.Capabilities);
    Assert(bootstrap.Account!.SelfId == SocialState.Self);
    Assert(snapshot.Account!.SelfId == "external-user");
});
await Check("M02-11 unknown states remain unknown", async () =>
{
    var backend = new DemoBackend(new DemoCommands(delayMs: 0));
    Assert((await backend.ExecuteAsync(new(UiAction.SignInNickname, Text: "Тест"), ct)).Success);
    var account = (await backend.GetBootstrapAsync(ct)).Account!;
    var message = (await backend.GetHistoryAsync(demoChannel, ct))[0];
    var unknownPeer = new PeerSnapshot("peer", "Друг", null, null, null, null, null, null, null, null, null);
    Assert(account.Bound == null && account.Private == null && account.ServerStatus == null);
    Assert(message.TimestampUtc == null && message.QuoteText == null && message.DisplayTime == "18:17");
    Assert(unknownPeer.Muted == null && unknownPeer.Speaking == null && unknownPeer.Levels == null);
    Assert(new ContactSnapshot("peer", "Друг", Relationship.Unknown, null).Online == null);
    Assert(new ProfileSnapshot("Друг", null, null, null, null, null).Banner == null);
});
await Check("M02-12 previous snapshots do not change", async () =>
{
    var commands = new DemoCommands(delayMs: 0);
    var backend = new DemoBackend(commands);
    var previous = await backend.GetCommunityAsync("monopoliya", ct);
    var history = await backend.GetHistoryAsync(demoChannel, ct);
    commands.Social.Communities[0].Name = "Новое имя";
    commands.Social.Communities[0].Rooms.Clear();
    commands.Social.Messages[0].Reaction = "heart";
    Assert(previous.Name == "Monopoliya" && previous.Rooms.Length == 6);
    Assert(history[0].Liked == false && history[0].Likes == 0);
});
await Check("M02-13 settings copy isolates all dictionaries", () =>
{
    var initial = new SettingsState();
    var copy = initial.Copy();
    copy.Sounds["message-in"] = false;
    copy.Peers["artem"] = new(25, 50);
    copy.Profiles["test"] = new("Тест", "", "В сети", "classic", "ember-orbit", "none");
    Assert(initial.Sounds.Count == 0 && initial.Peers.Count == 0 && initial.Profiles.Count == 0);
    return Task.CompletedTask;
});
await Check("M02-14 backend delegates to injected DemoCommands", async () =>
{
    var commands = new DemoCommands(delayMs: 0);
    var backend = new DemoBackend(commands);
    Assert((await commands.ExecuteAsync(new(UiAction.SignInNickname, Text: "Общий источник"), ct)).Success);
    Assert((await backend.GetBootstrapAsync(ct)).Account?.Profile.Name == "Общий источник");
    var expected = await commands.ExecuteAsync(new(UiAction.SendMessage, DemoFailure: "transfer_failed"), ct);
    var actual = await backend.ExecuteAsync(new(UiAction.SendMessage, DemoFailure: "transfer_failed"), ct);
    Assert(actual == expected && !actual.Success);
});
await Check("M02-15 command mutates state and fresh history reflects it", async () =>
{
    var commands = new DemoCommands(delayMs: 0);
    var backend = new DemoBackend(commands);
    await backend.ExecuteAsync(new(UiAction.SignInNickname, Text: "Тест"), ct);
    var before = await backend.GetHistoryAsync(demoChannel, ct);
    var result = await backend.ExecuteAsync(new(UiAction.SendMessage, TargetId: demoChannel.Id, Text: "Новое"), ct);
    var after = await backend.GetHistoryAsync(demoChannel, ct);
    Assert(result.Success && commands.Social.Messages.Any(message => message.Id == result.DataId));
    Assert(before.Length + 1 == after.Length && after[^1].Key == new MessageKey(demoChannel, result.DataId!));
});
await Check("M02-16 cancelled read and in-flight command", async () =>
{
    var source = new SocialState();
    Assert((await new DemoCommands(source, delayMs: 0).ExecuteAsync(new(UiAction.SignInNickname, Text: "Тест"), ct)).Success);
    var backend = new DemoBackend(new DemoCommands(source, delayMs: Timeout.Infinite));
    using var cancel = new CancellationTokenSource();
    var operation = backend.ExecuteAsync(new(UiAction.CreateCommunity, Text: "Не создать"), cancel.Token);
    cancel.Cancel();
    try { await operation; throw new Exception("command ignored cancellation"); }
    catch (OperationCanceledException) { }
    try { await backend.GetContactsAsync(cancel.Token); throw new Exception("read ignored cancellation"); }
    catch (OperationCanceledException) { }
    Assert(source.Communities.Count == 1);
});
await Check("M02-17 legacy demo behavior stays available", async () =>
{
    var commands = new DemoCommands(delayMs: 0);
    var backend = new DemoBackend(commands);
    Assert((await backend.GetBootstrapAsync(ct)).Communities.Single().Name == "Monopoliya");
    Assert((await backend.GetContactsAsync(ct)).Count(contact => contact.Relationship == Relationship.Friend) == 2);
    Assert((await backend.GetContactsAsync(ct)).Single(contact => contact.Relationship == Relationship.Received).Id == "nika");
    Assert((await backend.GetHistoryAsync(demoChannel, ct)).Length == 3);
    Assert((await commands.ExecuteAsync(new(UiAction.SignInNickname, Text: "Тест"), ct)).Success);
    var created = await commands.ExecuteAsync(new(UiAction.CreateCommunity, Text: "Демо"), ct);
    Assert(created.Success && (await backend.GetCommunityAsync(created.DataId!, ct)).Rooms.Length == 2);
});
await Check("M02-18 unsupported media action cannot report success", async () =>
{
    IAloBackend backend = BackendWithRooms();
    var result = await backend.ExecuteAsync(new(UiAction.StartRecording), ct);
    Assert(!result.Success && result.Code == "not_supported" && !backend.Capabilities.Recording);
});

Console.WriteLine($"M02 RESULT: {passed - legacyPassed} passed, {failed - legacyFailed} failed");
var beforeM03 = (passed, failed);
await M03Tests.Run(Check);
Console.WriteLine($"M03 RESULT: {passed - beforeM03.passed} passed, {failed - beforeM03.failed} failed");
var beforeM04 = (passed, failed);
await M04Tests.Run(Check);
Console.WriteLine($"M04 RESULT: {passed - beforeM04.passed} passed, {failed - beforeM04.failed} failed");
var beforeM05 = (passed, failed);
await M05Tests.Run(Check);
Console.WriteLine($"M05 RESULT: {passed - beforeM05.passed} passed, {failed - beforeM05.failed} failed");
var beforeM06 = (passed, failed);
await M06Tests.Run(Check);
Console.WriteLine($"M06 RESULT: {passed - beforeM06.passed} passed, {failed - beforeM06.failed} failed");
await M08Tests.Run(Check);
await M10Tests.Run(Check);
Console.WriteLine($"RESULT: {passed} passed, {failed} failed (actual linked production models and commands)");
return failed==0?0:1;


