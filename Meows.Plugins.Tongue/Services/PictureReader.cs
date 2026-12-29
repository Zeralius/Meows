using System.Runtime.InteropServices.WindowsRuntime;
using System.Runtime.Versioning;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace Meows.Plugins.Tongue.Services;

/// <summary>Turns a picture or a PDF into the words in it.</summary>
public interface ITextReader
{
    /// <summary>False when Windows has no text recognition for any of the person's languages.</summary>
    bool IsAvailable { get; }

    Task<string> ReadAsync(string path, CancellationToken token);
}

/// <summary>
/// The text recognition Windows brings along. It runs on this PC, needs no download and sends
/// nothing anywhere.
/// </summary>
[SupportedOSPlatform("windows10.0.19041.0")]
public sealed class PictureReader : ITextReader
{
    /// <summary>A long PDF is a book, and Bookshelf's business. A letter or a bill is over long before.</summary>
    public const int Pages = 30;

    /// <summary>Anything smaller than this on a side is an icon, and the recogniser refuses it.</summary>
    private const int Smallest = 40;

    private readonly OcrEngine? _engine = OcrEngine.TryCreateFromUserProfileLanguages();

    public bool IsAvailable => _engine is not null;

    public async Task<string> ReadAsync(string path, CancellationToken token)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var stream = file.AsRandomAccessStream();
        return Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase)
            ? await Pdf(stream, token).ConfigureAwait(false)
            : await Picture(stream, token).ConfigureAwait(false);
    }

    private async Task<string> Pdf(IRandomAccessStream stream, CancellationToken token)
    {
        var document = await PdfDocument.LoadFromStreamAsync(stream).AsTask(token).ConfigureAwait(false);
        var pages = new List<string>();
        for (uint i = 0; i < Math.Min(document.PageCount, Pages); i++)
        {
            using var page = document.GetPage(i);
            using var drawn = new InMemoryRandomAccessStream();
            // About 210 dots per inch: small print is still readable, and a page takes no longer than a photo.
            var width = (uint)Math.Clamp(page.Size.Width * 2.2, 600, 4000);
            await page.RenderToStreamAsync(drawn, new PdfPageRenderOptions { DestinationWidth = width }).AsTask(token).ConfigureAwait(false);
            pages.Add(await Picture(drawn, token).ConfigureAwait(false));
        }
        return string.Join("\n", pages.Where(p => p.Length > 0));
    }

    private async Task<string> Picture(IRandomAccessStream stream, CancellationToken token)
    {
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token).ConfigureAwait(false);
        // A scanned letter can be several pictures in one TIFF. An animation is one picture, moving.
        var frames = decoder.DecoderInformation?.CodecId == BitmapDecoder.TiffDecoderId ? Math.Min(decoder.FrameCount, Pages) : 1;
        var texts = new List<string>();
        for (uint i = 0; i < frames; i++)
        {
            var frame = await decoder.GetFrameAsync(i).AsTask(token).ConfigureAwait(false);
            if (frame.PixelWidth < Smallest || frame.PixelHeight < Smallest)
                continue;
            var shrink = Math.Min(1.0, (double)OcrEngine.MaxImageDimension / Math.Max(frame.PixelWidth, frame.PixelHeight));
            var transform = new BitmapTransform();
            if (shrink < 1)
            {
                transform.ScaledWidth = (uint)(frame.PixelWidth * shrink);
                transform.ScaledHeight = (uint)(frame.PixelHeight * shrink);
                transform.InterpolationMode = BitmapInterpolationMode.Fant;
            }
            using var bitmap = await frame.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
                ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(token).ConfigureAwait(false);
            var read = await _engine!.RecognizeAsync(bitmap).AsTask(token).ConfigureAwait(false);
            texts.Add(string.Join("\n", read.Lines.Select(l => l.Text)));
        }
        return string.Join("\n", texts.Where(t => t.Length > 0));
    }
}

/// <summary>Where there is no such thing.</summary>
public sealed class NoReader : ITextReader
{
    public bool IsAvailable => false;

    public Task<string> ReadAsync(string path, CancellationToken token) => Task.FromResult("");

    public static ITextReader Best() => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) ? new PictureReader() : new NoReader();
}
