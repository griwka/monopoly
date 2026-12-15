using Alo.Client.Services;
using System.Net;
using System.Net.Sockets;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using SIPSorceryMedia.Encoders;
using SIPSorceryMedia.Abstractions;

// CI must get the crash exit code even if a native media component fails.
SetErrorMode(0x0001 | 0x0002); // SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX
try { await Run(args); return 0; }
catch (Exception error) { Console.Error.WriteLine(error); return 1; }

[DllImport("kernel32")]
static extern uint SetErrorMode(uint mode);

static async Task Run(string[] args)
{
var root=Path.GetFullPath(args[0]);
if (args.Length == 2 && args[1] == "--m09p-negotiation")
{
    await M09PVideoNegotiation.Run();
    return;
}
if (args.Length == 2 && args[1] == "--m09-bench")
{
    await M09NetworkTests.Benchmark();
    return;
}
var voiceOnly = args.Length == 2 && args[1] == "--m07-only";
if(args.Length==2 && args[1]=="--m06-only")
{
    await M03NetworkTests.Run(root, filesOnly: true);
    return;
}
using var reservation=new TcpListener(IPAddress.Loopback,0);reservation.Start();var port=((IPEndPoint)reservation.LocalEndpoint).Port;reservation.Stop();
var db=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".sqlite");
var psi=new ProcessStartInfo("python"){WorkingDirectory=root,UseShellExecute=false,CreateNoWindow=true};
psi.ArgumentList.Add("server.py");psi.Environment["SQUAD_PORT"]=port.ToString();psi.Environment["SQUAD_DB"]=db;psi.Environment["SQUAD_ICE"]="[]";
using var server=Process.Start(psi)!;
try{
    var addr=new Uri($"http://127.0.0.1:{port}");using var a=new AloApi(addr);using var b=new AloApi(addr);
    for(int i=0;;i++){try{using var probe=new TcpClient();await probe.ConnectAsync(IPAddress.Loopback,port);break;}catch(SocketException)when(i<80){await Task.Delay(100);}}
    async Task<int> Register(AloApi c,string name){c.Token=(await c.Call("register",new{name})).GetProperty("token").GetString();return(await c.Call("spaces")).GetProperty("user").GetProperty("id").GetInt32();}
    var aid=await Register(a,"Первый");var bid=await Register(b,"Второй");var sid=(await a.Call("create",new{name="Игровая компания"})).GetProperty("id").GetInt32();
    var invite=(await a.Call("invite",new{sid})).GetProperty("invite").GetString();await b.Call("join",new{invite});
    var rooms=(await a.Call("state",new{sid})).GetProperty("rooms").EnumerateArray().ToArray();
    var rid=rooms.First(x=>x.GetProperty("kind").GetString()=="text").GetProperty("id").GetInt32();var room=rooms.First(x=>x.GetProperty("kind").GetString()=="voice").GetProperty("id").GetInt32();
    await a.Call("send",new{sid,rid,text="Проверка связи"});if((await b.Call("state",new{sid,rid})).GetProperty("messages")[0].GetProperty("body").GetString()!="Проверка связи")throw new Exception("chat");
    await a.Call("friend",new{peer=bid});await b.Call("friend",new{peer=aid});await a.Call("direct_send",new{peer=bid,text="Личное сообщение"});
    if((await b.Call("direct",new{peer=aid})).GetProperty("messages")[0].GetProperty("body").GetString()!="Личное сообщение")throw new Exception("dm");
    Console.WriteLine("PASS registration, invitation, chat, friendship, direct messages");
    if (!voiceOnly)
    {
        using var va=new VoiceRoom(a,aid,sid,room,(await a.Call("voice",new{sid,rid=room})).GetProperty("iceServers"),false);
        using var vb=new VoiceRoom(b,bid,sid,room,(await b.Call("voice",new{sid,rid=room})).GetProperty("iceServers"),false);
        using var timeout=new CancellationTokenSource(30000);
        while(va.ReceivedPackets==0||vb.ReceivedPackets==0){timeout.Token.ThrowIfCancellationRequested();await va.Sync(await a.Call("state",new{sid}),timeout.Token);await vb.Sync(await b.Call("state",new{sid}),timeout.Token);va.SendAudio(new short[960]);vb.SendAudio(new short[960]);await Task.Delay(50,timeout.Token);}
        Console.WriteLine("PASS native WebRTC audio packets in both directions (quiet synthetic source)");
        using var encoder=new VpxVideoEncoder{TargetKbps=2500};using var decoder=new VpxVideoEncoder();
        var data=encoder.EncodeVideo(320,180,new byte[320*180*4],VideoPixelFormatsEnum.Bgra,VideoCodecsEnum.VP8);
        var frame=decoder.DecodeVideo(data,VideoPixelFormatsEnum.Bgra,VideoCodecsEnum.VP8).Single();if(frame.Width!=320||frame.Sample.Length!=320*180*3)throw new Exception($"unexpected frame {frame.Width}x{frame.Height}, {frame.Sample.Length} bytes");
        Console.WriteLine("PASS VP8 frame encode/decode");
        var video=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);vb.Frame+=(_,f)=>video.TrySetResult(f.Width==320&&f.Height==180);
        va.StartShare(()=>new Pattern(),30,2500);
        using var streamTimeout=new CancellationTokenSource(20000);
        while(!vb.Streams.Contains(aid)){await Task.Delay(50,streamTimeout.Token);}
        vb.Watch(aid,true);if(!await video.Task.WaitAsync(streamTimeout.Token))throw new Exception("Unexpected stream size");
        vb.Watch(aid,false);va.StopShare();Console.WriteLine("PASS subscribe, receive VP8 over WebRTC, stop streaming");
        await a.Call("voice", new { sid, rid = (int?)null });
        await b.Call("voice", new { sid, rid = (int?)null });
    }
    await M07NetworkTests.Run(addr, a, b, aid, bid, sid, rid, room);
}finally{if(!server.HasExited)server.Kill();server.WaitForExit();File.Delete(db);}

if (!voiceOnly) await M03NetworkTests.Run(root);
}

sealed class Pattern:IScreenFrames{public int Width=>320;public int Height=>180;private readonly byte[] pixels=new byte[320*180*4];public byte[] Read(){pixels[0]++;return pixels;}public void Dispose(){}}



