using System.Runtime.InteropServices;
using Windows.Graphics.Imaging;

namespace Alo.Client.Services;

internal static class ImageAttachmentPreview
{
    internal static async Task<PreviewPixels> DecodeAsync(Stream source, CancellationToken ct)
    {
        try
        {
            byte[] prefix = new byte[8];
            await source.ReadExactlyAsync(prefix, ct).ConfigureAwait(false);
            var codec = PreviewPolicy.IsPng(prefix) ? BitmapDecoder.PngDecoderId :
                PreviewPolicy.IsJpeg(prefix) ? BitmapDecoder.JpegDecoderId :
                throw new InvalidDataException("Ожидается PNG или JPEG.");
            source.Position = 0;
            using var input = source.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(codec, input).AsTask(ct).ConfigureAwait(false);
            if (decoder.DecoderInformation.CodecId != codec || decoder.FrameCount != 1)
                throw new InvalidDataException("Не поддерживается формат или несколько кадров.");
            var (width, height) = PreviewPolicy.Thumbnail(decoder.PixelWidth, decoder.PixelHeight);
            var transform = new BitmapTransform { ScaledWidth = width, ScaledHeight = height };
            var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage)
                .AsTask(ct).ConfigureAwait(false);
            var bytes = pixels.DetachPixelData();
            if (bytes.Length != checked((int)(width * height * 4)))
                throw new InvalidDataException("Неверный размер растра.");
            return new((int)width, (int)height, bytes);
        }
        catch (COMException error)
        {
            App.RecordStartup($"M06 image decoder rejected input: 0x{error.HResult:X8}");
            throw new InvalidDataException("Изображение не прочитано.", error);
        }
    }
}
