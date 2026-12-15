using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using Alo.Client.Services.Streaming;

internal static class M09PVideoNegotiation
{
    private static RTCPeerConnection Create(bool avc)
    {
        var pc = new RTCPeerConnection(new RTCConfiguration());
        pc.addTrack(new MediaStreamTrack(new AudioFormat(AudioCodecsEnum.OPUS, 111, 48000, 2)));
        pc.addTrack(new MediaStreamTrack(new VideoFormat(VideoCodecsEnum.VP8, 96, 90000)));
        pc.addTrack(new MediaStreamTrack(SDPWellKnownMediaFormatsEnum.PCMU));
        if (avc)
            pc.addTrack(new MediaStreamTrack(AvcTrack.Format));
        return pc;
    }

    internal static async Task Run()
    {
        foreach (var (offeringAvc, answeringAvc) in new[] { (true, true), (true, false), (false, true) })
        {
            using var offerer = Create(offeringAvc);
            using var answerer = Create(answeringAvc);
            var offer = offerer.createOffer();
            await offerer.setLocalDescription(offer);
            var acceptOffer = answerer.setRemoteDescription(offer);
            Console.WriteLine($"Offer AVC={offeringAvc}, answer AVC={answeringAvc}, set offer={acceptOffer}");
            if (acceptOffer != SetDescriptionResultEnum.OK) throw new InvalidOperationException("Offer rejected");
            var answer = answerer.createAnswer();
            await answerer.setLocalDescription(answer);
            var acceptAnswer = offerer.setRemoteDescription(answer);
            Console.WriteLine($"Set answer={acceptAnswer}");
            if (acceptAnswer != SetDescriptionResultEnum.OK) throw new InvalidOperationException("Answer rejected");
            foreach (var pc in new[] { offerer, answerer })
            {
                if ((AvcTrack.Get(pc) != null) != (offeringAvc && answeringAvc) ||
                    pc.VideoStreamList[0].GetSendingFormat().Name() != "VP8" || pc.AudioStreamList.Count != 2 ||
                    pc.AudioStreamList.Any(lane => lane.RemoteTrack?.StreamStatus != MediaStreamStatusEnum.SendRecv))
                    throw new InvalidOperationException("Incompatible codec lane or audio lost");
            }
        }
        Console.WriteLine("PASS H.264 only on bilateral negotiated track, VP8 and both audio tracks preserved");
    }
}
