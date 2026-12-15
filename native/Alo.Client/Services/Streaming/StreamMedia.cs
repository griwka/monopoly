namespace Alo.Client.Services.Streaming;

internal sealed record StreamMediaState(string? BroadcastId, StreamMetrics? Metrics, string? Error,
    string? PeerId, string? WatchedId, WatchState? Viewer, RecordState? Recording);

internal interface IStreamMedia
{
    Task StartStream(IStreamSource source, StreamProfile profile, CancellationToken ct);
    Task StopStream();
    Task<bool> WatchStream(int peer, string broadcast, long generation);
    Task StopWatching();
    bool SetStreamVolume(int peer, string broadcast, double percent);
    Task StartRecording(string path, long generation, CancellationToken ct);
    Task StopRecording();
    void CloseStreamAdmission();
    Task StopStreamsAsync();
    StreamMediaState ReadStream();
    RawFrame? ReadStreamPicture(bool preview);
}
