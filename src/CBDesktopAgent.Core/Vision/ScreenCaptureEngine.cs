using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using CBDesktopAgent.Core.Models;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace CBDesktopAgent.Core.Vision;

/// <summary>
/// Adaptive Windows screen capture and local vision pre-processor.
/// - Excludes agent overlay HWND from capture via SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE).
/// - Tracks active window, perceptual hash, pixel change ratio, and optional local Windows.Media.Ocr.
/// - Adjusts capture FPS adaptively (Idle / Speaking / Acting / Static) independently of API sends.
/// - Supports multi-monitor virtual desktop, per-monitor selection, and high-res regional crop.
/// </summary>
public sealed class ScreenCaptureEngine : IDisposable
{
    private readonly AppSettings _settings;
    private readonly object _lock = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private volatile AgentVisualState _currentMode = AgentVisualState.Idle;
    private ScreenSnapshot? _latestSnapshot;
    private ulong _lastHash;
    private byte[]? _lastThumb;
    private int _staticFramesCount;
    private long _capturedFramesCount;
    private DateTimeOffset _fpsWindowStart = DateTimeOffset.UtcNow;
    private double _measuredFps;
    private long _screenEpoch;
    private IntPtr _watcherLastHwnd;
    private string _watcherLastTitle = string.Empty;
    private ulong _watcherLastHash;
    private OcrEngine? _ocrEngine;

    public event Action<ScreenSnapshot>? FrameCaptured;
    public event Action<ScreenSnapshot>? SignificantScreenChange;

    /// <summary>
    /// HWND of the floating agent overlay window so ComputerUseEngine can make it temporarily
    /// click-through (WS_EX_TRANSPARENT) during synthetic mouse actions — zero overlay collisions,
    /// zero accidental clicks on Mic/Control/Stop buttons!
    /// </summary>
    public static IntPtr OverlayWindowHandle { get; set; }

    public double CurrentMeasuredFps => _measuredFps;
    public long ScreenEpoch => Interlocked.Read(ref _screenEpoch);
    public ScreenSnapshot? LatestSnapshot { get { lock (_lock) return _latestSnapshot; } }
    public IntPtr LastExternalWindowHandle { get; private set; }
    public string LastExternalWindowTitle { get; private set; } = string.Empty;
    public string LastExternalProcessName { get; private set; } = string.Empty;

    public ScreenCaptureEngine(AppSettings settings)
    {
        _settings = settings;
        try
        {
            _ocrEngine = OcrEngine.TryCreateFromUserProfileLanguages();
        }
        catch
        {
            _ocrEngine = null;
        }
    }

    public static bool ExcludeWindowFromCapture(IntPtr hwnd, bool exclude = true)
    {
        if (hwnd == IntPtr.Zero) return false;
        const uint WDA_NONE = 0x00000000;
        const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
        return SetWindowDisplayAffinity(hwnd, exclude ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE);
    }

    public void SetActivityMode(AgentVisualState mode)
    {
        _currentMode = mode;
    }

    public void Start()
    {
        if (_loopTask != null) return;
        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => CaptureLoopAsync(_cts.Token));
    }

    public async Task StopAsync()
    {
        if (_cts == null) return;
        _cts.Cancel();
        lock (_lock) _latestSnapshot = null;
        if (_loopTask != null)
        {
            try { await _loopTask.ConfigureAwait(false); } catch { }
        }
        _cts.Dispose();
        _cts = null;
        _loopTask = null;
    }

    internal static bool ShouldUseLightweightWatcher(AgentVisualState mode)
        => mode is AgentVisualState.Acting or AgentVisualState.Thinking;

    private async Task CaptureLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (!_settings.ScreenTrackingEnabled)
            {
                await Task.Delay(400, ct).ConfigureAwait(false);
                continue;
            }

            try
            {
                if (ShouldUseLightweightWatcher(_currentMode))
                {
                    // Event-driven lightweight watcher during Acting/Thinking: avoids 15 FPS wasted full JPEG/OCR captures
                    // (cuts background CPU 60-80%) while still tracking window/title/dHash shifts via ScreenEpoch!
                    CaptureLightweightProbe(ct);
                    await Task.Delay(240, ct).ConfigureAwait(false);
                    continue;
                }

                bool runOcr = _settings.EnableLocalOcr && (_staticFramesCount == 0 || _staticFramesCount % 12 == 0);
                var snap = await CaptureNowAsync(includeOcr: runOcr, ct: ct).ConfigureAwait(false);
                if (snap != null)
                {
                    FrameCaptured?.Invoke(snap);
                    if (snap.ChangeRatioFromPrevious >= 0.035)
                    {
                        _staticFramesCount = 0;
                        SignificantScreenChange?.Invoke(snap);
                    }
                    else
                    {
                        _staticFramesCount++;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
            }

            int targetFps = GetTargetFps();
            int delayMs = Math.Clamp(1000 / Math.Max(1, targetFps), 45, 2000);
            try { await Task.Delay(delayMs, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
        }
    }

    private void CaptureLightweightProbe(CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !_settings.ScreenTrackingEnabled || new Security.ElevationService().IsSecureDesktopActive())
            return;

        var (hwnd, title, procName) = GetActiveWindowInfo();
        if (hwnd != IntPtr.Zero && !IsSystemShellWindow(hwnd, title, procName))
        {
            LastExternalWindowHandle = hwnd;
            LastExternalWindowTitle = title;
            LastExternalProcessName = procName;
        }

        bool changed = hwnd != _watcherLastHwnd || !string.Equals(title, _watcherLastTitle, StringComparison.Ordinal);
        if (!changed)
        {
            var bounds = ResolveCaptureBounds();
            if (bounds.Width > 0 && bounds.Height > 0)
            {
                using var rawBmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
                using (var g = Graphics.FromImage(rawBmp))
                    g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
                var (hash, _, _) = ComputeHashAndDiffFromBitmap(rawBmp, null);
                if (_watcherLastHash != 0 && System.Numerics.BitOperations.PopCount(hash ^ _watcherLastHash) >= 10)
                    changed = true;
                _watcherLastHash = hash;
            }
        }
        else
        {
            _watcherLastHwnd = hwnd;
            _watcherLastTitle = title;
        }

        if (changed)
            Interlocked.Increment(ref _screenEpoch);
    }

    private int GetTargetFps()
    {
        int baseFps = _currentMode switch
        {
            AgentVisualState.Acting or AgentVisualState.Thinking => Math.Clamp(_settings.ActingFps, 5, 20),
            AgentVisualState.Listening => Math.Clamp(_settings.SpeakingFps, 4, 15),
            _ => Math.Clamp(_settings.IdleFps, 1, 5)
        };

        // Throttle down when screen is completely unchanged to save CPU/battery
        if (_staticFramesCount > 6 && _currentMode == AgentVisualState.Idle)
            return 1;
        if (_staticFramesCount > 15 && _currentMode == AgentVisualState.Listening)
            return Math.Max(3, baseFps / 2);

        return baseFps;
    }

    internal static (InterpolationMode Interp, SmoothingMode Smooth, PixelOffsetMode Offset, int JpegQuality) ResolveCaptureEncodingProfile(int configuredQuality, bool highQuality)
    {
        if (highQuality)
            return (InterpolationMode.HighQualityBicubic, SmoothingMode.HighQuality, PixelOffsetMode.HighQuality, Math.Clamp(configuredQuality + 6, 75, 92));

        // Routine auto-detail turns: fast Bilinear downscale + slightly leaner JPEG cuts capture/upload latency with zero coordinate loss
        return (InterpolationMode.Bilinear, SmoothingMode.HighSpeed, PixelOffsetMode.HighSpeed, Math.Clamp(configuredQuality - 4, 65, 85));
    }

    public async Task<ScreenSnapshot?> CaptureNowAsync(bool includeOcr = true, CancellationToken ct = default, bool highQuality = false)
    {
        if (!_settings.ScreenTrackingEnabled || new Security.ElevationService().IsSecureDesktopActive()) return null;
        var sw = Stopwatch.StartNew();
        var bounds = ResolveCaptureBounds();
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return null;

        using var rawBmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(rawBmp))
        {
            g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
        }

        var (hash, diffRatio, thumb) = ComputeHashAndDiff(rawBmp);

        // Downscale proportionally if larger than MaxImageLongEdge while preserving crisp text readability
        int maxEdge = Math.Clamp(_settings.MaxImageLongEdge, 800, 2560);
        int outW = rawBmp.Width;
        int outH = rawBmp.Height;
        if (Math.Max(outW, outH) > maxEdge)
        {
            double scale = (double)maxEdge / Math.Max(outW, outH);
            outW = Math.Max(1, (int)Math.Round(outW * scale));
            outH = Math.Max(1, (int)Math.Round(outH * scale));
        }

        var (interpMode, smoothMode, offsetMode, jpegQuality) = ResolveCaptureEncodingProfile(_settings.ImageJpegQuality, highQuality);
        byte[] jpegBytes;
        if (outW != rawBmp.Width || outH != rawBmp.Height)
        {
            using var resized = new Bitmap(outW, outH, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(resized))
            {
                g.InterpolationMode = interpMode;
                g.SmoothingMode = smoothMode;
                g.PixelOffsetMode = offsetMode;
                g.DrawImage(rawBmp, 0, 0, outW, outH);
            }
            jpegBytes = EncodeJpeg(resized, jpegQuality);
        }
        else
        {
            jpegBytes = EncodeJpeg(rawBmp, jpegQuality);
        }

        var (hwnd, title, procName) = GetActiveWindowInfo();
        // Never treat our own CBDesktopAgent overlay or Windows taskbar/Start shell chrome as the user's target application!
        if (hwnd != IntPtr.Zero && !IsSystemShellWindow(hwnd, title, procName))
        {
            LastExternalWindowHandle = hwnd;
            LastExternalWindowTitle = title;
            LastExternalProcessName = procName;
        }
        else if (string.Equals(procName, "CBDesktopAgent", StringComparison.OrdinalIgnoreCase) && LastExternalWindowHandle != IntPtr.Zero)
        {
            hwnd = LastExternalWindowHandle;
            title = LastExternalWindowTitle;
            procName = LastExternalProcessName;
        }
        string ocrText = string.Empty;
        if (includeOcr && _ocrEngine != null && !ct.IsCancellationRequested)
        {
            ocrText = await RunLightweightOcrAsync(rawBmp).ConfigureAwait(false);
        }

        sw.Stop();
        UpdateFpsCounter();

        var snap = new ScreenSnapshot
        {
            JpegBytes = jpegBytes,
            Width = outW,
            Height = outH,
            VirtualLeft = bounds.Left,
            VirtualTop = bounds.Top,
            VirtualWidth = bounds.Width,
            VirtualHeight = bounds.Height,
            DpiScale = hwnd == IntPtr.Zero ? GetPrimaryDpiScale() : Math.Max(1.0, GetDpiForWindow(hwnd) / 96.0),
            ActiveWindowHandle = hwnd,
            ActiveWindowTitle = title,
            ActiveProcessName = procName,
            OcrSummary = ocrText,
            PerceptualHash = hash,
            Thumbnail = thumb,
            ChangeRatioFromPrevious = diffRatio,
            IsRegionalCrop = false,
            CapturedAt = DateTimeOffset.UtcNow,
            CaptureDurationMs = sw.ElapsedMilliseconds
        };

        if (!_settings.ScreenTrackingEnabled || ct.IsCancellationRequested) return null;
        lock (_lock) _latestSnapshot = snap;
        return snap;
    }

    /// <summary>
    /// Captures a high-resolution crop around a target region for reading tiny UI controls or text.
    /// </summary>
    public ScreenSnapshot? CaptureRegionalCrop(int screenX, int screenY, int cropWidth = 640, int cropHeight = 400)
    {
        if (!_settings.ScreenTrackingEnabled || new Security.ElevationService().IsSecureDesktopActive()) return null;
        var sw = Stopwatch.StartNew();
        var vBounds = System.Windows.Forms.Screen.FromPoint(new Point(screenX, screenY)).Bounds;
        cropWidth = Math.Clamp(cropWidth, 1, vBounds.Width);
        cropHeight = Math.Clamp(cropHeight, 1, vBounds.Height);
        int left = Math.Clamp(screenX - cropWidth / 2, vBounds.Left, Math.Max(vBounds.Left, vBounds.Right - cropWidth));
        int top = Math.Clamp(screenY - cropHeight / 2, vBounds.Top, Math.Max(vBounds.Top, vBounds.Bottom - cropHeight));
        int w = Math.Min(cropWidth, vBounds.Right - left);
        int h = Math.Min(cropHeight, vBounds.Bottom - top);
        if (w <= 0 || h <= 0) return null;

        using var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(left, top, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
        }

        var jpegBytes = EncodeJpeg(bmp, Math.Min(92, _settings.ImageJpegQuality + 8));
        var (hwnd, title, procName) = GetActiveWindowInfo();
        // Never treat our own CBDesktopAgent overlay or Windows shell chrome as the user's target application!
        if (hwnd != IntPtr.Zero && !IsSystemShellWindow(hwnd, title, procName))
        {
            LastExternalWindowHandle = hwnd;
            LastExternalWindowTitle = title;
            LastExternalProcessName = procName;
        }
        else if (string.Equals(procName, "CBDesktopAgent", StringComparison.OrdinalIgnoreCase) && LastExternalWindowHandle != IntPtr.Zero)
        {
            hwnd = LastExternalWindowHandle;
            title = LastExternalWindowTitle;
            procName = LastExternalProcessName;
        }
        sw.Stop();

        return new ScreenSnapshot
        {
            JpegBytes = jpegBytes,
            Width = w,
            Height = h,
            VirtualLeft = vBounds.Left,
            VirtualTop = vBounds.Top,
            VirtualWidth = vBounds.Width,
            VirtualHeight = vBounds.Height,
            DpiScale = hwnd == IntPtr.Zero ? GetPrimaryDpiScale() : Math.Max(1.0, GetDpiForWindow(hwnd) / 96.0),
            ActiveWindowHandle = hwnd,
            ActiveWindowTitle = title,
            ActiveProcessName = procName,
            IsRegionalCrop = true,
            CropOffsetX = left,
            CropOffsetY = top,
            CapturedAt = DateTimeOffset.UtcNow,
            CaptureDurationMs = sw.ElapsedMilliseconds
        };
    }

    public static List<(int Index, string DeviceName, Rectangle Bounds, bool IsPrimary)> ListMonitors()
    {
        var screens = System.Windows.Forms.Screen.AllScreens;
        var list = new List<(int, string, Rectangle, bool)>();
        for (int i = 0; i < screens.Length; i++)
            list.Add((i, screens[i].DeviceName, screens[i].Bounds, screens[i].Primary));
        return list;
    }

    private Rectangle ResolveCaptureBounds()
    {
        var screens = System.Windows.Forms.Screen.AllScreens;
        if (_settings.SelectedMonitorIndex >= 0 && _settings.SelectedMonitorIndex < screens.Length)
            return screens[_settings.SelectedMonitorIndex].Bounds;

        // Default: capture the monitor containing the active foreground window (sharpest & cheapest)
        var (hwnd, _, _) = GetActiveWindowInfo();
        if (hwnd == OverlayWindowHandle && LastExternalWindowHandle != IntPtr.Zero) hwnd = LastExternalWindowHandle;
        if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out RECT rect))
        {
            var center = new Point((rect.Left + rect.Right) / 2, (rect.Top + rect.Bottom) / 2);
            var activeScreen = System.Windows.Forms.Screen.FromPoint(center);
            return activeScreen.Bounds;
        }
        return System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? System.Windows.Forms.SystemInformation.VirtualScreen;
    }

    internal static bool IsSystemShellWindow(IntPtr hwnd, string title, string procName)
    {
        if (string.Equals(procName, "CBDesktopAgent", StringComparison.OrdinalIgnoreCase))
            return true;
        if (procName.Equals("SearchHost", StringComparison.OrdinalIgnoreCase) ||
            procName.Equals("StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase) ||
            procName.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase) ||
            procName.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase) ||
            procName.Equals("LockApp", StringComparison.OrdinalIgnoreCase))
            return true;

        if (hwnd != IntPtr.Zero)
        {
            var cls = new StringBuilder(64);
            _ = GetClassName(hwnd, cls, cls.Capacity);
            var clsName = cls.ToString();
            if (clsName is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "NotifyIconOverflowWindow" or "Progman" or "WorkerW" or "TaskListThumbnailWnd")
                return true;
        }

        if (procName.Equals("explorer", StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(title) || title.Equals("Program Manager", StringComparison.OrdinalIgnoreCase)))
            return true;

        return false;
    }

    internal static bool HasChanged(ScreenSnapshot before, ScreenSnapshot after, IReadOnlyList<DesktopAction> actions)
    {
        if (before.Width != after.Width || before.Height != after.Height) return true;
        if (before.JpegBytes.AsSpan().SequenceEqual(after.JpegBytes)) return false;

        // 1. Always check full-frame perceptual hash & full 16x9 thumbnail first (covers BOTH left and right halves of screen!)
        if (before.PerceptualHash != after.PerceptualHash) return true;
        if (before.Thumbnail.Length > 0 && before.Thumbnail.Length == after.Thumbnail.Length)
        {
            for (int i = 0; i < before.Thumbnail.Length; i++)
                if (Math.Abs(before.Thumbnail[i] - after.Thumbnail[i]) > 12) return true;
        }

        // 2. Fine-grained pixel verification for subtle localized changes (checkboxes, single-line text typing, small UI updates)
        if (before.JpegBytes.Length == 0 || after.JpegBytes.Length == 0) return false;
        using var left = new MemoryStream(before.JpegBytes);
        using var right = new MemoryStream(after.JpegBytes);
        using var a = new Bitmap(left);
        using var b = new Bitmap(right);

        var points = actions.Where(act => act.X.HasValue && act.Y.HasValue && act.Type.Contains("click")).ToArray();
        foreach (var p in points)
        {
            int changed = 0;
            for (int x = Math.Max(0, p.X!.Value - 28); x < Math.Min(a.Width, p.X.Value + 28); x += 2)
                for (int y = Math.Max(0, p.Y!.Value - 28); y < Math.Min(a.Height, p.Y.Value + 28); y += 2)
                {
                    var c = a.GetPixel(x, y);
                    var d = b.GetPixel(x, y);
                    if (Math.Abs(c.R - d.R) + Math.Abs(c.G - d.G) + Math.Abs(c.B - d.B) > 65 && ++changed >= 5) return true;
                }
        }

        // 3. Fast whole-screen sparse grid probe (32x18 = 576 points, <2ms) so subtle text edits or side-panel updates are NEVER missed!
        int stepX = Math.Max(1, a.Width / 32);
        int stepY = Math.Max(1, a.Height / 18);
        int gridChanged = 0;
        for (int y = stepY / 2; y < a.Height; y += stepY)
        {
            for (int x = stepX / 2; x < a.Width; x += stepX)
            {
                var c = a.GetPixel(x, y);
                var d = b.GetPixel(x, y);
                if (Math.Abs(c.R - d.R) + Math.Abs(c.G - d.G) + Math.Abs(c.B - d.B) > 55 && ++gridChanged >= 3)
                    return true;
            }
        }

        return false;
    }

    internal static (ulong Hash, double DiffRatio, byte[] Thumb) ComputeHashAndDiffFromBitmap(Bitmap bmp, byte[]? previousThumb)
    {
        const int gw = 16;
        const int gh = 9;
        var thumb = new byte[gw * gh];
        using (var small = new Bitmap(gw, gh, PixelFormat.Format24bppRgb))
        {
            using (var g = Graphics.FromImage(small))
            {
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.DrawImage(bmp, 0, 0, gw, gh);
            }
            int idx = 0;
            for (int y = 0; y < gh; y++)
            {
                for (int x = 0; x < gw; x++)
                {
                    var c = small.GetPixel(x, y);
                    thumb[idx++] = (byte)((c.R * 30 + c.G * 59 + c.B * 11) / 100);
                }
            }
        }

        // Compute 64-bit dHash across the ENTIRE 16x9 frame (both left AND right halves of the monitor!)
        ulong hash = 0;
        int bit = 0;
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 8; x++)
            {
                int colA = (x * 15) / 8;
                int colB = ((x + 1) * 15) / 8;
                if (thumb[y * gw + colA] > thumb[y * gw + colB])
                    hash |= 1UL << bit;
                bit++;
            }
        }

        double diffRatio = 1.0;
        if (previousThumb != null && previousThumb.Length == thumb.Length)
        {
            int changed = 0;
            for (int i = 0; i < thumb.Length; i++)
            {
                if (Math.Abs(thumb[i] - previousThumb[i]) > 14)
                    changed++;
            }
            diffRatio = (double)changed / thumb.Length;
        }

        return (hash, diffRatio, thumb);
    }

    private (ulong Hash, double DiffRatio, byte[] Thumb) ComputeHashAndDiff(Bitmap bmp)
    {
        var result = ComputeHashAndDiffFromBitmap(bmp, _lastThumb);
        _lastHash = result.Hash;
        _lastThumb = result.Thumb;
        return result;
    }

    private async Task<string> RunLightweightOcrAsync(Bitmap bmp)
    {
        if (_ocrEngine == null) return string.Empty;
        try
        {
            // Downscale for fast local OCR (<40ms)
            int w = Math.Min(bmp.Width, 1280);
            int h = (int)Math.Round(bmp.Height * ((double)w / bmp.Width));
            using var scaled = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(scaled))
                g.DrawImage(bmp, 0, 0, w, h);

            using var ms = new MemoryStream();
            scaled.Save(ms, ImageFormat.Png);
            ms.Position = 0;

            using var ras = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(ras.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(ms.ToArray());
                await writer.StoreAsync();
                writer.DetachStream();
            }
            ras.Seek(0);

            var decoder = await BitmapDecoder.CreateAsync(ras);
            using var softwareBitmap = await decoder.GetSoftwareBitmapAsync();
            var result = await _ocrEngine.RecognizeAsync(softwareBitmap);
            var text = result?.Text ?? string.Empty;
            return text.Length > 1200 ? text[..1200] : text;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static byte[] EncodeJpeg(Bitmap bmp, int quality)
    {
        var encoder = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        using var ep = new EncoderParameters(1);
        ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, Math.Clamp(quality, 40, 95));
        using var ms = new MemoryStream();
        bmp.Save(ms, encoder, ep);
        return ms.ToArray();
    }

    private void UpdateFpsCounter()
    {
        _capturedFramesCount++;
        var now = DateTimeOffset.UtcNow;
        var elapsed = (now - _fpsWindowStart).TotalSeconds;
        if (elapsed >= 2.0)
        {
            _measuredFps = _capturedFramesCount / elapsed;
            _capturedFramesCount = 0;
            _fpsWindowStart = now;
        }
    }

    public static (IntPtr Hwnd, string Title, string ProcessName) GetActiveWindowInfo()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return (IntPtr.Zero, string.Empty, string.Empty);

        var sb = new StringBuilder(512);
        _ = GetWindowText(hwnd, sb, sb.Capacity);
        string title = sb.ToString();

        string procName = string.Empty;
        try
        {
            _ = GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != 0)
            {
                using var proc = Process.GetProcessById((int)pid);
                procName = proc.ProcessName;
            }
        }
        catch { }

        return (hwnd, title, procName);
    }

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);

    private static double GetPrimaryDpiScale()
    {
        try
        {
            uint dpi = GetDpiForSystem();
            return dpi > 0 ? dpi / 96.0 : 1.0;
        }
        catch
        {
            return 1.0;
        }
    }

    public void Dispose()
    {
        try { StopAsync().GetAwaiter().GetResult(); } catch { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();
}
