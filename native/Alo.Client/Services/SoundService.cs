using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Alo.Client.Models;
namespace Alo.Client.Services;
// Native Windows playback; no WebView. A new signal interrupts the previous one.
public sealed class SoundService:IDisposable {
 private readonly MediaPlayer player=new(); private long generation; private bool loading; private bool disposed;
 private readonly Action<string>? trace;
 private (string File, double Volume)? tracedSource;

 public SoundService() : this(null) { }

 internal SoundService(Action<string>? trace)
 {
    this.trace = trace;
    if (trace != null && Environment.GetEnvironmentVariable("ALO_M10_TEST_SILENT") == "1") player.IsMuted = true;
    if (trace == null) return;
    player.MediaOpened += MediaOpened;
    player.MediaFailed += MediaFailed;
    player.PlaybackSession.PlaybackStateChanged += PlaybackStateChanged;
 }

 internal bool IsPlaying => !disposed && (loading ||
    player.PlaybackSession.PlaybackState is MediaPlaybackState.Opening or MediaPlaybackState.Playing);

 public async Task PlayAsync(string id, SettingsState state, bool preview = false)
 {
    if (disposed || state.EventVolume <= 0 || !SettingsRules.SoundIds.Contains(id) ||
        (!preview && (!state.SoundEnabled(id) || state.DoNotDisturb))) return;
    var pending = ++generation;
    loading = true;
    try
    {
        player.Pause();
        var file = await StorageFile.GetFileFromPathAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "Sounds", id + ".wav"));
        if (disposed || pending != generation) return;

        var volume = state.EventVolume / 100;
        if (trace != null) tracedSource = (file.Name, volume);
        WriteTrace("Source");
        player.Source = MediaSource.CreateFromStorageFile(file);
        player.Volume = volume;
        player.IsLoopingEnabled = false;
        player.Play();
        WriteTrace("Play");
    }
    finally { if (pending == generation) loading = false; }
 }

 private void MediaOpened(MediaPlayer sender, object args) => WriteTrace("MediaOpened");
 private void MediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args) => WriteTrace("MediaFailed", args.Error.ToString());
 private void PlaybackStateChanged(MediaPlaybackSession sender, object args) => WriteTrace("PlaybackState", sender.PlaybackState.ToString());

 private void WriteTrace(string stage, string detail = "")
 {
    if (trace != null && tracedSource is { } source)
        trace(FormattableString.Invariant($"{stage}|{source.File}|{source.Volume:0.00}|{detail}"));
 }
 public void Stop(){++generation;loading=false;if(!disposed)player.Pause();}
 public void SetVolume(double volume){if(!disposed)player.Volume=Math.Clamp(volume/100,0,1);}
 public void Dispose()
 {
    if (disposed) return;
    disposed = true;
    ++generation;
    if (trace != null)
    {
        player.MediaOpened -= MediaOpened;
        player.MediaFailed -= MediaFailed;
        player.PlaybackSession.PlaybackStateChanged -= PlaybackStateChanged;
    }
    player.Dispose();
    WriteTrace("Disposed");
 }
}
