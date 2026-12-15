namespace Alo.Client.Services;

internal static class PreviewPolicy
{
    internal static bool SupportsName(string name) =>
        Path.GetExtension(FilePolicy.SaveName(name)).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg";

    internal static bool IsPng(ReadOnlySpan<byte> prefix) =>
        prefix.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });

    internal static bool IsJpeg(ReadOnlySpan<byte> prefix) =>
        prefix.StartsWith(new byte[] { 255, 216, 255 });

    internal static (uint Width, uint Height) Thumbnail(uint width, uint height)
    {
        if (width is 0 or > 4096 || height is 0 or > 4096 || (ulong)width * height > 16_000_000)
            throw new InvalidDataException("Изображение слишком велико.");
        var maximum = Math.Max(width, height);
        return maximum <= 1024 ? (width, height) :
            (Math.Max(1, width * 1024 / maximum), Math.Max(1, height * 1024 / maximum));
    }
}
