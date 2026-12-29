using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using CBDesktopAgent.Core.Vision;
using Color = System.Windows.Media.Color;

namespace CBDesktopAgent.App.Views;

/// <summary>
/// Ultra-lightweight, click-through, focus-free visual click ripple shown at the exact screen pixel
/// where the agent clicks. Excluded from screen capture (WDA_EXCLUDEFROMCAPTURE) so AI vision never sees it.
/// </summary>
public sealed class ClickRippleWindow : Window
{
    private static readonly SolidColorBrush LeftStrokeBrush = CreateFrozenBrush(Color.FromRgb(0, 212, 255));
    private static readonly SolidColorBrush LeftFillBrush = CreateFrozenBrush(Color.FromArgb(44, 0, 212, 255));
    private static readonly SolidColorBrush RightStrokeBrush = CreateFrozenBrush(Color.FromRgb(245, 158, 11));
    private static readonly SolidColorBrush RightFillBrush = CreateFrozenBrush(Color.FromArgb(44, 245, 158, 11));

    private static SolidColorBrush CreateFrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private readonly Ellipse _ring;
    private readonly ScaleTransform _scale;
    private int _pulseSeq;

    public ClickRippleWindow()
    {
        Width = 48;
        Height = 48;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        IsHitTestVisible = false;
        Focusable = false;

        _scale = new ScaleTransform(0.35, 0.35);

        _ring = new Ellipse
        {
            Width = 38,
            Height = 38,
            Stroke = LeftStrokeBrush,
            StrokeThickness = 2.6,
            Fill = LeftFillBrush,
            RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
            RenderTransform = _scale
        };

        var canvas = new Grid { Width = 48, Height = 48 };
        canvas.Children.Add(_ring);
        Content = canvas;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            ScreenCaptureEngine.ExcludeWindowFromCapture(hwnd, true);
            int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
        };
    }

    public void PulseAtPhysicalScreenPoint(int physicalX, int physicalY, bool isRightClick = false)
    {
        try
        {
            int seq = ++_pulseSeq;
            var hwnd = new WindowInteropHelper(this).EnsureHandle();
            _ring.Stroke = isRightClick ? RightStrokeBrush : LeftStrokeBrush;
            _ring.Fill = isRightClick ? RightFillBrush : LeftFillBrush;

            int halfW = 24, halfH = 24;
            if (GetWindowRect(hwnd, out var rect) && rect.Right > rect.Left && rect.Bottom > rect.Top)
            {
                halfW = (rect.Right - rect.Left) / 2;
                halfH = (rect.Bottom - rect.Top) / 2;
            }

            if (!IsVisible) Show();
            SetWindowPos(hwnd, HWND_TOPMOST, physicalX - halfW, physicalY - halfH, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);

            var dur = TimeSpan.FromMilliseconds(240);
            var scaleAnim = new DoubleAnimation(0.32, 1.18, dur) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            var fadeAnim = new DoubleAnimation(0.95, 0.0, dur) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn } };
            fadeAnim.Completed += (_, _) =>
            {
                if (_pulseSeq == seq && IsVisible)
                    Hide();
            };

            _scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
            _scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
            _ring.BeginAnimation(OpacityProperty, fadeAnim);
        }
        catch { }
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

}
