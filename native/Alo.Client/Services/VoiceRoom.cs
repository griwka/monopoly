using System.Collections.Concurrent;
using System.Collections.Immutable;
using Alo.Client.Models;
using Alo.Client.Services.Streaming;
using System.Text.Json;
using System.Text;
using System.Diagnostics;
using Concentus;
using Concentus.Enums;
using SIPSorceryMedia.Encoders;
using NAudio.Codecs;
using NAudio.Wave;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace Alo.Client.Services;

// One capture device feeds every peer; each remote stream has its own playback buffer.
internal sealed partial class VoiceRoom : IVoiceMedia, IStreamMedia
{
    private sealed class Link : IDisposable
    {
        private readonly object callbacks = new();
        private int closed;
        public readonly RTCPeerConnection Pc;
        public readonly BufferedWaveProvider Audio = new(new WaveFormat(48000, 16, 1)) { DiscardOnBufferOverflow = true };
        public readonly WaveOutEvent? Speaker, GameSpeaker;
        public readonly NAudio.Wave.SampleProviders.VolumeSampleProvider? VoiceGain, GameGain;
        public readonly BufferedWaveProvider GameBuffer = new(new WaveFormat(8000, 16, 1)) { DiscardOnBufferOverflow = true };
        public string Name = "";
        public string? Avatar, FrameId;
        public long SpeakingUntil;
        public long StartedAt = Environment.TickCount64;
        public long? DisconnectedAt;
        public double Volume = 1, StreamVolume = 1;
        public readonly string Session;
        public readonly List<RTCIceCandidateInit> Waiting = [];
        public readonly HashSet<string> Candidates = new(StringComparer.Ordinal);
        public string? RemoteDescription;
        public bool Ready;
        public bool RejectedSignal;
        public string? SubscribedBroadcast;
        public string? WatchRequest;
        public ViewerSession? Viewer;
        public int StreamVersion;
        public volatile string? RemoteStream;
        public bool RemoteAvc;
        public bool? RemoteMuted, RemoteDeaf;
        public RTCDataChannel? Channel;
        public int StreamAudioPackets;
        public readonly IOpusDecoder Speech;

        public Link(string session, RTCConfiguration config, bool useDevices, Action received, int output)
        {
            Session = session;
            Pc = new(config);
            try
            {
                Speech = OpusCodecFactory.CreateDecoder(48000, 1);
                Pc.addTrack(new MediaStreamTrack(new AudioFormat(AudioCodecsEnum.OPUS, 111, 48000, 2, "minptime=10;useinbandfec=1")));
                Pc.addTrack(new MediaStreamTrack(new VideoFormat(VideoCodecsEnum.VP8, 96, 90000)));
                Pc.addTrack(new MediaStreamTrack(SDPWellKnownMediaFormatsEnum.PCMU));
                Pc.addTrack(new MediaStreamTrack(AvcTrack.Format));
                if (useDevices)
                {
                    VoiceGain = new(Audio.ToSampleProvider()) { Volume = 0 };
                    Speaker = new() { DeviceNumber = output, DesiredLatency = 90, NumberOfBuffers = 3 };
                    Speaker.Init(VoiceGain.ToWaveProvider16());
                    Speaker.Play();
                    GameGain = new(GameBuffer.ToSampleProvider()) { Volume = 0 };
                    GameSpeaker = new() { DeviceNumber = output, DesiredLatency = 120, NumberOfBuffers = 3 };
                    GameSpeaker.Init(GameGain.ToWaveProvider16());
                    GameSpeaker.Play();
                }
                Pc.OnRtpPacketReceivedByIndex += (index, _, kind, packet) => Use(() =>
                {
                    if (kind != SDPMediaTypesEnum.audio) return;
                    if (index == 0)
                    {
                        var samples = new short[5760];
                        int count;
                        try { count = Speech.Decode(packet.Payload.AsSpan(), samples.AsSpan(), 5760, false); }
                        catch (ArgumentException) { return; }
                        catch (OpusException) { return; }
                        if (count <= 0) return;
                        var pcm = new byte[count * 2];
                        Buffer.BlockCopy(samples, 0, pcm, 0, pcm.Length);
                        if (HasVoice(samples.AsSpan(0, count)))
                            Interlocked.Exchange(ref SpeakingUntil, Environment.TickCount64 + 360);
                        if (Speaker != null) EnqueueAudio(Audio, pcm);
                        received();
                    }
                    else if (Viewer?.CanHear(packet.Header.Timestamp) == true)
                    {
                        Interlocked.Increment(ref StreamAudioPackets);
                        if (GameSpeaker == null) return;
                        var pcm = new byte[packet.Payload.Length * 2];
                        for (int i = 0; i < packet.Payload.Length; i++)
                            BitConverter.TryWriteBytes(pcm.AsSpan(2 * i, 2), MuLawDecoder.MuLawToLinearSample(packet.Payload[i]));
                        EnqueueAudio(GameBuffer, pcm);
                    }
                });
            }
            catch { Dispose(); throw; }
        }

        private static void EnqueueAudio(BufferedWaveProvider buffer, byte[] pcm)
        {
            if (buffer.BufferedDuration.TotalMilliseconds > 180) buffer.ClearBuffer();
            buffer.AddSamples(pcm, 0, pcm.Length);
        }

        public void Use(Action callback)
        {
            lock (callbacks)
                if (Volatile.Read(ref closed) == 0) callback();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref closed, 1) != 0) return;
            lock (callbacks)
            {
                _ = Viewer?.StopAsync();
                Viewer = null;
            }
            try { Pc.Close("leave"); }
            finally
            {
                try { Pc.Dispose(); }
                finally
                {
                    try { Speaker?.Dispose(); }
                    finally
                    {
                        try { GameSpeaker?.Dispose(); }
                        finally
                        {
                            Speech?.Dispose();
                        }
                    }
                }
            }
        }
    }

    private readonly ConcurrentDictionary<int, Link> links = new();
    private readonly Func<OutboundVoiceSignal, Func<bool>, CancellationToken, Task> sendSignal;
    private readonly int self;
    private readonly WaveInEvent? mic;
    private readonly bool useDevices, managed;
    private readonly int outputDevice;
    private double masterOutput = 100;
    private long speakingUntil;
    internal event Action<byte[], int>? ProbeInput;
    internal int InputDevice { get; }
    public bool IsSpeaking(int peer) => peer == self
        ? !IsDisposed && !Muted && Interlocked.Read(ref speakingUntil) > Environment.TickCount64
        : links.TryGetValue(peer, out var link) && Interlocked.Read(ref link.SpeakingUntil) > Environment.TickCount64;

    private static bool HasVoice(ReadOnlySpan<short> samples)
    {
        // Ignore isolated clicks. Measure on the processed signal, before playback volume.
        int active = 0;
        foreach (var sample in samples)
            if (Math.Abs((int)sample) > 400 && ++active >= 8) return true;
        return false;
    }
    internal bool HasInput => mic != null && !IsDisposed;
    private readonly object audio = new();
    private readonly object signals = new();
    private int disposed, failed;
    private int queuedBytes;
    private volatile string? ownSession;
    private volatile bool muted, deaf;

    public double Gain=1;
    public IReadOnlyDictionary<int,string> Names=>links.ToDictionary(x=>x.Key,x=>x.Value.Name);
    public void SetLevel(int id,double voice,double game){if(!links.TryGetValue(id,out var l))return;l.Volume=voice;l.StreamVolume=game;ApplyLevel(l);}
    private readonly ConcurrentDictionary<int, double> peerLevels = new();

    internal void RememberLevels(IReadOnlyDictionary<string, PeerLevels> values)
    {
        foreach (var (id, levels) in values)
            if (int.TryParse(id, out var peer) && peer > 0 && SettingsRules.Range(levels.Voice, VoicePolicy.MaxPeerVolume))
            {
                peerLevels[peer] = levels.Voice;
                if (SettingsRules.Range(levels.Stream, VoicePolicy.MaxPeerVolume)) streamLevels[peer] = levels.Stream;
            }
    }

    public bool TrySetLevel(int id, double percent)
    {
        if (!SettingsRules.Range(percent, VoicePolicy.MaxPeerVolume) || !links.TryGetValue(id, out var link)) return false;
        bool applied = false;
        link.Use(() =>
        {
            if (link.Pc.connectionState != RTCPeerConnectionState.connected ||
                !links.TryGetValue(id, out var current) || !ReferenceEquals(current, link)) return;
            link.Volume = percent / 100;
            ApplyLevel(link);
            peerLevels[id] = percent;
            applied = true;
        });
        return applied;
    }
    private void ApplyLevel(Link link) => link.Use(() =>
    {
        var output = Volatile.Read(ref masterOutput);
        if (link.VoiceGain != null) link.VoiceGain.Volume = (float)SettingsRules.PlaybackFactor(output, link.Volume * 100, Deaf);
        if (link.GameGain != null) link.GameGain.Volume = (float)SettingsRules.PlaybackFactor(output, link.StreamVolume * 100, Deaf);
    });

    public void ApplyPreferences(double gain, double output, bool noise)
    {
        lock (audio)
        {
            Gain = gain / 100;
            NoiseSuppression = noise;
            Volatile.Write(ref masterOutput, output);
        }
        foreach (var link in links.Values) ApplyLevel(link);
    }

    private int receivedPackets;
    internal int ReceivedPackets => Volatile.Read(ref receivedPackets);
    internal bool IsDisposed => Volatile.Read(ref disposed) != 0;
    private readonly IOpusEncoder speech;
    private MicFilter? filter;
    public volatile bool NoiseSuppression = true;
    internal void SendAudio(short[] samples)
    {
        lock (audio)
        {
            if (Muted || Volatile.Read(ref disposed) != 0) return;
            if (NoiseSuppression) { filter ??= new MicFilter(); filter.Process(samples); }
            for (int i = 0; i < samples.Length; i++)
                samples[i] = (short)Math.Clamp(samples[i] * Gain, short.MinValue, short.MaxValue);
            if (HasVoice(samples)) Interlocked.Exchange(ref speakingUntil, Environment.TickCount64 + 360);
            var packet = new byte[4000];
            int length = speech.Encode(samples.AsSpan(), samples.Length, packet.AsSpan(), packet.Length);
            var bytes = packet.AsSpan(0, length).ToArray();
            foreach (var link in links.Values)
                link.Use(() =>
                {
                    if (link.Pc.connectionState == RTCPeerConnectionState.connected) link.Pc.SendAudio((uint)samples.Length, bytes);
                });
        }
    }

    private readonly RTCConfiguration config;
    private readonly Queue<(OutboundVoiceSignal Signal, Link Link, int Size)> outgoing = new();
    private readonly Dictionary<Link, int> queuedByLink = new();

    private void QueueSignal(int peer, Link link, string source, object payload)
    {
        var size = JsonSerializer.SerializeToUtf8Bytes(payload).Length;
        lock (signals)
        {
            if (Volatile.Read(ref disposed) != 0 || !IsLinkCurrent(peer, link, source)) return;
            int count = queuedByLink.GetValueOrDefault(link);
            if (count >= 128 || outgoing.Count >= 256 || queuedBytes + size > 2 * 1024 * 1024 || size > 64 * 1024)
            {
                Interlocked.Exchange(ref failed, 1);
                return;
            }
            outgoing.Enqueue((new(peer, source, link.Session, payload), link, size));
            queuedBytes += size;
            queuedByLink[link] = count + 1;
        }
    }

    private bool IsLinkCurrent(int peer, Link link, string source) =>
        Volatile.Read(ref disposed) == 0 && ownSession == source &&
        links.TryGetValue(peer, out var current) && ReferenceEquals(current, link);

    private bool TryTakeSignal(out (OutboundVoiceSignal Signal, Link Link, int Size) entry)
    {
        lock (signals)
        {
            if (!outgoing.TryDequeue(out entry)) return false;
            queuedBytes -= entry.Size;
            if (queuedByLink[entry.Link] == 1) queuedByLink.Remove(entry.Link);
            else queuedByLink[entry.Link]--;
            return true;
        }
    }
    public readonly long Space,Room;
    public bool Muted => muted;
    public bool Deaf => deaf;
    public string Participants {get;private set;}="";
    public VoiceRoom(AloApi api,int self,long space,long room,JsonElement ice,bool useDevices=true,int inputDevice=-1,int outputDevice=-1)
        : this(new(self, space, room, ice), (signal, current, ct) => current()
            ? api.Call("signal", new { sid = space, peer = signal.Peer, target = signal.Target,
                source = signal.Source, payload = signal.Payload }, ct)
            : Task.CompletedTask, useDevices, inputDevice, outputDevice, managed: false) { }

    internal VoiceRoom(VoiceJoinOptions options, Func<OutboundVoiceSignal, Func<bool>, CancellationToken, Task> sendSignal,
        bool useDevices = true, int inputDevice = -1, int outputDevice = -1, bool managed = true)
    {
        this.sendSignal = sendSignal;
        this.managed = managed;
        self = options.Self;
        Space = options.Space;
        Room = options.Room;
        muted = managed;
        config=new RTCConfiguration {iceServers=[]};
        foreach(var entry in options.Ice.EnumerateArray()){
            var urls=entry.GetProperty("urls");
            var list=urls.ValueKind==JsonValueKind.String ? new[]{urls.GetString()!}:urls.EnumerateArray().Select(x=>x.GetString()!).ToArray();
            foreach(var url in list) config.iceServers.Add(new RTCIceServer{urls=url,username=entry.TryGetProperty("username",out var u)?u.GetString():null,credential=entry.TryGetProperty("credential",out var c)?c.GetString():null});
        }
        this.outputDevice=outputDevice;
        InputDevice = inputDevice;
        this.useDevices=useDevices;
        speech=OpusCodecFactory.CreateEncoder(48000,1,OpusApplication.OPUS_APPLICATION_VOIP);
        if(!useDevices)return;
        try
        {
            mic = new WaveInEvent { DeviceNumber = inputDevice, WaveFormat = new WaveFormat(48000, 16, 1), BufferMilliseconds = 20 };
            mic.DataAvailable += (_, e) =>
            {
                if (Volatile.Read(ref disposed) != 0) return;
                ProbeInput?.Invoke(e.Buffer, e.BytesRecorded);
                if (Muted) return;
                try
                {
                    for (int p = 0; p + 1920 <= e.BytesRecorded; p += 1920)
                    {
                        var samples = new short[960];
                        Buffer.BlockCopy(e.Buffer, p, samples, 0, 1920);
                        SendAudio(samples);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or OpusException)
                { Interlocked.Exchange(ref failed, 1); }
            };
            mic.RecordingStopped += (_, e) =>
            {
                if (e.Exception != null && Volatile.Read(ref disposed) == 0) Interlocked.Exchange(ref failed, 1);
            };
            mic.StartRecording();
        }
        catch { Dispose(); throw; }
    }

    public void SetMuted(bool value)
    {
        lock (audio)
        {
            if (muted == value) return;
            muted = value;
            if (value) Interlocked.Exchange(ref speakingUntil, 0);
        }
        foreach (var link in links.Values) link.Use(() => Announce(link));
    }

    public void SetDeaf(bool value)
    {
        if (deaf == value) return;
        deaf = value;
        foreach (var link in links.Values)
        {
            ApplyLevel(link);
            link.Use(() => Announce(link));
        }
    }

    public bool NeedsRecovery => Volatile.Read(ref failed) != 0;

    public ImmutableArray<PeerSnapshot> ReadPeers()
    {
        var output = ImmutableArray.CreateBuilder<PeerSnapshot>();
        foreach (var (id, link) in links.OrderBy(entry => entry.Key))
            link.Use(() => output.Add(new(id.ToString(System.Globalization.CultureInfo.InvariantCulture), link.Name,
                link.Avatar, link.FrameId, link.RemoteMuted, link.RemoteDeaf,
                Interlocked.Read(ref link.SpeakingUntil) > Environment.TickCount64,
                link.RemoteStream != null, link.RemoteStream,
                new(peerLevels.GetValueOrDefault(id, 100), link.StreamVolume * 100), link.Pc.connectionState.ToString(), link.StreamVersion >= 2)));
        return output.ToImmutable();
    }

    private static void UpdatePeerProfile(Link link, JsonElement person)
    {
        link.Use(() =>
        {
            link.Name = person.GetProperty("name").GetString()!;
            link.Avatar = ProfileAsset(person, "avatar", SocialState.AvatarIds);
            link.FrameId = ProfileAsset(person, "frame", SocialState.FrameIds);
        });
    }

    private static string? ProfileAsset(JsonElement person, string field, string[] allowed) =>
        person.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is { } id && allowed.Contains(id, StringComparer.Ordinal) ? id : null;

    public async Task Sync(JsonElement state,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (NeedsRecovery) throw new InvalidOperationException("Сбой голосового соединения.");
        var people = state.GetProperty("people").EnumerateArray().Where(x => x.GetProperty("rid").GetInt64() == Room)
            .ToDictionary(x => x.GetProperty("id").GetInt32());
        Participants = string.Join(", ", people.Select(entry => entry.Value.GetProperty("name").GetString() +
            (links.TryGetValue(entry.Key, out var link) && Interlocked.Read(ref link.SpeakingUntil) > Environment.TickCount64 ? " · говорит" : "")));
        if (!people.TryGetValue(self, out var me)) throw new InvalidOperationException("Сеанс звонка завершён. Подключитесь снова.");
        string source = me.GetProperty("session").GetString()!;
        if (managed && ownSession != null && ownSession != source) throw new VoiceOwnershipException();
        ownSession = source;

        foreach (var (id, link) in links)
        {
            if ((!people.TryGetValue(id, out var person) || person.GetProperty("session").GetString() != link.Session)
                && links.TryRemove(id, out var old))
            {
                old.Use(() => DetachViewer(old));
                old.Dispose();
            }
            else if (managed && link.RejectedSignal)
                throw new JsonException("Voice signal rejected for current peer.");
        }

        foreach (var (id, person) in people)
        {
            ct.ThrowIfCancellationRequested();
            if (id == self) continue;
            if (links.TryGetValue(id, out var existing))
            {
                UpdatePeerProfile(existing, person);
                continue;
            }
            var target = person.GetProperty("session").GetString()!;
            var link = new Link(target, config, useDevices, () => Interlocked.Increment(ref receivedPackets), outputDevice);
            UpdatePeerProfile(link, person);
            link.Volume = peerLevels.GetValueOrDefault(id, 100) / 100;
            link.StreamVolume = streamLevels.GetValueOrDefault(id, 100) / 100;
            links[id] = link;
            ApplyLevel(link);
            link.Pc.onicecandidate += candidate =>
            {
                if (!string.IsNullOrEmpty(candidate?.candidate))
                    QueueSignal(id, link, source, new { candidate = new { candidate.candidate, candidate.sdpMid, candidate.sdpMLineIndex } });
            };
            link.Pc.OnVideoFrameReceivedByIndex += (index, _, timestamp, raw, format) => link.Use(() =>
            {
                if (link.Viewer is { } viewer &&
                    (viewer.IsAvc ? index == 1 && format.Codec == VideoCodecsEnum.H264 && AvcTrack.Get(link.Pc) != null
                        : index == 0 && format.Codec == VideoCodecsEnum.VP8))
                {
                    viewer.Add(timestamp, raw);
                    if (viewer.RetryKeyFrame())
                        SendChannel(link, new { type = "watch", broadcastId = viewer.Broadcast, on = true, request = viewer.RequestId });
                }
            });
            link.Pc.ondatachannel += channel => link.Use(() => Channel(link, channel));
            if (self < id)
            {
                Channel(link, await link.Pc.createDataChannel("voice-status").ConfigureAwait(false));
                var offer = link.Pc.createOffer();
                await link.Pc.setLocalDescription(offer).ConfigureAwait(false);
                QueueSignal(id, link, source, new { description = new { type = "offer", sdp = offer.sdp } });
            }
        }

        foreach (var signal in state.GetProperty("signals").EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            int id = signal.GetProperty("peer").GetInt32();
            if (!links.TryGetValue(id, out var link) || link.Session != signal.GetProperty("source").GetString()) continue;
            var payload = signal.GetProperty("payload");
            if (payload.TryGetProperty("description", out var description))
            {
                string? typeName = description.GetProperty("type").GetString();
                if (typeName is not ("offer" or "answer") || (typeName == "offer") != (id < self)) continue;
                var type = typeName == "offer" ? RTCSdpType.offer : RTCSdpType.answer;
                var sdp = description.GetProperty("sdp").GetString();
                if (link.Ready)
                {
                    if (link.RemoteDescription == sdp) continue;
                    throw new JsonException("Unexpected voice renegotiation.");
                }
                if (link.Pc.setRemoteDescription(new RTCSessionDescriptionInit { type = type, sdp = sdp }) != SetDescriptionResultEnum.OK)
                    throw new InvalidOperationException("Не удалось согласовать параметры звонка.");
                link.RemoteDescription = sdp;
                link.Ready = true;
                if (type == RTCSdpType.offer)
                {
                    var answer = link.Pc.createAnswer();
                    await link.Pc.setLocalDescription(answer).ConfigureAwait(false);
                    QueueSignal(id, link, source, new { description = new { type = "answer", sdp = answer.sdp } });
                }
                foreach (var candidate in link.Waiting) link.Pc.addIceCandidate(candidate);
                link.Waiting.Clear();
            }
            else if (payload.TryGetProperty("candidate", out var candidate))
            {
                var value = new RTCIceCandidateInit
                {
                    candidate = candidate.GetProperty("candidate").GetString(),
                    sdpMid = candidate.TryGetProperty("sdpMid", out var mid) ? mid.GetString() : null,
                    sdpMLineIndex = candidate.TryGetProperty("sdpMLineIndex", out var index)
                        && index.TryGetUInt16(out var number) ? number : (ushort)0
                };
                if (link.Candidates.Contains(candidate.GetRawText())) continue;
                if (link.Candidates.Count >= 128) throw new JsonException("Too many ICE candidates.");
                link.Candidates.Add(candidate.GetRawText());
                if (link.Ready) link.Pc.addIceCandidate(value);
                else link.Waiting.Add(value);
            }
        }

        if (NeedsRecovery) throw new InvalidOperationException("Очередь голосовых сигналов переполнена.");
        for (int i = 0; i < 12 && TryTakeSignal(out var entry); i++)
        {
            ct.ThrowIfCancellationRequested();
            bool CurrentLink() => IsLinkCurrent(entry.Signal.Peer, entry.Link, entry.Signal.Source);
            if (!CurrentLink() || entry.Link.RejectedSignal) continue;
            try { await sendSignal(entry.Signal, CurrentLink, ct).ConfigureAwait(false); }
            catch (HttpRequestException ex) when (managed && ex.StatusCode == System.Net.HttpStatusCode.BadRequest)
            { entry.Link.RejectedSignal = true; }
        }

        if (!managed) return;
        foreach (var link in links.Values)
        {
            var now = Environment.TickCount64;
            var connection = link.Pc.connectionState;
            if (connection == RTCPeerConnectionState.connected)
            {
                link.DisconnectedAt = null;
                link.StartedAt = now;
            }
            else if (connection == RTCPeerConnectionState.failed ||
                connection == RTCPeerConnectionState.disconnected && now - (link.DisconnectedAt ??= now) >= 5000 ||
                now - link.StartedAt >= 20_000)
                throw new InvalidOperationException("Истекло время подключения к собеседнику.");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { StopShare(); } catch { }
        try { mic?.StopRecording(); } catch { }
        try { mic?.Dispose(); } catch { }
        lock (audio)
        {
            try { filter?.Dispose(); } catch { }
            try { speech.Dispose(); } catch { }
        }
        foreach (var id in links.Keys)
            if (links.TryRemove(id, out var link))
                try { link.Dispose(); } catch { }
        lock (signals)
        {
            outgoing.Clear();
            queuedByLink.Clear();
            queuedBytes = 0;
        }
        Frame = null;
    }
}
