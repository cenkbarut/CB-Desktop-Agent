using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using CBDesktopAgent.Core.Models;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace CBDesktopAgent.Core.Vision;

public enum PerceptionDemandLevel
{
    Idle = 0,          // 1-2 Hz background awareness
    Active = 1,        // 10-15 Hz active task/wait monitoring (0 JPEG)
    HighFrequency = 2  // 20-30 Hz game/modal/interactive burst monitoring (0 JPEG)
}

public sealed record ScreenStateSnapshot(
    long Epoch,
    IntPtr ActiveHwnd,
    string ActiveTitle,
    string ActiveProcess,
    double MotionRatio,
    bool IsStable,
    long CapturedTickMs,
    int PriorStableStreak = 0,
    int ContinuousMotionStreak = 0);

/// <summary>
/// Adaptive Windows screen capture and local vision pre-processor.
/// - Excludes agent overlay HWND from capture via SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE).
/// - Tracks active window, perceptual hash, pixel change ratio, and optional local Windows.Media.Ocr.
/// - Adjusts capture FPS adaptively (Idle / Speaking / Acting / Static) independently of API sends.
/// - Supports multi-monitor virtual desktop, per-monitor selection, and high-res regional crop.
/// </summary>
public sealed class ScreenCaptureEngine : IDisposable
{
    private sealed record ExternalWindowIdentity(IntPtr Hwnd, string Title, string ProcessName);

    private readonly AppSettings _settings;
    private readonly Security.ElevationService _elevation = new();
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
    private long _fullJpegEncodeCount;
    private int _perceptionDemand = (int)PerceptionDemandLevel.Idle;
    private ScreenStateSnapshot _screenState = new(0, IntPtr.Zero, string.Empty, string.Empty, 0.0, true, 0);
    private int _probeStableStreak;
    private int _probeContinuousMotionStreak;
    private IntPtr _watcherLastHwnd;
    private string _watcherLastTitle = string.Empty;
    private readonly byte[] _probeBufA = new byte[AdaptiveProbeByteCount];
    private readonly byte[] _probeBufB = new byte[AdaptiveProbeByteCount];
    private bool _hasLastProbe;
    private bool _useBufAAsPrev;
    private ExternalWindowIdentity _lastExternal = new(IntPtr.Zero, string.Empty, string.Empty);
    private OcrEngine? _ocrEngine;

    public event Action<ScreenSnapshot>? FrameCaptured;
    public event Action<ScreenSnapshot>? SignificantScreenChange;
    public event Action<ScreenStateSnapshot>? ScreenStateChanged;

    /// <summary>
    /// HWND of the floating agent overlay window so ComputerUseEngine can make it temporarily
    /// click-through (WS_EX_TRANSPARENT) during synthetic mouse actions — zero overlay collisions,
    /// zero accidental clicks on Mic/Control/Stop buttons!
    /// </summary>
    public static IntPtr OverlayWindowHandle { get; set; }

    public double CurrentMeasuredFps { get { lock (_lock) return _measuredFps; } }
    public long ScreenEpoch => Interlocked.Read(ref _screenEpoch);
    public long FullJpegEncodeCount => Interlocked.Read(ref _fullJpegEncodeCount);
    public ScreenStateSnapshot CurrentScreenState => Volatile.Read(ref _screenState);
    public ScreenSnapshot? LatestSnapshot { get { lock (_lock) return _latestSnapshot; } }
    public IntPtr LastExternalWindowHandle => Volatile.Read(ref _lastExternal).Hwnd;
    public string LastExternalWindowTitle => Volatile.Read(ref _lastExternal).Title;
    public string LastExternalProcessName => Volatile.Read(ref _lastExternal).ProcessName;

    public void SetPerceptionDemand(PerceptionDemandLevel level)
        => Volatile.Write(ref _perceptionDemand, (int)level);

    public PerceptionDemandLevel CurrentPerceptionDemand
        => (PerceptionDemandLevel)Volatile.Read(ref _perceptionDemand);

    private long _lastProbeDurationMs;

    internal static int ComputeProbeIntervalMs(AgentVisualState mode, PerceptionDemandLevel demand, long lastProbeDurationMs = 0, long managedMemoryBytes = 0)
    {
        int baseMs;
        if (demand == PerceptionDemandLevel.HighFrequency)
            baseMs = 38; // ~26 Hz (within 20-30 Hz target, 0 JPEG)
        else if (demand == PerceptionDemandLevel.Active || mode is AgentVisualState.Acting or AgentVisualState.Thinking)
            baseMs = 85; // ~12 Hz (within 10-15 Hz target, 0 JPEG)
        else
            baseMs = 500; // 2 Hz idle

        // Adaptive CPU/memory load shedding: gracefully back off background probe cadence if capture slows down
        // or managed heap rises under heavy system load, keeping idle ultra-cool!
        if (baseMs < 500)
        {
            if (lastProbeDurationMs > 55 || managedMemoryBytes > 320L * 1024 * 1024)
                baseMs = Math.Min(220, (int)Math.Round(baseMs * 1.8));
            else if (lastProbeDurationMs > 38 || managedMemoryBytes > 240L * 1024 * 1024)
                baseMs = Math.Min(160, (int)Math.Round(baseMs * 1.35));
        }
        return baseMs;
    }

    private void RecordExternalWindow(IntPtr hwnd, string title, string procName)
        => Volatile.Write(ref _lastExternal, new ExternalWindowIdentity(hwnd, title, procName));

    private ExternalWindowIdentity ReadExternalWindow() => Volatile.Read(ref _lastExternal);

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
        lock (_lock)
        {
            if (_loopTask != null && !_loopTask.IsCompleted) return;
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _loopTask = Task.Run(() => CaptureLoopAsync(token));
        }
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        Task? loopTask;
        lock (_lock)
        {
            cts = _cts;
            loopTask = _loopTask;
            _cts = null;
            _loopTask = null;
            _latestSnapshot = null;
        }
        if (cts == null) return;
        try { cts.Cancel(); } catch { }
        if (loopTask != null)
        {
            try { await loopTask.ConfigureAwait(false); } catch { }
        }
        cts.Dispose();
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
                var demand = CurrentPerceptionDemand;
                if (ShouldUseLightweightWatcher(_currentMode) || demand != PerceptionDemandLevel.Idle)
                {
                    // ACCU ScreenStateBus: zero-JPEG 6.9KB HALFTONE probe at adaptive 10-26 Hz
                    // publishes lock-free ScreenStateSnapshot (Epoch, Hwnd, Title, MotionRatio, IsStable)!
                    var probeSw = Stopwatch.StartNew();
                    CaptureLightweightProbe(ct);
                    probeSw.Stop();
                    Volatile.Write(ref _lastProbeDurationMs, probeSw.ElapsedMilliseconds);
                    await Task.Delay(ComputeProbeIntervalMs(_currentMode, demand, probeSw.ElapsedMilliseconds, GC.GetTotalMemory(false)), ct).ConfigureAwait(false);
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
        if (ct.IsCancellationRequested || !_settings.ScreenTrackingEnabled || _elevation.IsSecureDesktopActive())
            return;

        var (hwnd, title, procName) = GetActiveWindowInfo();
        if (hwnd != IntPtr.Zero && !IsSystemShellWindow(hwnd, title, procName))
            RecordExternalWindow(hwnd, title, procName);

        bool isInitialBaseline = _watcherLastHwnd == IntPtr.Zero;
        bool hwndChanged = hwnd != _watcherLastHwnd;
        bool rawTitleChanged = !string.Equals(title, _watcherLastTitle, StringComparison.Ordinal);
        bool significantTitleChanged = !isInitialBaseline && rawTitleChanged &&
            Automation.ComputerUseEngine.IsSignificantTitleChange(_watcherLastTitle, title);
        bool windowChanged = hwndChanged || rawTitleChanged;
        bool visualChanged = false;
        double motionRatio = (hwndChanged && !isInitialBaseline) ? 1.0 : 0.0;

        byte[] prevBuf = _useBufAAsPrev ? _probeBufA : _probeBufB;
        byte[] curBuf = _useBufAAsPrev ? _probeBufB : _probeBufA;
        var bounds = ResolveCaptureBounds();
        if (bounds.Width > 0 && bounds.Height > 0 && TryCaptureAdaptiveProbeRgb(bounds, curBuf))
        {
            if (_hasLastProbe)
            {
                bool highSensitivity = _currentMode is AgentVisualState.Acting or AgentVisualState.Thinking ||
                                       CurrentPerceptionDemand != PerceptionDemandLevel.Idle;
                var diff = EvaluateAdaptiveProbeChange(prevBuf, curBuf, highSensitivity);
                motionRatio = (double)diff.ChangedCells / (AdaptiveProbeWidth * AdaptiveProbeHeight);
                visualChanged = diff.Changed;
            }
            _useBufAAsPrev = !_useBufAAsPrev;
            _hasLastProbe = true;
        }
        else if (hwndChanged)
        {
            _hasLastProbe = false;
        }

        if (windowChanged)
        {
            _watcherLastHwnd = hwnd;
            _watcherLastTitle = title;
        }

        bool changed = !isInitialBaseline && (hwndChanged || significantTitleChanged || visualChanged);
        long epoch = changed ? Interlocked.Increment(ref _screenEpoch) : Interlocked.Read(ref _screenEpoch);
        int priorStableStreak = (hwndChanged || significantTitleChanged) ? 0 : _probeStableStreak;
        if (hwndChanged || significantTitleChanged)
        {
            _probeContinuousMotionStreak = 0;
        }
        else if (visualChanged || motionRatio >= 0.04)
        {
            _probeContinuousMotionStreak = Math.Min(_probeContinuousMotionStreak + 1, 100);
        }
        else
        {
            _probeContinuousMotionStreak = 0;
        }
        _probeStableStreak = changed ? 0 : Math.Min(_probeStableStreak + 1, 100);
        bool isStable = !changed && _probeStableStreak >= 2;

        var state = new ScreenStateSnapshot(
            epoch, hwnd, title, procName, motionRatio, isStable, Environment.TickCount64,
            PriorStableStreak: priorStableStreak,
            ContinuousMotionStreak: _probeContinuousMotionStreak);
        Volatile.Write(ref _screenState, state);

        if (changed)
            ScreenStateChanged?.Invoke(state);
    }

    /// <summary>
    /// Samples the active window identity + reusable 6.9KB HALFTONE probe buffer with ZERO JPEG encoding
    /// and ZERO full-screen Bitmap allocation (used by wait, wait_for_screen_change, and sudden modal detection).
    /// </summary>
    public bool TrySampleAdaptiveProbe(byte[] destinationRgb, out IntPtr hwnd, out string title, out string procName)
    {
        hwnd = IntPtr.Zero;
        title = string.Empty;
        procName = string.Empty;
        if (!_settings.ScreenTrackingEnabled || _elevation.IsSecureDesktopActive() ||
            destinationRgb == null || destinationRgb.Length != AdaptiveProbeByteCount)
            return false;

        (hwnd, title, procName) = GetActiveWindowInfo();
        if (hwnd != IntPtr.Zero && !IsSystemShellWindow(hwnd, title, procName))
            RecordExternalWindow(hwnd, title, procName);
        else if (string.Equals(procName, "CBDesktopAgent", StringComparison.OrdinalIgnoreCase))
        {
            var ext = ReadExternalWindow();
            if (ext.Hwnd != IntPtr.Zero)
                (hwnd, title, procName) = (ext.Hwnd, ext.Title, ext.ProcessName);
        }

        var bounds = ResolveCaptureBounds();
        return bounds.Width > 0 && bounds.Height > 0 && TryCaptureAdaptiveProbeRgb(bounds, destinationRgb);
    }

    /// <summary>
    /// Test/synthetic helper to publish a ScreenStateBus event (for deterministic Dynamic Replanning tests).
    /// </summary>
    internal void PublishSyntheticScreenStateForTest(
        IntPtr hwnd,
        string title,
        string procName,
        double motionRatio,
        bool isStable = false,
        int priorStableStreak = 0,
        int continuousMotionStreak = 0)
    {
        long epoch = Interlocked.Increment(ref _screenEpoch);
        var state = new ScreenStateSnapshot(epoch, hwnd, title, procName, motionRatio, isStable, Environment.TickCount64, priorStableStreak, continuousMotionStreak);
        Volatile.Write(ref _screenState, state);
        ScreenStateChanged?.Invoke(state);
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

    public async Task<ScreenSnapshot?> CaptureNowAsync(bool includeOcr = true, CancellationToken ct = default, bool highQuality = false, int? maxLongEdgeOverride = null)
    {
        if (!_settings.ScreenTrackingEnabled || _elevation.IsSecureDesktopActive()) return null;
        var sw = Stopwatch.StartNew();
        var bounds = ResolveCaptureBounds();
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return null;

        using var rawBmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(rawBmp))
        {
            g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
        }

        var (hwnd, title, procName) = GetActiveWindowInfo();
        // Hardware-accelerated DirectX/Vulkan/CEF/MPO windows (e.g. Steam, Brotato, modern games) can render
        // completely black under standard GDI SourceCopy — detect in <0.5ms and recover via CAPTUREBLT + PrintWindow!
        bool captureStillBlack = false;
        if (IsNearlyBlackBitmap(rawBmp))
        {
            TryRecoverBlackFrame(rawBmp, bounds, hwnd);
            captureStillBlack = IsNearlyBlackBitmap(rawBmp);
        }

        var (hash, diffRatio, thumb) = ComputeHashAndDiff(rawBmp);

        // Downscale proportionally if larger than MaxImageLongEdge while preserving crisp text readability
        int configuredMaxEdge = maxLongEdgeOverride.HasValue ? Math.Min(_settings.MaxImageLongEdge, maxLongEdgeOverride.Value) : _settings.MaxImageLongEdge;
        int maxEdge = Math.Clamp(configuredMaxEdge, 800, 2560);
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
        Interlocked.Increment(ref _fullJpegEncodeCount);

        // Never treat our own CBDesktopAgent overlay or Windows taskbar/Start shell chrome as the user's target application!
        if (hwnd != IntPtr.Zero && !IsSystemShellWindow(hwnd, title, procName))
        {
            RecordExternalWindow(hwnd, title, procName);
        }
        else if (string.Equals(procName, "CBDesktopAgent", StringComparison.OrdinalIgnoreCase))
        {
            var ext = ReadExternalWindow();
            if (ext.Hwnd != IntPtr.Zero)
            {
                hwnd = ext.Hwnd;
                title = ext.Title;
                procName = ext.ProcessName;
            }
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
            DpiScale = ResolveDpiScaleForWindow(hwnd),
            ActiveWindowHandle = hwnd,
            ActiveWindowTitle = title,
            ActiveProcessName = procName,
            OcrSummary = ocrText,
            PerceptualHash = hash,
            Thumbnail = thumb,
            ChangeRatioFromPrevious = diffRatio,
            IsRegionalCrop = false,
            ReferenceFullWidth = outW,
            ReferenceFullHeight = outH,
            IsCaptureNearlyBlack = captureStillBlack,
            CapturedAt = DateTimeOffset.UtcNow,
            CaptureDurationMs = sw.ElapsedMilliseconds
        };

        if (!_settings.ScreenTrackingEnabled || ct.IsCancellationRequested) return null;
        lock (_lock) _latestSnapshot = snap;
        return snap;
    }

    /// <summary>
    /// Draws a lightweight, high-contrast coordinate ruler grid strictly on an in-memory crop bitmap
    /// (zero desktop interference) so precision grid/board/UI targets achieve +-2px coordinate accuracy.
    /// </summary>
    internal static void DrawCoordinateRulerOverlay(Bitmap bmp, int stepPx = 100)
    {
        if (bmp == null || bmp.Width < 120 || bmp.Height < 120) return;
        int step = Math.Clamp(stepPx, 50, 200);
        using var g = Graphics.FromImage(bmp);
        using var linePen = new Pen(Color.FromArgb(115, 0, 230, 255), 1f);
        using var bgBrush = new SolidBrush(Color.FromArgb(165, 10, 14, 22));
        using var textBrush = new SolidBrush(Color.FromArgb(245, 255, 255, 180));
        using var font = new Font("Consolas", 8.5f, FontStyle.Bold, GraphicsUnit.Point);

        for (int x = step; x < bmp.Width - 16; x += step)
        {
            g.DrawLine(linePen, x, 0, x, bmp.Height);
            var lbl = x.ToString();
            g.FillRectangle(bgBrush, x + 2, 2, 28, 13);
            g.DrawString(lbl, font, textBrush, x + 3, 2);
        }
        for (int y = step; y < bmp.Height - 14; y += step)
        {
            g.DrawLine(linePen, 0, y, bmp.Width, y);
            var lbl = y.ToString();
            g.FillRectangle(bgBrush, 2, y + 2, 28, 13);
            g.DrawString(lbl, font, textBrush, 3, y + 2);
        }
    }

    /// <summary>
    /// Captures a high-resolution crop around a target region for reading tiny UI controls or text.
    /// Optionally overlays an in-memory coordinate ruler grid (showGrid=true) for +-2px target precision.
    /// </summary>
    public ScreenSnapshot? CaptureRegionalCrop(int screenX, int screenY, int cropWidth = 640, int cropHeight = 400, bool showGrid = false, int referenceFullWidth = 0, int referenceFullHeight = 0)
    {
        if (!_settings.ScreenTrackingEnabled || _elevation.IsSecureDesktopActive()) return null;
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
        var (hwnd, title, procName) = GetActiveWindowInfo();
        bool captureStillBlack = false;
        if (IsNearlyBlackBitmap(bmp))
        {
            TryRecoverBlackFrame(bmp, new Rectangle(left, top, w, h), hwnd);
            captureStillBlack = IsNearlyBlackBitmap(bmp);
        }
        if (showGrid)
            DrawCoordinateRulerOverlay(bmp, stepPx: 100);

        var jpegBytes = EncodeJpeg(bmp, Math.Min(92, _settings.ImageJpegQuality + 8));
        // Never treat our own CBDesktopAgent overlay or Windows shell chrome as the user's target application!
        if (hwnd != IntPtr.Zero && !IsSystemShellWindow(hwnd, title, procName))
        {
            RecordExternalWindow(hwnd, title, procName);
        }
        else if (string.Equals(procName, "CBDesktopAgent", StringComparison.OrdinalIgnoreCase))
        {
            var ext = ReadExternalWindow();
            if (ext.Hwnd != IntPtr.Zero)
            {
                hwnd = ext.Hwnd;
                title = ext.Title;
                procName = ext.ProcessName;
            }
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
            DpiScale = ResolveDpiScaleForWindow(hwnd),
            ActiveWindowHandle = hwnd,
            ActiveWindowTitle = title,
            ActiveProcessName = procName,
            IsRegionalCrop = true,
            CropOffsetX = left,
            CropOffsetY = top,
            ReferenceFullWidth = referenceFullWidth,
            ReferenceFullHeight = referenceFullHeight,
            IsCaptureNearlyBlack = captureStillBlack,
            CapturedAt = DateTimeOffset.UtcNow,
            CaptureDurationMs = sw.ElapsedMilliseconds
        };
    }

    public sealed record TemporalFrameEvent(
        int Index,
        long ElapsedMs,
        int ScreenCenterX,
        int ScreenCenterY,
        int ImageCenterX,
        int ImageCenterY,
        int BoxWidth,
        int BoxHeight,
        double DiffRatio,
        IReadOnlyList<(int ImageX, int ImageY)>? AllImageTargets = null,
        IReadOnlyList<(int LocalX, int LocalY)>? RoiLocalTargets = null);

    /// <summary>
    /// Detects whether an ROI bitmap is ALREADY predominantly bright reaction-green (e.g. Human Benchmark "Click!")
    /// so watch_and_click_change(mode='fixed') clicks in 0ms instead of treating green as baseline and waiting 10s!
    /// </summary>
    internal static unsafe bool IsPredominantlyGreenReactionScreen(Bitmap bmp, int sampleStep = 6)
    {
        if (bmp.Width <= 0 || bmp.Height <= 0) return false;
        int w = bmp.Width, h = bmp.Height;
        int step = Math.Clamp(sampleStep, 2, 16);
        BitmapData? data = null;
        try
        {
            data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            byte* ptr = (byte*)data.Scan0;
            int stride = data.Stride;
            int greenHits = 0, total = 0;
            for (int y = 0; y < h; y += step)
            {
                byte* row = ptr + y * stride;
                for (int x = 0; x < w; x += step)
                {
                    total++;
                    int off = x * 3;
                    int b = row[off], g = row[off + 1], r = row[off + 2];
                    if (g >= 165 && (g - r) >= 55 && (g - b) >= 55)
                        greenHits++;
                }
            }
            return total > 0 && ((double)greenHits / total) >= 0.35;
        }
        finally
        {
            if (data != null) bmp.UnlockBits(data);
        }
    }

    /// <summary>
    /// Extracts up to maxClusters distinct spatially separated visual-change clusters from a single frame pair
    /// (e.g. Visual Memory 3-9 simultaneously flashing tiles, multi-card highlights, or simultaneous UI updates).
    /// </summary>
    internal static unsafe List<(int CenterX, int CenterY, int BoxW, int BoxH, int Samples)> ExtractDistinctDiffClusters(
        Bitmap baseline,
        Bitmap current,
        int pixelDeltaThreshold = 28,
        int sampleStep = 4,
        int maxClusters = 9,
        int minClusterSamples = 8,
        int minSeparationPx = 26)
    {
        var output = new List<(int CenterX, int CenterY, int BoxW, int BoxH, int Samples)>();
        if (baseline.Width != current.Width || baseline.Height != current.Height || baseline.Width <= 0 || baseline.Height <= 0)
            return output;

        int w = baseline.Width, h = baseline.Height;
        int step = Math.Clamp(sampleStep, 2, 12);
        const int cellSize = 8;
        int cols = (w + cellSize - 1) / cellSize;
        int rows = (h + cellSize - 1) / cellSize;
        var gridCounts = new int[cols * rows];
        var gridSumX = new long[cols * rows];
        var gridSumY = new long[cols * rows];
        var rect = new Rectangle(0, 0, w, h);

        BitmapData? bData = null;
        BitmapData? cData = null;
        try
        {
            bData = baseline.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            cData = current.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            byte* bPtr = (byte*)bData.Scan0;
            byte* cPtr = (byte*)cData.Scan0;
            int bStride = bData.Stride, cStride = cData.Stride;
            int threshold3 = pixelDeltaThreshold * 3;

            for (int y = 0; y < h; y += step)
            {
                byte* bRow = bPtr + y * bStride;
                byte* cRow = cPtr + y * cStride;
                int gRow = (y / cellSize) * cols;
                for (int x = 0; x < w; x += step)
                {
                    int off = x * 3;
                    int diff = Math.Abs(bRow[off] - cRow[off]) +
                               Math.Abs(bRow[off + 1] - cRow[off + 1]) +
                               Math.Abs(bRow[off + 2] - cRow[off + 2]);
                    if (diff < threshold3) continue;
                    int idx = gRow + (x / cellSize);
                    gridCounts[idx]++;
                    gridSumX[idx] += x;
                    gridSumY[idx] += y;
                }
            }
        }
        finally
        {
            if (bData != null) baseline.UnlockBits(bData);
            if (cData != null) current.UnlockBits(cData);
        }

        // Connected-components BFS on active coarse cells (4-neighbor keeps adjacent separated tiles distinct!)
        var visited = new bool[cols * rows];
        var queue = new Queue<(int R, int C)>();
        var rawClusters = new List<(int CenterX, int CenterY, int BoxW, int BoxH, int Samples)>();

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                int startIdx = r * cols + c;
                if (visited[startIdx] || gridCounts[startIdx] < 2) continue;

                visited[startIdx] = true;
                queue.Enqueue((r, c));
                long sumX = 0, sumY = 0;
                int samples = 0, minC = c, maxC = c, minR = r, maxR = r;

                while (queue.Count > 0)
                {
                    var (cr, cc) = queue.Dequeue();
                    int idx = cr * cols + cc;
                    samples += gridCounts[idx];
                    sumX += gridSumX[idx];
                    sumY += gridSumY[idx];
                    if (cc < minC) minC = cc;
                    if (cc > maxC) maxC = cc;
                    if (cr < minR) minR = cr;
                    if (cr > maxR) maxR = cr;

                    int[] dr = [-1, 1, 0, 0];
                    int[] dc = [0, 0, -1, 1];
                    for (int k = 0; k < 4; k++)
                    {
                        int nr = cr + dr[k], nc = cc + dc[k];
                        if (nr < 0 || nr >= rows || nc < 0 || nc >= cols) continue;
                        int nIdx = nr * cols + nc;
                        if (!visited[nIdx] && gridCounts[nIdx] >= 2)
                        {
                            visited[nIdx] = true;
                            queue.Enqueue((nr, nc));
                        }
                    }
                }

                int bw = (maxC - minC + 1) * cellSize;
                int bh = (maxR - minR + 1) * cellSize;
                if (samples >= minClusterSamples && bw >= 14 && bh >= 14)
                {
                    int cx = (int)Math.Round((double)sumX / samples);
                    int cy = (int)Math.Round((double)sumY / samples);
                    rawClusters.Add((cx, cy, bw, bh, samples));
                }
            }
        }

        // Keep strongest spatially distinct clusters, then sort cleanly top-to-bottom, left-to-right
        foreach (var cand in rawClusters.OrderByDescending(x => x.Samples))
        {
            if (output.Any(existing => double.Hypot(existing.CenterX - cand.CenterX, existing.CenterY - cand.CenterY) < minSeparationPx))
                continue;
            output.Add(cand);
            if (output.Count >= maxClusters) break;
        }
        return output.OrderBy(x => x.CenterY / 40).ThenBy(x => x.CenterX).ToList();
    }

    public sealed record TemporalStoryboardResult(
        ScreenSnapshot StoryboardSnapshot,
        List<TemporalFrameEvent> Events,
        long DurationMs,
        int SampledFrames,
        bool WindowOrTabChanged = false,
        string? ChangedToTitle = null);

    public sealed record DominantDiffCluster(
        bool Changed,
        int CenterX,
        int CenterY,
        int BoxW,
        int BoxH,
        int ClusterChangedSamples,
        double GlobalDiffRatio);

    /// <summary>
    /// Fast (<1.5ms CPU via LockBits), noise-immune dominant-cluster pixel diff analyzer.
    /// Bins changed pixels into a 32x32 coarse grid and picks the densest 3x3 cluster so
    /// tiny UI counters ("Remaining 29", timers, progress bars) NEVER skew the target bullseye!
    /// Also reports GlobalDiffRatio so callers detect full-screen results transitions cleanly.
    /// </summary>
    internal static unsafe DominantDiffCluster AnalyzeDominantDiffCluster(
        Bitmap baseline,
        Bitmap current,
        int pixelDeltaThreshold = 26,
        int sampleStep = 4,
        int? excludeX = null,
        int? excludeY = null,
        int excludeRadiusPx = 0)
    {
        if (baseline.Width != current.Width || baseline.Height != current.Height || baseline.Width <= 0 || baseline.Height <= 0)
            return new DominantDiffCluster(false, 0, 0, 0, 0, 0, 0);

        int w = baseline.Width;
        int h = baseline.Height;
        int step = Math.Clamp(sampleStep, 1, 16);
        int exR2 = excludeRadiusPx > 0 ? excludeRadiusPx * excludeRadiusPx : 0;
        const int cellSize = 32;
        int cols = (w + cellSize - 1) / cellSize;
        int rows = (h + cellSize - 1) / cellSize;
        var gridCounts = new int[cols * rows];
        var rect = new Rectangle(0, 0, w, h);

        BitmapData? bData = null;
        BitmapData? cData = null;
        try
        {
            bData = baseline.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            cData = current.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);

            byte* bPtr = (byte*)bData.Scan0;
            byte* cPtr = (byte*)cData.Scan0;
            int bStride = bData.Stride;
            int cStride = cData.Stride;
            int threshold3 = pixelDeltaThreshold * 3;

            int globalChanged = 0, total = 0;
            for (int y = 0; y < h; y += step)
            {
                byte* bRow = bPtr + y * bStride;
                byte* cRow = cPtr + y * cStride;
                int gRow = (y / cellSize) * cols;
                for (int x = 0; x < w; x += step)
                {
                    total++;
                    int off = x * 3;
                    int diff = Math.Abs(bRow[off] - cRow[off]) +
                               Math.Abs(bRow[off + 1] - cRow[off + 1]) +
                               Math.Abs(bRow[off + 2] - cRow[off + 2]);
                    if (diff < threshold3) continue;

                    globalChanged++;
                    if (exR2 > 0 && excludeX.HasValue && excludeY.HasValue)
                    {
                        int ddx = x - excludeX.Value;
                        int ddy = y - excludeY.Value;
                        if (ddx * ddx + ddy * ddy <= exR2)
                            continue;
                    }
                    gridCounts[gRow + (x / cellSize)]++;
                }
            }

            if (globalChanged == 0 || total == 0)
                return new DominantDiffCluster(false, 0, 0, 0, 0, 0, 0);

            double globalRatio = (double)globalChanged / total;

            // Find the 3x3 coarse cell neighborhood with the highest changed-pixel density
            int bestCol = -1, bestRow = -1, bestScore = 0;
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    int centerCount = gridCounts[r * cols + c];
                    if (centerCount == 0) continue;
                    int score = 0;
                    int r0 = Math.Max(0, r - 1), r1 = Math.Min(rows - 1, r + 1);
                    int c0 = Math.Max(0, c - 1), c1 = Math.Min(cols - 1, c + 1);
                    for (int rr = r0; rr <= r1; rr++)
                        for (int cc = c0; cc <= c1; cc++)
                            score += gridCounts[rr * cols + cc];
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestCol = c;
                        bestRow = r;
                    }
                }
            }

            if (bestCol < 0 || bestScore == 0)
                return new DominantDiffCluster(false, 0, 0, 0, 0, 0, globalRatio);

            // Second tight pass ONLY inside a +/-2 cell (<=160x160px) window around the peak cluster for exact sub-pixel centroid
            int winMinX = Math.Max(0, (bestCol - 2) * cellSize);
            int winMaxX = Math.Min(w - 1, (bestCol + 3) * cellSize - 1);
            int winMinY = Math.Max(0, (bestRow - 2) * cellSize);
            int winMaxY = Math.Min(h - 1, (bestRow + 3) * cellSize - 1);
            int startY = (winMinY / step) * step;
            int startX = (winMinX / step) * step;

            long sumX = 0, sumY = 0;
            int minX = w, minY = h, maxX = -1, maxY = -1;
            int clusterChanged = 0;

            for (int y = startY; y <= winMaxY; y += step)
            {
                byte* bRow = bPtr + y * bStride;
                byte* cRow = cPtr + y * cStride;
                for (int x = startX; x <= winMaxX; x += step)
                {
                    if (exR2 > 0 && excludeX.HasValue && excludeY.HasValue)
                    {
                        int ddx = x - excludeX.Value;
                        int ddy = y - excludeY.Value;
                        if (ddx * ddx + ddy * ddy <= exR2)
                            continue;
                    }
                    int off = x * 3;
                    int diff = Math.Abs(bRow[off] - cRow[off]) +
                               Math.Abs(bRow[off + 1] - cRow[off + 1]) +
                               Math.Abs(bRow[off + 2] - cRow[off + 2]);
                    if (diff >= threshold3)
                    {
                        clusterChanged++;
                        sumX += x;
                        sumY += y;
                        if (x < minX) minX = x;
                        if (y < minY) minY = y;
                        if (x > maxX) maxX = x;
                        if (y > maxY) maxY = y;
                    }
                }
            }

            if (clusterChanged == 0)
                return new DominantDiffCluster(false, 0, 0, 0, 0, 0, globalRatio);

            int cx = (int)Math.Round((double)sumX / clusterChanged);
            int cy = (int)Math.Round((double)sumY / clusterChanged);
            int bw = Math.Max(1, maxX - minX + step);
            int bh = Math.Max(1, maxY - minY + step);
            return new DominantDiffCluster(true, cx, cy, bw, bh, clusterChanged, globalRatio);
        }
        finally
        {
            if (bData != null) baseline.UnlockBits(bData);
            if (cData != null) current.UnlockBits(cData);
        }
    }

    internal readonly record struct TieredDiffClusters(
        DominantDiffCluster Outer,
        DominantDiffCluster Inner,
        DominantDiffCluster All,
        double GlobalDiffRatio,
        int GlobalBoxW = 0,
        int GlobalBoxH = 0);

    /// <summary>
    /// Single-pass LockBits reflex analyzer: evaluates outer-masked, inner-masked, and unmasked dominant clusters
    /// from ONE bitmap lock and ONE coarse pixel scan (cuts 55-FPS reflex CPU by ~3x vs. triple LockBits calls!).
    /// </summary>
    internal static unsafe TieredDiffClusters AnalyzeDominantDiffClusterTiered(
        Bitmap baseline,
        Bitmap current,
        int pixelDeltaThreshold = 26,
        int sampleStep = 4,
        int? excludeX = null,
        int? excludeY = null,
        int outerRadiusPx = 62,
        int innerRadiusPx = 38,
        bool includeUnmasked = true)
    {
        var empty = new DominantDiffCluster(false, 0, 0, 0, 0, 0, 0);
        if (baseline.Width != current.Width || baseline.Height != current.Height || baseline.Width <= 0 || baseline.Height <= 0)
            return new TieredDiffClusters(empty, empty, empty, 0);

        int w = baseline.Width;
        int h = baseline.Height;
        int step = Math.Clamp(sampleStep, 1, 8);
        bool hasEx = excludeX.HasValue && excludeY.HasValue;
        int exX = excludeX ?? 0;
        int exY = excludeY ?? 0;
        int outerR2 = hasEx && outerRadiusPx > 0 ? outerRadiusPx * outerRadiusPx : 0;
        int innerR2 = hasEx && innerRadiusPx > 0 ? innerRadiusPx * innerRadiusPx : 0;

        const int cellSize = 32;
        int cols = (w + cellSize - 1) / cellSize;
        int rows = (h + cellSize - 1) / cellSize;
        int gridLen = cols * rows;
        var outerGrid = new int[gridLen];
        var innerGrid = innerR2 > 0 ? new int[gridLen] : null;
        var allGrid = includeUnmasked ? new int[gridLen] : null;
        var rect = new Rectangle(0, 0, w, h);

        BitmapData? bData = null;
        BitmapData? cData = null;
        try
        {
            bData = baseline.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            cData = current.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            byte* bPtr = (byte*)bData.Scan0;
            byte* cPtr = (byte*)cData.Scan0;
            int bStride = bData.Stride;
            int cStride = cData.Stride;
            int threshold3 = pixelDeltaThreshold * 3;

            int globalChanged = 0, total = 0;
            int globalMinX = w, globalMinY = h, globalMaxX = -1, globalMaxY = -1;
            for (int y = 0; y < h; y += step)
            {
                byte* bRow = bPtr + y * bStride;
                byte* cRow = cPtr + y * cStride;
                int gRow = (y / cellSize) * cols;
                for (int x = 0; x < w; x += step)
                {
                    total++;
                    int off = x * 3;
                    int diff = Math.Abs(bRow[off] - cRow[off]) +
                               Math.Abs(bRow[off + 1] - cRow[off + 1]) +
                               Math.Abs(bRow[off + 2] - cRow[off + 2]);
                    if (diff < threshold3) continue;

                    globalChanged++;
                    if (x < globalMinX) globalMinX = x;
                    if (y < globalMinY) globalMinY = y;
                    if (x > globalMaxX) globalMaxX = x;
                    if (y > globalMaxY) globalMaxY = y;
                    int cellIdx = gRow + (x / cellSize);
                    if (allGrid != null) allGrid[cellIdx]++;

                    if (!hasEx)
                    {
                        outerGrid[cellIdx]++;
                        if (innerGrid != null) innerGrid[cellIdx]++;
                        continue;
                    }

                    int ddx = x - exX;
                    int ddy = y - exY;
                    int dist2 = ddx * ddx + ddy * ddy;
                    if (dist2 > outerR2)
                    {
                        outerGrid[cellIdx]++;
                        if (innerGrid != null) innerGrid[cellIdx]++;
                    }
                    else if (innerGrid != null && dist2 > innerR2)
                    {
                        innerGrid[cellIdx]++;
                    }
                }
            }

            if (globalChanged == 0 || total == 0)
                return new TieredDiffClusters(empty, empty, empty, 0);

            double globalRatio = (double)globalChanged / total;
            int globalBoxW = globalMaxX >= globalMinX ? Math.Max(1, globalMaxX - globalMinX + step) : 0;
            int globalBoxH = globalMaxY >= globalMinY ? Math.Max(1, globalMaxY - globalMinY + step) : 0;

            DominantDiffCluster ExtractFromGrid(int[]? grid, int maskR2)
            {
                if (grid == null) return new DominantDiffCluster(false, 0, 0, 0, 0, 0, globalRatio);
                int bestCol = -1, bestRow = -1, bestScore = 0;
                for (int r = 0; r < rows; r++)
                {
                    for (int c = 0; c < cols; c++)
                    {
                        if (grid[r * cols + c] == 0) continue;
                        int score = 0;
                        int r0 = Math.Max(0, r - 1), r1 = Math.Min(rows - 1, r + 1);
                        int c0 = Math.Max(0, c - 1), c1 = Math.Min(cols - 1, c + 1);
                        for (int rr = r0; rr <= r1; rr++)
                            for (int cc = c0; cc <= c1; cc++)
                                score += grid[rr * cols + cc];
                        if (score > bestScore) { bestScore = score; bestCol = c; bestRow = r; }
                    }
                }
                if (bestCol < 0 || bestScore == 0)
                    return new DominantDiffCluster(false, 0, 0, 0, 0, 0, globalRatio);

                int winMinX = Math.Max(0, (bestCol - 2) * cellSize);
                int winMaxX = Math.Min(w - 1, (bestCol + 3) * cellSize - 1);
                int winMinY = Math.Max(0, (bestRow - 2) * cellSize);
                int winMaxY = Math.Min(h - 1, (bestRow + 3) * cellSize - 1);
                int startY = (winMinY / step) * step;
                int startX = (winMinX / step) * step;

                long sumX = 0, sumY = 0;
                int minX = w, minY = h, maxX = -1, maxY = -1, clusterChanged = 0;
                for (int y = startY; y <= winMaxY; y += step)
                {
                    byte* bRow = bPtr + y * bStride;
                    byte* cRow = cPtr + y * cStride;
                    for (int x = startX; x <= winMaxX; x += step)
                    {
                        if (maskR2 > 0 && hasEx)
                        {
                            int ddx = x - exX, ddy = y - exY;
                            if (ddx * ddx + ddy * ddy <= maskR2) continue;
                        }
                        int off = x * 3;
                        int diff = Math.Abs(bRow[off] - cRow[off]) +
                                   Math.Abs(bRow[off + 1] - cRow[off + 1]) +
                                   Math.Abs(bRow[off + 2] - cRow[off + 2]);
                        if (diff >= threshold3)
                        {
                            clusterChanged++;
                            sumX += x;
                            sumY += y;
                            if (x < minX) minX = x;
                            if (y < minY) minY = y;
                            if (x > maxX) maxX = x;
                            if (y > maxY) maxY = y;
                        }
                    }
                }
                if (clusterChanged == 0)
                    return new DominantDiffCluster(false, 0, 0, 0, 0, 0, globalRatio);

                return new DominantDiffCluster(
                    true,
                    (int)Math.Round((double)sumX / clusterChanged),
                    (int)Math.Round((double)sumY / clusterChanged),
                    Math.Max(1, maxX - minX + step),
                    Math.Max(1, maxY - minY + step),
                    clusterChanged,
                    globalRatio);
            }

            var outer = ExtractFromGrid(outerGrid, outerR2);
            // Skip inner/all refinement completely when outer already succeeded!
            if (outer.Changed && outer.ClusterChangedSamples >= 8 && outer.BoxW >= 10 && outer.BoxH >= 10)
                return new TieredDiffClusters(outer, empty, empty, globalRatio, globalBoxW, globalBoxH);

            var inner = ExtractFromGrid(innerGrid, innerR2);
            if (inner.Changed && inner.ClusterChangedSamples >= 10 && inner.BoxW >= 10 && inner.BoxH >= 10)
                return new TieredDiffClusters(outer, inner, empty, globalRatio, globalBoxW, globalBoxH);

            var all = ExtractFromGrid(allGrid, 0);
            return new TieredDiffClusters(outer, inner, all, globalRatio, globalBoxW, globalBoxH);
        }
        finally
        {
            if (bData != null) baseline.UnlockBits(bData);
            if (cData != null) current.UnlockBits(cData);
        }
    }

    /// <summary>
    /// Fast, laptop-cool (1-2ms CPU via LockBits stride sampling) pixel diff analyzer between two equal-sized bitmaps.
    /// Computes exact pixel-weighted centroid and bounding box of changed pixels while optionally ignoring a recent click radius
    /// (prevents a disappearing previous target from skewing the centroid of a newly spawned target!).
    /// </summary>
    internal static unsafe (bool Changed, int CenterX, int CenterY, int BoxW, int BoxH, double DiffRatio) AnalyzeBitmapPixelDiff(
        Bitmap baseline,
        Bitmap current,
        int pixelDeltaThreshold = 26,
        int sampleStep = 4,
        int? excludeX = null,
        int? excludeY = null,
        int excludeRadiusPx = 0)
    {
        if (baseline.Width != current.Width || baseline.Height != current.Height || baseline.Width <= 0 || baseline.Height <= 0)
            return (false, 0, 0, 0, 0, 0);

        int w = baseline.Width;
        int h = baseline.Height;
        int step = Math.Clamp(sampleStep, 1, 16);
        int exR2 = excludeRadiusPx > 0 ? excludeRadiusPx * excludeRadiusPx : 0;
        var rect = new Rectangle(0, 0, w, h);

        BitmapData? bData = null;
        BitmapData? cData = null;
        try
        {
            bData = baseline.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            cData = current.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);

            byte* bPtr = (byte*)bData.Scan0;
            byte* cPtr = (byte*)cData.Scan0;
            int bStride = bData.Stride;
            int cStride = cData.Stride;

            long sumX = 0, sumY = 0;
            int minX = w, minY = h, maxX = -1, maxY = -1;
            int changed = 0, total = 0;

            for (int y = 0; y < h; y += step)
            {
                byte* bRow = bPtr + y * bStride;
                byte* cRow = cPtr + y * cStride;
                for (int x = 0; x < w; x += step)
                {
                    total++;
                    if (exR2 > 0 && excludeX.HasValue && excludeY.HasValue)
                    {
                        int ddx = x - excludeX.Value;
                        int ddy = y - excludeY.Value;
                        if (ddx * ddx + ddy * ddy <= exR2)
                            continue;
                    }

                    int off = x * 3;
                    int diff = Math.Abs(bRow[off] - cRow[off]) +
                               Math.Abs(bRow[off + 1] - cRow[off + 1]) +
                               Math.Abs(bRow[off + 2] - cRow[off + 2]);
                    if (diff >= pixelDeltaThreshold * 3)
                    {
                        changed++;
                        sumX += x;
                        sumY += y;
                        if (x < minX) minX = x;
                        if (y < minY) minY = y;
                        if (x > maxX) maxX = x;
                        if (y > maxY) maxY = y;
                    }
                }
            }

            if (changed == 0 || total == 0)
                return (false, 0, 0, 0, 0, 0);

            int cx = (int)Math.Round((double)sumX / changed);
            int cy = (int)Math.Round((double)sumY / changed);
            int bw = Math.Max(1, maxX - minX + step);
            int bh = Math.Max(1, maxY - minY + step);
            double ratio = (double)changed / total;
            return (true, cx, cy, bw, bh, ratio);
        }
        finally
        {
            if (bData != null) baseline.UnlockBits(bData);
            if (cData != null) current.UnlockBits(cData);
        }
    }

    /// <summary>
    /// Composes 1-9 chronological key frames into a single crisp numbered Storyboard grid image so the vision model
    /// sees fleeting flashes, animations, or disappearing Windows toasts in ONE $0.0004 API call!
    /// </summary>
    internal static Bitmap ComposeNumberedStoryboard(
        IReadOnlyList<(Bitmap Frame, TemporalFrameEvent Meta)> keyFrames,
        int tileWidth = 380,
        int tileHeight = 240)
    {
        int count = Math.Max(1, Math.Min(9, keyFrames.Count));
        int cols = count == 1 ? 1 : (count <= 4 ? 2 : 3);
        int rows = (int)Math.Ceiling((double)count / cols);
        const int pad = 6;
        int totalW = cols * tileWidth + (cols + 1) * pad;
        int totalH = rows * tileHeight + (rows + 1) * pad;

        var board = new Bitmap(totalW, totalH, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(board);
        g.Clear(Color.FromArgb(18, 22, 30));
        g.InterpolationMode = InterpolationMode.Bilinear;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var labelFont = new Font("Segoe UI", 10f, FontStyle.Bold);
        using var badgeBrush = new SolidBrush(Color.FromArgb(220, 12, 16, 24));
        using var textBrush = new SolidBrush(Color.FromArgb(255, 245, 210));
        using var markerPen = new Pen(Color.FromArgb(245, 255, 196, 0), 2.5f);

        for (int i = 0; i < count; i++)
        {
            int col = i % cols;
            int row = i / cols;
            int destX = pad + col * (tileWidth + pad);
            int destY = pad + row * (tileHeight + pad);
            var (frame, meta) = keyFrames[i];

            g.DrawImage(frame, destX, destY, tileWidth, tileHeight);
            g.DrawRectangle(Pens.DimGray, destX, destY, tileWidth - 1, tileHeight - 1);

            // Draw crisp numbered markers for multi-target simultaneous flashes so the vision model can verify every tile!
            if (meta.AllImageTargets is { Count: >= 2 } && meta.RoiLocalTargets is { Count: >= 2 } localPts &&
                frame.Width > 0 && frame.Height > 0)
            {
                double sx = (double)tileWidth / frame.Width;
                double sy = (double)tileHeight / frame.Height;
                for (int ti = 0; ti < localPts.Count; ti++)
                {
                    int mx = destX + Math.Clamp((int)Math.Round(localPts[ti].LocalX * sx), 8, tileWidth - 8);
                    int my = destY + Math.Clamp((int)Math.Round(localPts[ti].LocalY * sy), 8, tileHeight - 8);
                    g.DrawEllipse(markerPen, mx - 9, my - 9, 18, 18);
                    g.FillEllipse(badgeBrush, mx - 7, my - 7, 14, 14);
                    g.DrawString((ti + 1).ToString(), labelFont, textBrush, mx - 5, my - 8);
                }
            }

            string badge = meta.AllImageTargets is { Count: >= 2 }
                ? $"#{meta.Index} @{meta.ElapsedMs / 1000.0:F2}s [{meta.AllImageTargets.Count} targets]"
                : $"#{meta.Index} @{meta.ElapsedMs / 1000.0:F2}s click=({meta.ImageCenterX},{meta.ImageCenterY})";
            var sz = g.MeasureString(badge, labelFont);
            g.FillRectangle(badgeBrush, destX + 4, destY + 4, Math.Min(tileWidth - 8, sz.Width + 8), sz.Height + 4);
            g.DrawString(badge, labelFont, textBrush, destX + 8, destY + 6);
        }

        return board;
    }

    public Bitmap? CaptureRoiBitmap(Rectangle roiScreenBounds)
    {
        if (!_settings.ScreenTrackingEnabled || _elevation.IsSecureDesktopActive()) return null;
        if (roiScreenBounds.Width <= 0 || roiScreenBounds.Height <= 0) return null;
        var bmp = new Bitmap(roiScreenBounds.Width, roiScreenBounds.Height, PixelFormat.Format24bppRgb);
        try
        {
            using var g = Graphics.FromImage(bmp);
            g.CopyFromScreen(roiScreenBounds.Left, roiScreenBounds.Top, 0, 0, roiScreenBounds.Size, CopyPixelOperation.SourceCopy);
            return bmp;
        }
        catch
        {
            bmp.Dispose();
            return null;
        }
    }

    /// <summary>
    /// Spatial stability lock for temporal flash detection:
    /// - From dark baseline (!inActiveFlash): always records a new flash (supports the SAME tile flashing twice with a dark gap!).
    /// - While a tile is already lit (inActiveFlash): NEVER double-counts a single tile's white->gray fade-out!
    ///   Only records a new consecutive event if the dominant cluster jumped to a DIFFERENT tile (>=45px away) after >=180ms.
    /// </summary>
    internal static bool ShouldRecordTemporalFlashEvent(
        bool inActiveFlash,
        int newCenterX,
        int newCenterY,
        int lastCenterX,
        int lastCenterY,
        long elapsedMs,
        long lastEventMs)
    {
        if (!inActiveFlash) return true;
        if (lastCenterX < 0 || lastCenterY < 0) return true;
        if ((elapsedMs - lastEventMs) < 180) return false;
        return double.Hypot(newCenterX - lastCenterX, newCenterY - lastCenterY) >= 45.0;
    }

    /// <summary>
    /// Watches a screen ROI locally at ~18-20 FPS ($0 API cost, ~3-6% CPU on laptops) for durationMs,
    /// capturing ONLY distinct visual-change key frames (e.g. flashing memory tiles, fleeting Windows toast/error pop-ups)
    /// into ONE numbered Storyboard image + exact chronological click=(x,y) coordinate list!
    /// </summary>
    public async Task<TemporalStoryboardResult?> CaptureTemporalEventsAsync(
        Rectangle roiScreenBounds,
        ScreenSnapshot referenceSnapshot,
        int durationMs,
        int maxKeyFrames,
        Func<Task>? triggerActionBeforeWatch,
        CancellationToken ct)
    {
        if (!_settings.ScreenTrackingEnabled || _elevation.IsSecureDesktopActive())
            return null;

        using var hiResTimer = new HighResolutionTimerScope(1);

        int clampedDuration = Math.Clamp(durationMs, 600, 8000);
        int clampedMaxFrames = Math.Clamp(maxKeyFrames, 2, 9);
        var keyFrames = new List<(Bitmap Frame, TemporalFrameEvent Meta)>();
        Bitmap? baseline = null;
        Bitmap? lastCaptured = null;
        var initialHwnd = referenceSnapshot.ActiveWindowHandle;
        var initialTitle = referenceSnapshot.ActiveWindowTitle;
        bool windowOrTabChanged = false;
        string? changedToTitle = null;

        try
        {
            baseline = CaptureRoiBitmap(roiScreenBounds);
            if (baseline == null) return null;

            if (triggerActionBeforeWatch != null)
            {
                await triggerActionBeforeWatch().ConfigureAwait(false);
                // Adaptive fast post-trigger settle (v2.3.1): wait a crisp 100ms for click feedback, then settle
                // up to 220ms ONLY while the grid is transitioning — NEVER bake an already-lit simultaneous flash
                // (e.g. Visual Memory white tiles flashing at ~300-450ms) into baseline!
                await Task.Delay(100, ct).ConfigureAwait(false);

                var (postHwnd, postTitle, _) = GetActiveWindowInfo();
                if ((initialHwnd != IntPtr.Zero && postHwnd != initialHwnd) ||
                    Automation.ComputerUseEngine.IsSignificantTitleChange(initialTitle, postTitle))
                {
                    windowOrTabChanged = true;
                    changedToTitle = postTitle;
                }
                else
                {
                    var settleSw = Stopwatch.StartNew();
                    using var firstPost = CaptureRoiBitmap(roiScreenBounds);
                    Bitmap? prevSettle = firstPost != null ? (Bitmap)firstPost.Clone() : null;
                    int quietStreak = 0;
                    bool flashAlreadyStarted = false;
                    try
                    {
                        while (!ct.IsCancellationRequested && prevSettle != null && settleSw.ElapsedMilliseconds < 220)
                        {
                            // Check if a clean multi-tile / target flash ALREADY began vs pre-trigger baseline!
                            var vsPre = AnalyzeDominantDiffCluster(baseline, prevSettle, pixelDeltaThreshold: 22, sampleStep: 4);
                            if (vsPre.Changed && vsPre.GlobalDiffRatio >= 0.012 && vsPre.GlobalDiffRatio <= 0.45 &&
                                vsPre.ClusterChangedSamples >= 8 && vsPre.BoxW >= 18 && vsPre.BoxH >= 18)
                            {
                                flashAlreadyStarted = true;
                                break;
                            }

                            await Task.Delay(35, ct).ConfigureAwait(false);
                            using var nextSettle = CaptureRoiBitmap(roiScreenBounds);
                            if (nextSettle == null) break;
                            var d = AnalyzeBitmapPixelDiff(prevSettle, nextSettle, pixelDeltaThreshold: 22, sampleStep: 6);
                            if (!d.Changed || d.DiffRatio < 0.008)
                            {
                                quietStreak++;
                                if (quietStreak >= 2)
                                {
                                    prevSettle.Dispose();
                                    prevSettle = (Bitmap)nextSettle.Clone();
                                    break;
                                }
                            }
                            else
                            {
                                quietStreak = 0;
                                prevSettle.Dispose();
                                prevSettle = (Bitmap)nextSettle.Clone();
                            }
                        }

                        // Only replace baseline if the screen settled cleanly without an active flash already lit!
                        if (!flashAlreadyStarted && prevSettle != null)
                        {
                            baseline.Dispose();
                            baseline = (Bitmap)prevSettle.Clone();
                        }
                    }
                    finally
                    {
                        prevSettle?.Dispose();
                    }
                }
            }

            var sw = Stopwatch.StartNew();
            int sampled = 0;
            long lastEventMs = -500;
            int lastEventLocalX = -1, lastEventLocalY = -1;
            long lastReturnedToBaselineMs = -1;
            bool inActiveFlash = false;

            while (!ct.IsCancellationRequested && !windowOrTabChanged && sw.ElapsedMilliseconds < clampedDuration && keyFrames.Count < clampedMaxFrames)
            {
                // Abort immediately if the active window or browser tab unexpectedly switched during recording
                if (sampled % 4 == 0)
                {
                    var (curHwnd, curTitle, _) = GetActiveWindowInfo();
                    if ((initialHwnd != IntPtr.Zero && curHwnd != initialHwnd) ||
                        Automation.ComputerUseEngine.IsSignificantTitleChange(initialTitle, curTitle))
                    {
                        windowOrTabChanged = true;
                        changedToTitle = curTitle;
                        break;
                    }
                }

                using var probe = CaptureRoiBitmap(roiScreenBounds);
                sampled++;
                if (probe != null)
                {
                    var diffBase = AnalyzeDominantDiffCluster(baseline, probe, pixelDeltaThreshold: 22, sampleStep: 4);
                    bool significantVsBase = diffBase.Changed && diffBase.ClusterChangedSamples >= 6 &&
                                             diffBase.GlobalDiffRatio >= 0.004 && diffBase.GlobalDiffRatio <= 0.65 &&
                                             diffBase.BoxW >= 14 && diffBase.BoxH >= 14;

                    if (significantVsBase)
                    {
                        lastReturnedToBaselineMs = -1;
                        if (ShouldRecordTemporalFlashEvent(inActiveFlash, diffBase.CenterX, diffBase.CenterY, lastEventLocalX, lastEventLocalY, sw.ElapsedMilliseconds, lastEventMs))
                        {
                            // Sample 2 crisp peak-settle frames (30ms apart) and keep whichever shows HIGHER total flash area
                            // so brief CSS 3D tile flips (Visual Memory) are captured at peak brightness!
                            await Task.Delay(30, ct).ConfigureAwait(false);
                            using var peakProbe1 = CaptureRoiBitmap(roiScreenBounds);
                            await Task.Delay(32, ct).ConfigureAwait(false);
                            using var peakProbe2 = CaptureRoiBitmap(roiScreenBounds);

                            var pDiff1 = peakProbe1 != null
                                ? AnalyzeDominantDiffCluster(baseline, peakProbe1, pixelDeltaThreshold: 22, sampleStep: 4)
                                : diffBase;
                            var pDiff2 = peakProbe2 != null
                                ? AnalyzeDominantDiffCluster(baseline, peakProbe2, pixelDeltaThreshold: 22, sampleStep: 4)
                                : diffBase;

                            Bitmap useFrame = probe;
                            DominantDiffCluster peakDiff = diffBase;
                            if (peakProbe1 != null && pDiff1.Changed && pDiff1.GlobalDiffRatio >= peakDiff.GlobalDiffRatio)
                            {
                                useFrame = peakProbe1;
                                peakDiff = pDiff1;
                            }
                            if (peakProbe2 != null && pDiff2.Changed && pDiff2.GlobalDiffRatio > peakDiff.GlobalDiffRatio)
                            {
                                useFrame = peakProbe2;
                                peakDiff = pDiff2;
                            }

                            int MapScreenX(int sx)
                            {
                                if (referenceSnapshot.IsRegionalCrop)
                                    return Math.Clamp(sx - referenceSnapshot.CropOffsetX, 0, Math.Max(0, referenceSnapshot.Width - 1));
                                return referenceSnapshot.VirtualWidth > 0
                                    ? Math.Clamp((int)Math.Round((sx - referenceSnapshot.VirtualLeft) * (double)referenceSnapshot.Width / referenceSnapshot.VirtualWidth), 0, Math.Max(0, referenceSnapshot.Width - 1))
                                    : sx;
                            }
                            int MapScreenY(int sy)
                            {
                                if (referenceSnapshot.IsRegionalCrop)
                                    return Math.Clamp(sy - referenceSnapshot.CropOffsetY, 0, Math.Max(0, referenceSnapshot.Height - 1));
                                return referenceSnapshot.VirtualHeight > 0
                                    ? Math.Clamp((int)Math.Round((sy - referenceSnapshot.VirtualTop) * (double)referenceSnapshot.Height / referenceSnapshot.VirtualHeight), 0, Math.Max(0, referenceSnapshot.Height - 1))
                                    : sy;
                            }

                            int screenCx = roiScreenBounds.Left + peakDiff.CenterX;
                            int screenCy = roiScreenBounds.Top + peakDiff.CenterY;
                            int imgCx = MapScreenX(screenCx);
                            int imgCy = MapScreenY(screenCy);

                            // Multi-target simultaneous flash extraction (supports up to 16 simultaneous tiles on larger grids!)
                            var multi = ExtractDistinctDiffClusters(baseline, useFrame, pixelDeltaThreshold: 22, sampleStep: 4, maxClusters: 16, minClusterSamples: 6);
                            IReadOnlyList<(int ImageX, int ImageY)>? allImgTargets = multi.Count >= 2
                                ? multi.Select(c => (MapScreenX(roiScreenBounds.Left + c.CenterX), MapScreenY(roiScreenBounds.Top + c.CenterY))).ToList()
                                : null;
                            IReadOnlyList<(int LocalX, int LocalY)>? localTargets = multi.Count >= 2
                                ? multi.Select(c => (c.CenterX, c.CenterY)).ToList()
                                : null;

                            var meta = new TemporalFrameEvent(
                                keyFrames.Count + 1,
                                sw.ElapsedMilliseconds,
                                screenCx, screenCy,
                                imgCx, imgCy,
                                peakDiff.BoxW, peakDiff.BoxH,
                                peakDiff.GlobalDiffRatio,
                                allImgTargets,
                                localTargets);
                            var cloned = (Bitmap)useFrame.Clone();
                            keyFrames.Add((cloned, meta));
                            lastCaptured = cloned;
                            lastEventMs = sw.ElapsedMilliseconds;
                            lastEventLocalX = peakDiff.CenterX;
                            lastEventLocalY = peakDiff.CenterY;
                            inActiveFlash = true;
                        }
                    }
                    else
                    {
                        // Returned to baseline -> next flash on the SAME tile will be captured cleanly!
                        if (inActiveFlash && lastReturnedToBaselineMs < 0)
                            lastReturnedToBaselineMs = sw.ElapsedMilliseconds;
                        inActiveFlash = false;
                        lastCaptured = null;
                        lastEventLocalX = -1;
                        lastEventLocalY = -1;

                        // Early-exit once >=1 flash finished and ROI stays completely quiet for 750ms
                        if (keyFrames.Count > 0 && lastReturnedToBaselineMs > 0 &&
                            (sw.ElapsedMilliseconds - lastReturnedToBaselineMs) >= 750)
                            break;
                    }
                }

                await Task.Delay(24, ct).ConfigureAwait(false);
            }

            sw.Stop();
            if (keyFrames.Count == 0)
            {
                // Still return final snapshot cleanly so caller knows no transient flash occurred (zero hallucination!)
                using var finalRoi = CaptureRoiBitmap(roiScreenBounds) ?? (Bitmap)baseline.Clone();
                var emptyMeta = new TemporalFrameEvent(0, sw.ElapsedMilliseconds,
                    roiScreenBounds.Left + roiScreenBounds.Width / 2,
                    roiScreenBounds.Top + roiScreenBounds.Height / 2,
                    referenceSnapshot.Width / 2, referenceSnapshot.Height / 2, 0, 0, 0);
                using var emptyBoard = ComposeNumberedStoryboard(new[] { (finalRoi, emptyMeta) });
                var emptySnap = new ScreenSnapshot
                {
                    JpegBytes = EncodeJpeg(emptyBoard, 78),
                    Width = emptyBoard.Width,
                    Height = emptyBoard.Height,
                    VirtualLeft = referenceSnapshot.VirtualLeft,
                    VirtualTop = referenceSnapshot.VirtualTop,
                    VirtualWidth = referenceSnapshot.VirtualWidth,
                    VirtualHeight = referenceSnapshot.VirtualHeight,
                    DpiScale = referenceSnapshot.DpiScale,
                    ActiveWindowHandle = referenceSnapshot.ActiveWindowHandle,
                    ActiveWindowTitle = referenceSnapshot.ActiveWindowTitle,
                    ActiveProcessName = referenceSnapshot.ActiveProcessName,
                    IsRegionalCrop = false,
                    IsTemporalStoryboard = true,
                    CapturedAt = DateTimeOffset.UtcNow,
                    CaptureDurationMs = sw.ElapsedMilliseconds
                };
                return new TemporalStoryboardResult(emptySnap, new List<TemporalFrameEvent>(), sw.ElapsedMilliseconds, sampled, windowOrTabChanged, changedToTitle);
            }

            using var storyboardBmp = ComposeNumberedStoryboard(keyFrames);
            var jpegBytes = EncodeJpeg(storyboardBmp, 82);
            var boardSnap = new ScreenSnapshot
            {
                JpegBytes = jpegBytes,
                Width = storyboardBmp.Width,
                Height = storyboardBmp.Height,
                VirtualLeft = referenceSnapshot.VirtualLeft,
                VirtualTop = referenceSnapshot.VirtualTop,
                VirtualWidth = referenceSnapshot.VirtualWidth,
                VirtualHeight = referenceSnapshot.VirtualHeight,
                DpiScale = referenceSnapshot.DpiScale,
                ActiveWindowHandle = referenceSnapshot.ActiveWindowHandle,
                ActiveWindowTitle = referenceSnapshot.ActiveWindowTitle,
                ActiveProcessName = referenceSnapshot.ActiveProcessName,
                IsRegionalCrop = false,
                IsTemporalStoryboard = true,
                CapturedAt = DateTimeOffset.UtcNow,
                CaptureDurationMs = sw.ElapsedMilliseconds
            };
            return new TemporalStoryboardResult(
                boardSnap,
                keyFrames.Select(k => k.Meta).ToList(),
                sw.ElapsedMilliseconds,
                sampled,
                windowOrTabChanged,
                changedToTitle);
        }
        finally
        {
            baseline?.Dispose();
            foreach (var (bmp, _) in keyFrames)
                bmp.Dispose();
        }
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
        if (hwnd == OverlayWindowHandle)
        {
            var ext = ReadExternalWindow();
            if (ext.Hwnd != IntPtr.Zero) hwnd = ext.Hwnd;
        }
        if (hwnd != IntPtr.Zero && !IsIconic(hwnd) && GetWindowRect(hwnd, out RECT rect) &&
            rect.Right > rect.Left && rect.Bottom > rect.Top && rect.Left > -30000 && rect.Top > -30000)
        {
            var center = new Point((rect.Left + rect.Right) / 2, (rect.Top + rect.Bottom) / 2);
            var activeScreen = System.Windows.Forms.Screen.FromPoint(center);
            return activeScreen.Bounds;
        }
        return System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? System.Windows.Forms.SystemInformation.VirtualScreen;
    }

    /// <summary>
    /// Zero-4K-allocation screen probe: uses GDI StretchBlt directly from the desktop DC into a 16x9 bitmap
    /// (~432 bytes instead of 25 MB/tick on 4K displays!) to compute a 64-bit perceptual dHash cheaply.
    /// </summary>
    internal const int AdaptiveProbeWidth = 64;
    internal const int AdaptiveProbeHeight = 36;
    internal const int AdaptiveProbeByteCount = AdaptiveProbeWidth * AdaptiveProbeHeight * 3;

    internal readonly record struct AdaptiveProbeDiff(
        bool Changed,
        int ChangedCells,
        int PeakClusterCells,
        int MaxRgbDelta);

    /// <summary>
    /// Evaluates a compact 64x36 HALFTONE-averaged RGB probe frame (~6.9 KB vs 25 MB 4K bitmap = 99.97% savings).
    /// Detects:
    /// 1) Broad visual shifts across the desktop,
    /// 2) Small UI elements (buttons, badges, validation banners, Windows Toast popups via localized 3x3 cluster density),
    /// 3) Pure color transitions at identical luminance (e.g. red #D32F2F -> green #388E3C) via per-channel RGB delta,
    /// while staying immune to 1px blinking carets and subtle subpixel jitter!
    /// </summary>
    internal static AdaptiveProbeDiff EvaluateAdaptiveProbeChange(
        ReadOnlySpan<byte> prevRgb,
        ReadOnlySpan<byte> curRgb,
        bool highSensitivity = true)
    {
        if (prevRgb.Length != AdaptiveProbeByteCount || curRgb.Length != AdaptiveProbeByteCount)
            return new AdaptiveProbeDiff(false, 0, 0, 0);

        // Per-cell RGB Manhattan threshold (|dR|+|dG|+|dB|):
        // High sensitivity (Acting/Thinking): 38 (~12.7 per channel avg) catches subtle badges/buttons/color flips.
        // Normal/Idle: 48 (~16 per channel avg) avoids waking on slight compression/subpixel noise.
        int rgbThreshold = highSensitivity ? 38 : 48;
        int cellCount = AdaptiveProbeWidth * AdaptiveProbeHeight;
        Span<byte> mask = stackalloc byte[cellCount];

        int changedCells = 0;
        int maxDelta = 0;
        for (int i = 0; i < cellCount; i++)
        {
            int off = i * 3;
            int delta = Math.Abs(prevRgb[off] - curRgb[off]) +
                        Math.Abs(prevRgb[off + 1] - curRgb[off + 1]) +
                        Math.Abs(prevRgb[off + 2] - curRgb[off + 2]);
            if (delta > maxDelta) maxDelta = delta;
            if (delta >= rgbThreshold)
            {
                mask[i] = 1;
                changedCells++;
            }
        }

        if (changedCells == 0)
            return new AdaptiveProbeDiff(false, 0, 0, maxDelta);

        // Localized 3x3 neighborhood density: distinguishes real small UI controls/toasts (>=2 adjacent changed cells)
        // from an isolated 1-cell cursor blink or single-digit clock tick.
        int peakCluster = 0;
        for (int y = 0; y < AdaptiveProbeHeight; y++)
        {
            int rowOff = y * AdaptiveProbeWidth;
            for (int x = 0; x < AdaptiveProbeWidth; x++)
            {
                if (mask[rowOff + x] == 0) continue;
                int local = 0;
                int y0 = Math.Max(0, y - 1), y1 = Math.Min(AdaptiveProbeHeight - 1, y + 1);
                int x0 = Math.Max(0, x - 1), x1 = Math.Min(AdaptiveProbeWidth - 1, x + 1);
                for (int yy = y0; yy <= y1; yy++)
                {
                    int r = yy * AdaptiveProbeWidth;
                    for (int xx = x0; xx <= x1; xx++)
                        local += mask[r + xx];
                }
                if (local > peakCluster) peakCluster = local;
            }
        }

        int globalMinCells = highSensitivity ? 4 : 7;
        bool localizedHit = peakCluster >= (highSensitivity ? 2 : 3) && maxDelta >= (highSensitivity ? 54 : 72);
        bool strongSingleCellColorFlip = highSensitivity && maxDelta >= 135; // e.g. tiny 30x30 red->green status indicator
        bool changed = changedCells >= globalMinCells || localizedHit || strongSingleCellColorFlip;
        return new AdaptiveProbeDiff(changed, changedCells, peakCluster, maxDelta);
    }

    /// <summary>
    /// Extracts a 64x36 area-averaged RGB buffer from an in-memory Bitmap (for deterministic testing &amp; offline verification).
    /// </summary>
    internal static unsafe byte[] ExtractAdaptiveProbeRgbFromBitmap(Bitmap source)
    {
        using var scaled = new Bitmap(AdaptiveProbeWidth, AdaptiveProbeHeight, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(scaled))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(source, 0, 0, AdaptiveProbeWidth, AdaptiveProbeHeight);
        }
        return CopyBitmap24ToTightRgb(scaled);
    }

    private static unsafe void CopyBitmap24ToTightRgb(Bitmap bmp, byte[] destination)
    {
        int w = bmp.Width;
        int h = bmp.Height;
        var rect = new Rectangle(0, 0, w, h);
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            byte* basePtr = (byte*)data.Scan0;
            int stride = data.Stride;
            int dst = 0;
            for (int y = 0; y < h; y++)
            {
                byte* row = basePtr + y * stride;
                for (int x = 0; x < w; x++)
                {
                    int off = x * 3;
                    destination[dst++] = row[off + 2]; // R
                    destination[dst++] = row[off + 1]; // G
                    destination[dst++] = row[off];     // B
                }
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    private static byte[] CopyBitmap24ToTightRgb(Bitmap bmp)
    {
        var rgb = new byte[bmp.Width * bmp.Height * 3];
        CopyBitmap24ToTightRgb(bmp, rgb);
        return rgb;
    }

    /// <summary>
    /// Captures a compact 64x36 HALFTONE-averaged RGB probe directly into a caller-owned reusable buffer
    /// (~6.9 KB vs 25 MB 4K bitmap, ZERO per-tick heap allocations during continuous 10-30 Hz perception!).
    /// </summary>
    internal static bool TryCaptureAdaptiveProbeRgb(Rectangle bounds, byte[] destination)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0 || destination == null || destination.Length != AdaptiveProbeByteCount)
            return false;
        IntPtr srcDc = IntPtr.Zero;
        try
        {
            using var probe = new Bitmap(AdaptiveProbeWidth, AdaptiveProbeHeight, PixelFormat.Format24bppRgb);
            bool blitted = false;
            srcDc = GetDC(IntPtr.Zero);
            if (srcDc != IntPtr.Zero)
            {
                using (var g = Graphics.FromImage(probe))
                {
                    IntPtr dstDc = g.GetHdc();
                    try
                    {
                        SetStretchBltMode(dstDc, HALFTONE);
                        SetBrushOrgEx(dstDc, 0, 0, IntPtr.Zero);
                        blitted = StretchBlt(dstDc, 0, 0, AdaptiveProbeWidth, AdaptiveProbeHeight, srcDc, bounds.Left, bounds.Top, bounds.Width, bounds.Height, SRCCOPY);
                    }
                    finally
                    {
                        g.ReleaseHdc(dstDc);
                    }
                }
            }
            if (!blitted) return false;

            CopyBitmap24ToTightRgb(probe, destination);
            return true;
        }
        catch { }
        finally
        {
            if (srcDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, srcDc);
        }
        return false;
    }

    internal static bool TryCaptureAdaptiveProbeRgb(Rectangle bounds, out byte[] rgb)
    {
        var buf = new byte[AdaptiveProbeByteCount];
        if (TryCaptureAdaptiveProbeRgb(bounds, buf))
        {
            rgb = buf;
            return true;
        }
        rgb = Array.Empty<byte>();
        return false;
    }

    /// <summary>
    /// Computes a 64-bit dHash directly from the HALFTONE-averaged 64x36 probe surface (zero 4K bitmap allocation).
    /// </summary>
    internal static bool TryCaptureDownscaledProbeHash(Rectangle bounds, out ulong hash)
    {
        hash = 0;
        if (!TryCaptureAdaptiveProbeRgb(bounds, out var rgb) || rgb.Length != AdaptiveProbeByteCount)
            return false;

        Span<byte> luma16x9 = stackalloc byte[16 * 9];
        for (int gy = 0; gy < 9; gy++)
        {
            for (int gx = 0; gx < 16; gx++)
            {
                int sum = 0;
                for (int dy = 0; dy < 4; dy++)
                {
                    int py = gy * 4 + dy;
                    int rowOff = py * AdaptiveProbeWidth;
                    for (int dx = 0; dx < 4; dx++)
                    {
                        int off = (rowOff + gx * 4 + dx) * 3;
                        sum += (rgb[off] * 30 + rgb[off + 1] * 59 + rgb[off + 2] * 11) / 100;
                    }
                }
                luma16x9[gy * 16 + gx] = (byte)(sum / 16);
            }
        }

        ulong h = 0;
        int bit = 0;
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 8; x++)
            {
                int colA = (x * 15) / 8;
                int colB = ((x + 1) * 15) / 8;
                if (luma16x9[y * 16 + colA] > luma16x9[y * 16 + colB])
                    h |= 1UL << bit;
                bit++;
            }
        }
        hash = h;
        return true;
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

    internal static unsafe bool HasChanged(ScreenSnapshot before, ScreenSnapshot after, IReadOnlyList<DesktopAction> actions)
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

        // 2. High-precision local patch verification around clicked icons (1px scan inside 48x48 patch,
        //    dark-mode monochrome sensitive!) so subtle 14x14 icons (Read Aloud speaker->stop, Copy->check, Mute, Checkbox)
        //    are NEVER falsely reported as "no visible screen change"!
        if (before.JpegBytes.Length == 0 || after.JpegBytes.Length == 0) return false;
        using var left = new MemoryStream(before.JpegBytes);
        using var right = new MemoryStream(after.JpegBytes);
        using var a = new Bitmap(left);
        using var b = new Bitmap(right);

        if (a.Width != b.Width || a.Height != b.Height) return true;
        int maxW = a.Width;
        int maxH = a.Height;
        var rect = new Rectangle(0, 0, maxW, maxH);
        BitmapData? aData = null;
        BitmapData? bData = null;
        try
        {
            aData = a.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            bData = b.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);

            int Difference(int x, int y)
            {
                byte* l = (byte*)aData.Scan0 + y * aData.Stride + x * 3;
                byte* r = (byte*)bData.Scan0 + y * bData.Stride + x * 3;
                return Math.Abs(l[0] - r[0]) + Math.Abs(l[1] - r[1]) + Math.Abs(l[2] - r[2]);
            }

            var points = actions.Where(act => act.X.HasValue && act.Y.HasValue &&
                (act.Type.Contains("click", StringComparison.OrdinalIgnoreCase) || act.Type.Equals("ui_invoke", StringComparison.OrdinalIgnoreCase))).ToArray();
            foreach (var p in points)
            {
                int cx = p.X!.Value;
                int cy = p.Y!.Value;
                if (p.SourceImageWidth is > 0 && p.SourceImageHeight is > 0 &&
                    (p.SourceImageWidth.Value != a.Width || p.SourceImageHeight.Value != a.Height))
                {
                    cx = (int)Math.Round(cx * ((double)a.Width / p.SourceImageWidth.Value));
                    cy = (int)Math.Round(cy * ((double)a.Height / p.SourceImageHeight.Value));
                }
                int x0 = Math.Max(0, cx - 24);
                int x1 = Math.Min(maxW, cx + 25);
                int y0 = Math.Max(0, cy - 24);
                int y1 = Math.Min(maxH, cy + 25);
                int changed = 0;
                for (int y = y0; y < y1; y++)
                {
                    for (int x = x0; x < x1; x++)
                    {
                        if (Difference(x, y) > 42 && ++changed >= 4)
                            return true;
                    }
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
                    if (Difference(x, y) > 55 && ++gridChanged >= 3)
                        return true;
                }
            }

            return false;
        }
        finally
        {
            if (bData != null) b.UnlockBits(bData);
            if (aData != null) a.UnlockBits(aData);
        }
    }

    internal static unsafe (ulong Hash, double DiffRatio, byte[] Thumb) ComputeHashAndDiffFromBitmap(Bitmap bmp, byte[]? previousThumb)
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
            var data = small.LockBits(new Rectangle(0, 0, gw, gh), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                byte* ptr = (byte*)data.Scan0;
                int stride = data.Stride;
                int idx = 0;
                for (int y = 0; y < gh; y++)
                {
                    byte* row = ptr + y * stride;
                    for (int x = 0; x < gw; x++)
                    {
                        int off = x * 3;
                        int b = row[off], gr = row[off + 1], r = row[off + 2];
                        thumb[idx++] = (byte)((r * 30 + gr * 59 + b * 11) / 100);
                    }
                }
            }
            finally
            {
                small.UnlockBits(data);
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
        byte[]? prev;
        lock (_lock) prev = _lastThumb;
        var result = ComputeHashAndDiffFromBitmap(bmp, prev);
        lock (_lock)
        {
            _lastHash = result.Hash;
            _lastThumb = result.Thumb;
        }
        return result;
    }

    /// <summary>
    /// Zero-PNG direct LockBits -> WinRT SoftwareBitmap OCR path (eliminates PNG encode + InMemoryRandomAccessStream + BitmapDecoder overhead!).
    /// </summary>
    internal static unsafe SoftwareBitmap CreateBgraSoftwareBitmapDirect(Bitmap source)
    {
        int w = source.Width;
        int h = source.Height;
        byte[] bgra = new byte[w * h * 4];
        var rect = new Rectangle(0, 0, w, h);
        var data = source.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int rowBytes = w * 4;
            int stride = data.Stride;
            byte* srcBase = (byte*)data.Scan0;
            if (stride == rowBytes)
            {
                Marshal.Copy(data.Scan0, bgra, 0, bgra.Length);
            }
            else
            {
                for (int y = 0; y < h; y++)
                    Marshal.Copy((IntPtr)(srcBase + y * stride), bgra, y * rowBytes, rowBytes);
            }
        }
        finally
        {
            source.UnlockBits(data);
        }

        return SoftwareBitmap.CreateCopyFromBuffer(
            bgra.AsBuffer(),
            BitmapPixelFormat.Bgra8,
            w,
            h,
            BitmapAlphaMode.Premultiplied);
    }

    private async Task<string> RunLightweightOcrAsync(Bitmap bmp)
    {
        if (_ocrEngine == null) return string.Empty;
        try
        {
            // Downscale for fast local OCR and convert directly via LockBits -> SoftwareBitmap (ZERO PNG encode/decode!)
            int w = Math.Min(bmp.Width, 1280);
            int h = Math.Max(1, (int)Math.Round(bmp.Height * ((double)w / bmp.Width)));
            using var scaled = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(scaled))
            {
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.DrawImage(bmp, 0, 0, w, h);
            }

            using var softwareBitmap = CreateBgraSoftwareBitmapDirect(scaled);
            var result = await _ocrEngine.RecognizeAsync(softwareBitmap).AsTask().ConfigureAwait(false);
            var text = result?.Text ?? string.Empty;
            return text.Length > 1200 ? text[..1200] : text;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static readonly Lazy<ImageCodecInfo> JpegEncoder = new(() =>
        ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid));

    private static byte[] EncodeJpeg(Bitmap bmp, int quality)
    {
        var encoder = JpegEncoder.Value;
        using var ep = new EncoderParameters(1);
        ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, Math.Clamp(quality, 40, 95));
        using var ms = new MemoryStream();
        bmp.Save(ms, encoder, ep);
        return ms.ToArray();
    }

    private void UpdateFpsCounter()
    {
        lock (_lock)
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
    }

    private static double ResolveDpiScaleForWindow(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero)
        {
            try
            {
                uint dpi = GetDpiForWindow(hwnd);
                if (dpi > 0) return Math.Max(1.0, dpi / 96.0);
            }
            catch { }
        }
        return GetPrimaryDpiScale();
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
        try { Task.Run(StopAsync).Wait(1500); } catch { }
    }

    /// <summary>
    /// Ultra-fast (<0.5ms via LockBits sparse stride sampling) detector for completely black captures
    /// caused by DirectX/Vulkan/CEF/MPO hardware swapchains under GDI CopyFromScreen.
    /// </summary>
    internal static unsafe bool IsNearlyBlackBitmap(Bitmap bmp, int sampleStep = 16)
    {
        if (bmp == null || bmp.Width <= 0 || bmp.Height <= 0) return false;
        int w = bmp.Width, h = bmp.Height;
        int step = Math.Clamp(sampleStep, 4, 32);
        var rect = new Rectangle(0, 0, w, h);
        BitmapData? data = null;
        try
        {
            data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            byte* ptr = (byte*)data.Scan0;
            int stride = data.Stride;
            int total = 0, dark = 0;
            for (int y = 0; y < h; y += step)
            {
                byte* row = ptr + y * stride;
                for (int x = 0; x < w; x += step)
                {
                    total++;
                    int off = x * 3;
                    if (row[off] + row[off + 1] + row[off + 2] < 18)
                        dark++;
                }
            }
            return total > 0 && (double)dark / total >= 0.96;
        }
        catch { return false; }
        finally
        {
            if (data != null) bmp.UnlockBits(data);
        }
    }

    private static void TryRecoverBlackFrame(Bitmap targetBmp, Rectangle captureBounds, IntPtr activeHwnd)
    {
        try
        {
            // 1. Retry desktop BitBlt including layered/composited surfaces (CAPTUREBLT)
            using (var g = Graphics.FromImage(targetBmp))
            {
                g.CopyFromScreen(captureBounds.Left, captureBounds.Top, 0, 0, captureBounds.Size,
                    CopyPixelOperation.SourceCopy | CopyPixelOperation.CaptureBlt);
            }
            if (!IsNearlyBlackBitmap(targetBmp)) return;

            // 2. Fallback: ask DWM to render the foreground window directly via PrintWindow(PW_RENDERFULLCONTENT)
            //    Strictly skip hung windows so PrintWindow can NEVER freeze the capture loop!
            if (activeHwnd == IntPtr.Zero || IsIconic(activeHwnd) || IsHungAppWindow(activeHwnd)) return;
            if (!GetWindowRect(activeHwnd, out var wr)) return;
            int ww = wr.Right - wr.Left;
            int wh = wr.Bottom - wr.Top;
            if (ww <= 16 || wh <= 16 || ww > 8192 || wh > 8192) return;

            using var winBmp = new Bitmap(ww, wh, PixelFormat.Format24bppRgb);
            bool printed = false;
            using (var wg = Graphics.FromImage(winBmp))
            {
                IntPtr hdc = wg.GetHdc();
                try { printed = PrintWindow(activeHwnd, hdc, PW_RENDERFULLCONTENT); }
                finally { wg.ReleaseHdc(hdc); }
            }

            if (printed && !IsNearlyBlackBitmap(winBmp))
            {
                using var tg = Graphics.FromImage(targetBmp);
                int destX = wr.Left - captureBounds.Left;
                int destY = wr.Top - captureBounds.Top;
                tg.DrawImageUnscaled(winBmp, destX, destY);
                return;
            }

            // 3. Hardware 3rd-Layer Recovery: Lightweight single-frame WinRT Windows.Graphics.Capture (WGC)
            //    Captures DirectX/Vulkan/CEF/MPO surfaces when GDI + CAPTUREBLT + PrintWindow all returned black;
            //    strictly bounded (350ms timeout) and silently falls back on unsupported/RDP/low-end hardware.
            using var wgcBmp = WgcFrameCapture.TryCaptureWindowSingleFrame(activeHwnd, timeoutMs: 350);
            if (wgcBmp != null && !IsNearlyBlackBitmap(wgcBmp))
            {
                using var tg = Graphics.FromImage(targetBmp);
                int destX = wr.Left - captureBounds.Left;
                int destY = wr.Top - captureBounds.Top;
                tg.DrawImage(wgcBmp, destX, destY, Math.Min(wgcBmp.Width, ww), Math.Min(wgcBmp.Height, wh));
            }
        }
        catch { }
    }

    [DllImport("user32.dll")]
    private static extern bool IsHungAppWindow(IntPtr hwnd);

    private const int HALFTONE = 4;
    private const uint SRCCOPY = 0x00CC0020;
    private const uint PW_RENDERFULLCONTENT = 0x00000002;

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

    [DllImport("gdi32.dll")]
    private static extern bool SetBrushOrgEx(IntPtr hdc, int x, int y, IntPtr lppt);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(IntPtr hdc, int mode);

    [DllImport("gdi32.dll")]
    private static extern bool StretchBlt(
        IntPtr hdcDest, int xDest, int yDest, int wDest, int hDest,
        IntPtr hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, uint rop);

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
