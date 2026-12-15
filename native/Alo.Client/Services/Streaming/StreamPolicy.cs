using Alo.Client.Models;
namespace Alo.Client.Services.Streaming;
internal static class StreamPolicy
{
    internal static StreamProfile Profile(CaptureOptions options)
    {
        if (options.Fps is not (30 or 60) || !SettingsRules.Rates(options.Resolution,options.Fps).Contains(options.BitrateMbps) ||
            !Enum.IsDefined(options.Encoder))
            throw new ArgumentException("Недопустимый профиль показа.");
        var (w,h) = options.Resolution switch { "480p" => (854,480), "720p" => (1280,720), "1080p" => (1920,1080), "1440p" => (2560,1440), _ => throw new ArgumentException("Разрешение") };
        return new(w,h,options.Fps,checked((uint)options.BitrateMbps*1000),options.IncludeAudio,options.Encoder);
    }
    internal static (int Width,int Height) FitEven(int sw,int sh,int tw,int th)
    {
        if (sw<2||sh<2||tw<2||th<2) throw new ArgumentException("Размер кадра");
        double scale=Math.Min(1,Math.Min((double)tw/sw,(double)th/sh));
        return (Math.Max(2,(int)(sw*scale)&~1),Math.Max(2,(int)(sh*scale)&~1));
    }
    internal static bool IsVp8KeyFrame(ReadOnlySpan<byte> data) => data.Length>=10 && (data[0]&1)==0 && data[3]==0x9d && data[4]==0x01 && data[5]==0x2a;
    internal static double PayloadMbps(long bytes,double seconds) => bytes>=0&&seconds>0 ? bytes*8d/seconds/1_000_000d : throw new ArgumentException("Интервал");
    internal static bool ValidVolume(double value,double cap) => double.IsFinite(value)&&double.IsFinite(cap)&&cap>=0&&value>=0&&value<=cap;
}
