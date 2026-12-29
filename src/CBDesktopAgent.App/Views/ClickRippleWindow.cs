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
    private readonly Ellipse _ring;
    private readonly ScaleTransform _scale;
    private readonly SolidColorBrush _strokeBrush;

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

        _strokeBrush = new SolidColorBrush(Color.FromRgb(0, 212, 255));
        _scale = new ScaleTransform(0.35, 0.35);

        _ring = new Ellipse
        {
            Width = 38,
            Height = 38,
            Stroke = _strokeBrush,
            StrokeThickness = 2.6,
            Fill = new SolidColorBrush(Color.FromArgb(40, 0, 212, 255)),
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
            var hwnd = new WindowInteropHelper(this).EnsureHandle();
            SetWindowPos(hwnd, HWND_TOPMOST, physicalX, physicalY, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);

            var color = isRightClick ? Color.FromRgb(245, 158, 11) : Color.FromRgb(0, 212, 255);
            _strokeBrush.Color = color;
            _ring.Fill = new SolidColorBrush(Color.FromArgb(44, color.R, color.G, color.B));

            if (!IsVisible) Show();
            if (GetWindowRect(hwnd, out var rect))
                SetWindowPos(hwnd, HWND_TOPMOST, physicalX - (rect.Right - rect.Left) / 2,
                    physicalY - (rect.Bottom - rect.Top) / 2, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);

            var dur = TimeSpan.FromMilliseconds(240);
            var scaleAnim = new DoubleAnimation(0.32, 1.18, dur) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            var fadeAnim = new DoubleAnimation(0.95, 0.0, dur) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn } };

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
