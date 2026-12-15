// Strict compatible status/watch parser proposal. Never routes by untrusted peer ID.
using System.Text.Json;
namespace Alo.Client.Services.Streaming;
internal sealed record WireStatus(bool Sharing,string? BroadcastId,bool? Muted,bool? Deaf,int Version, bool IsAvc = false);
internal sealed record WireWatch(string BroadcastId, bool On, string? Request);
internal sealed record WireReady(string BroadcastId, string Request, uint Video, uint? Audio);
internal static class StreamWire
{
    private static bool ValidId(string? id)=>id is {Length:>0 and <=64} && id.All(c=>char.IsAsciiLetterOrDigit(c)||c=='-');
    private static bool? Flag(JsonElement e,string name)=>e.TryGetProperty(name,out var v)?v.ValueKind switch {JsonValueKind.True=>true,JsonValueKind.False=>false,_=>null}:null;
    internal static object? Parse(ReadOnlyMemory<byte> bytes)
    {
        if(bytes.Length==0||bytes.Length>4096)return null;
        try{
            using var doc=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=8});var e=doc.RootElement;
            if(e.ValueKind!=JsonValueKind.Object)return null;
            string? id=e.TryGetProperty("broadcastId",out var v)&&v.ValueKind==JsonValueKind.String?v.GetString():null;
            if(e.TryGetProperty("type",out var t)){
                if (t.ValueKind != JsonValueKind.String || !ValidId(id)) return null;
                var request = e.TryGetProperty("request", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
                if (request != null && !ValidId(request)) return null;
                if (t.GetString() == "watch" && Flag(e, "on") is bool on) return new WireWatch(id!, on, request);
                if (t.GetString() == "stream-ready" && request != null && e.TryGetProperty("video", out var video) &&
                    video.ValueKind == JsonValueKind.Number && video.TryGetUInt32(out uint floor))
                {
                    uint? audioFloor = e.TryGetProperty("audio", out var a) && a.ValueKind == JsonValueKind.Number
                        && a.TryGetUInt32(out uint audio) ? audio : null;
                    return new WireReady(id!, request, floor, audioFloor);
                }
                return null;
            }
            if(Flag(e,"sharing") is not bool sharing||sharing&&!ValidId(id)||!sharing&&id!=null)return null;
            int version=e.TryGetProperty("streamProtocol",out var p)&&p.ValueKind==JsonValueKind.Number&&p.TryGetInt32(out int n)&&n==2?2:1;
            bool avc = false;
            if (sharing && e.TryGetProperty("codec", out var codec))
            {
                if (codec.ValueKind != JsonValueKind.String || codec.GetString() is not ("h264" or "vp8")) return null;
                avc = codec.GetString() == "h264";
            }
            return new WireStatus(sharing,sharing?id:null,Flag(e,"muted"),Flag(e,"deaf"),version,avc);
        }catch(JsonException){return null;}
    }
}
