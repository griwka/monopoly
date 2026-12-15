using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace Alo.Client.Services.Streaming;

internal static class AvcTrack
{
    private const string Parameters = "packetization-mode=1;profile-level-id=42e033";
    internal static VideoFormat Format => new(VideoCodecsEnum.H264, 102, 90000, Parameters);

    internal static VideoStream? Get(RTCPeerConnection peer)
    {
        if (peer.VideoStreamList.Count < 2) return null;
        var lane = peer.VideoStreamList[1];
        if (lane.LocalTrack?.StreamStatus != MediaStreamStatusEnum.SendRecv ||
            lane.RemoteTrack?.StreamStatus != MediaStreamStatusEnum.SendRecv) return null;
        var negotiated = lane.GetSendingFormat();
        return negotiated.Name() == "H264" && Compatible(negotiated.Fmtp) &&
            lane.RemoteTrack.Capabilities.Any(format => format.ID == negotiated.ID && format.Name() == "H264" &&
                Compatible(format.Fmtp)) ? lane : null;
    }

    private static bool Compatible(string? parameters)
    {
        if (string.IsNullOrEmpty(parameters)) return false;
        var options = parameters.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return options.Contains("packetization-mode=1", StringComparer.OrdinalIgnoreCase) &&
            options.Contains("profile-level-id=42e033", StringComparer.OrdinalIgnoreCase);
    }
}
