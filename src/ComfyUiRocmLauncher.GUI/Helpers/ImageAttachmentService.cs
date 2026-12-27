using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace ComfyUiRocmLauncher.GUI.Helpers;

/// <summary>图片附件：压缩后的 data URL 与预览位图。</summary>
public sealed record ImageAttachment(string DataUrl, SoftwareBitmap Preview);

/// <summary>
/// 图像反推输入预处理：解码并按 EXIF 校正方向，长边缩到 1536px、JPEG 编码、限制 4MB。
/// 使用 WinRT 内置能力，不引入额外 NuGet 包。
/// </summary>
public static class ImageAttachmentService
{
    private const int MaxEdge = 1536;
    private const long MaxBytes = 4 * 1024 * 1024;

    public static async Task<ImageAttachment> LoadAsync(StorageFile file, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        using var input = await file.OpenAsync(FileAccessMode.Read).AsTask(cancellationToken).ConfigureAwait(false);
        var decoder = await BitmapDecoder.CreateAsync(input).AsTask(cancellationToken).ConfigureAwait(false);
        var scale = Math.Min(1.0, (double)MaxEdge / Math.Max(decoder.OrientedPixelWidth, decoder.OrientedPixelHeight));
        var outW = (uint)Math.Max(1, (int)Math.Round(decoder.OrientedPixelWidth * scale));
        var outH = (uint)Math.Max(1, (int)Math.Round(decoder.OrientedPixelHeight * scale));

        var transform = new BitmapTransform
        {
            ScaledWidth = outW,
            ScaledHeight = outH,
            InterpolationMode = BitmapInterpolationMode.Linear,
        };
        var bitmap = await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            transform,
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.DoNotColorManage).AsTask(cancellationToken).ConfigureAwait(false);

        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output)
            .AsTask(cancellationToken).ConfigureAwait(false);
        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync().AsTask(cancellationToken).ConfigureAwait(false);

        if (output.Size > MaxBytes)
            throw new InvalidOperationException("图片压缩后仍超过 4 MB，请换一张更小的图片。");

        output.Seek(0);
        var bytes = new byte[output.Size];
        await output.ReadAsync(bytes.AsBuffer(), (uint)bytes.Length, InputStreamOptions.None)
            .AsTask(cancellationToken).ConfigureAwait(false);
        return new ImageAttachment("data:image/jpeg;base64," + Convert.ToBase64String(bytes), bitmap);
    }
}
