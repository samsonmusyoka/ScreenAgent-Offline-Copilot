using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using ScreenAgent.Core.Infrastructure;
using ScreenAgent.Core.Models;

namespace ScreenAgent.Core.Services;

public interface ICaptureFrameSource
{
    Task<CapturedFrame> CaptureFrameAsync(bool includeOcr, CancellationToken ct = default);
    Task<string> RecognizeOcrAsync(byte[] pngBytes, CancellationToken ct = default);
}

/// <summary>GDI BitBlt-class screen capture of the full virtual desktop plus offline Windows.Media.Ocr.</summary>
public sealed class CaptureService : ICaptureFrameSource
{
    private readonly SettingsService _settings;
    private readonly IAppLogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int width, int height, IntPtr hdcSrc, int xSrc, int ySrc, int rop);
    [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();

    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;
    private const int SrcCopy = 0x00CC0020;

    private static bool _dpiAware;

    public CaptureService(SettingsService settings, IAppLogger logger)
    {
        _settings = settings;
        _logger = logger;
    }

    public async Task<CapturedFrame> CaptureFrameAsync(bool includeOcr, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => CaptureCoreAsync(includeOcr, ct), ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<CapturedFrame> CaptureCoreAsync(bool includeOcr, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var s = _settings.Current;
        EnsureDpiAware();

        var vx = GetSystemMetrics(SmXVirtualScreen);
        var vy = GetSystemMetrics(SmYVirtualScreen);
        var vw = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen));
        var vh = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen));

        using var full = new Bitmap(vw, vh, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(full))
        {
            g.CopyFromScreen(vx, vy, 0, 0, new Size(vw, vh), CopyPixelOperation.SourceCopy);
        }

        var maxWidth = Math.Max(320, s.CaptureMaxWidth);
        var scale = Math.Min(1.0, maxWidth / (double)vw);
        var width = Math.Max(1, (int)Math.Round(vw * scale));
        var height = Math.Max(1, (int)Math.Round(vh * scale));
        using var scaled = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(scaled))
        {
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(full, 0, 0, width, height);
        }

        byte[] png;
        using (var ms = new MemoryStream())
        {
            scaled.Save(ms, ImageFormat.Png);
            png = ms.ToArray();
        }

        var frame = new CapturedFrame
        {
            PngBytes = png,
            ThumbnailBase64 = Convert.ToBase64String(png),
            OriginalWidth = vw,
            OriginalHeight = vh,
            Width = width,
            Height = height,
            Bounds = new RectI(vx, vy, vw, vh),
            CapturedAtUtc = DateTime.UtcNow
        };

        if (includeOcr && s.OcrEnabled)
        {
            try
            {
                frame.OcrText = await RecognizeOcrBytesAsync(png, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                frame.OcrError = ex.Message;
                _logger.Log("WARN", "Windows.Media.Ocr unavailable or failed; UIA-only mode", ex);
            }
        }

        sw.Stop();
        frame.DurationMs = sw.Elapsed.TotalMilliseconds;
        return frame;
    }

    public async Task<string> RecognizeOcrAsync(byte[] pngBytes, CancellationToken ct = default)
    {
        try
        {
            return await RecognizeOcrBytesAsync(pngBytes, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.Log("WARN", "OCR failed", ex);
            return string.Empty;
        }
    }

    private static async Task<string> RecognizeOcrBytesAsync(byte[] pngBytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Windows.Media.Ocr (offline OCR language pack). Convert PNG -> SoftwareBitmap via WinRT streams.
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        using (var writer = new Windows.Storage.Streams.DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(pngBytes);
            await writer.StoreAsync().AsTask(ct).ConfigureAwait(false);
            await writer.FlushAsync().AsTask(ct).ConfigureAwait(false);
        }
        stream.Seek(0);
        var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream).AsTask(ct).ConfigureAwait(false);
        using var bitmap = await decoder.GetSoftwareBitmapAsync().AsTask(ct).ConfigureAwait(false);
        var engine = Windows.Media.Ocr.OcrEngine.TryCreateFromUserProfileLanguages()
                     ?? Windows.Media.Ocr.OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("en-US"));
        if (engine is null) throw new InvalidOperationException("No Windows OCR language pack is installed.");
        var result = await engine.RecognizeAsync(bitmap).AsTask(ct).ConfigureAwait(false);
        return result.Text ?? string.Empty;
    }

    private static void EnsureDpiAware()
    {
        if (_dpiAware) return;
        try { SetProcessDPIAware(); } catch { }
        _dpiAware = true;
    }
}
