// Small floating pill near the text caret (or at the bottom of the active
// window's screen when the caret is unknown), the Windows counterpart of the
// macOS wave panel: thin bars that jump with the voice while listening, a calm
// ripple while recognizing, a short text for hints. Light or dark following the
// Windows app theme. Never takes focus: WS_EX_NOACTIVATE keeps the user's app
// in front. Drag it with the mouse and it stays where you left it.

using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;

namespace GigaPisar.App;

public partial class OverlayWindow : Window
{
    private const int BarCount = 13;
    private const double BarWidth = 3;
    private const double BarGap = 2;
    private const double BarMaxHeight = 22;
    private const double PillHeight = 30;
    private const double PillPadding = 14;       // equal on both sides; WPF's auto-size drifted, so widths are explicit
    private const double WindowMargin = 14;      // room for the shadow
    private const int HintMs = 2200;
    private static readonly double BarsWidth = BarCount * BarWidth + (BarCount - 1) * BarGap;
    private const double LockedExtra = 64;      // lock icon, time and their margins

    /// <summary>Hands-free recording: a lock on the left and the elapsed time on the right.</summary>
    private DateTime? _lockedSince;
    private double ListeningWidth => BarsWidth + (_lockedSince == null ? 0 : LockedExtra);

    public void SetLocked(DateTime? since)
    {
        _lockedSince = since;
        var v = since == null ? Visibility.Collapsed : Visibility.Visible;
        LockIcon.Visibility = v;
        Elapsed.Visibility = v;
        Elapsed.Foreground = Label.Foreground;
        UpdateElapsed();
        if (Bars.Visibility == Visibility.Visible && Caption.Visibility != Visibility.Visible) Resize(ListeningWidth);
    }

    private void UpdateElapsed()
    {
        if (_lockedSince is not { } since) return;
        var t = DateTime.UtcNow - since;
        Elapsed.Text = $"{(int)t.TotalMinutes}:{t.Seconds:00}";
    }

    // As on macOS: dark bars while listening, blue while the model works.
    private static readonly SolidColorBrush BarBrush = new(Color.FromArgb(0xC7, 0x00, 0x00, 0x00));
    private static readonly SolidColorBrush BusyBrush = new(Color.FromArgb(0xFF, 0x0A, 0x84, 0xFF));

    private readonly Rectangle[] _bars = new Rectangle[BarCount];
    private readonly float[] _heights = new float[BarCount];
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly Random _rng = new();
    private Recorder? _recorder;
    private float _smoothed;
    private int _hintSerial;
    private bool _demo;
    private bool _busyRipple;
    private double _ripplePhase;

    private readonly Settings _settings;
    private readonly Action _saveSettings;
    private bool _dragging;
    private Point _dragStart;          // screen pixels
    private Native.RECT _dragWindow;   // window rect when the drag began

    public OverlayWindow(Settings settings, Action saveSettings)
    {
        _settings = settings;
        _saveSettings = saveSettings;
        InitializeComponent();
        Pill.MouseLeftButtonDown += OnDragStart;
        Pill.MouseMove += OnDragMove;
        Pill.MouseLeftButtonUp += OnDragEnd;
        for (int i = 0; i < BarCount; i++)
        {
            var r = new Rectangle
            {
                Width = BarWidth, Height = BarWidth, RadiusX = BarWidth / 2, RadiusY = BarWidth / 2,
                Margin = new Thickness(i == 0 ? 0 : BarGap, 0, 0, 0), Fill = BarBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };
            _bars[i] = r;
            Bars.Children.Add(r);
        }
        _timer.Tick += (_, _) => Tick();
        Loaded += (_, _) => Place();
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int ex = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
            Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE, ex | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST);
        };
    }

    public void ShowListening(Recorder? recorder, bool demo = false)
    {
        _hintSerial++;
        _recorder = recorder;
        _demo = demo;
        _busyRipple = false;
        ApplyTheme();
        Label.Visibility = Visibility.Collapsed;
        Caption.Visibility = Visibility.Collapsed;
        Bars.Visibility = Visibility.Visible;
        foreach (var b in _bars) b.Fill = BarBrush;
        _captionSerial++;
        _liveWidth = 0;
        _lockedSince = null;
        LockIcon.Visibility = Visibility.Collapsed;
        Elapsed.Visibility = Visibility.Collapsed;
        Resize(BarsWidth);
        Array.Clear(_heights);
        _smoothed = 0;
        foreach (var b in _bars) b.Height = BarWidth;
        Place();
        Appear();
        _timer.Start();
    }

    /// <summary>Recording is over, the model is working: bars keep moving with a calm ripple, no text.</summary>
    public void ShowRecognizing()
    {
        _recorder = null;
        _demo = false;
        _busyRipple = true;
        foreach (var b in _bars) b.Fill = BusyBrush;
        _ripplePhase = 0;
        if (!_timer.IsEnabled) _timer.Start();
    }

    public void HideNow()
    {
        _lockedSince = null;
        LockIcon.Visibility = Visibility.Collapsed;
        Elapsed.Visibility = Visibility.Collapsed;
        _timer.Stop();
        _recorder = null;
        _busyRipple = false;
        Hide();
    }

    /// <summary>Shows a short message (e.g. "heard nothing") and hides after a moment.</summary>
    public async void ShowHint(string text)
    {
        ShowText(text);
        int mine = ++_hintSerial;
        await Task.Delay(HintMs);
        // A new take may have started meanwhile; only the latest hint may hide the pill.
        if (mine == _hintSerial && _recorder == null && !_demo) Hide();
    }

    /// <summary>
    /// A short caption next to the wave while listening, e.g. "120 characters selected. Say what to do",
    /// as the macOS app shows. The wave keeps moving; the caption goes away by itself.
    /// </summary>
    public async void ShowCaption(string text, int ms = 2500)
    {
        if (_recorder == null && !_demo) return;   // only while listening
        int mine = ++_captionSerial;
        Caption.Foreground = Label.Foreground;
        Caption.Text = text;
        Caption.BeginAnimation(MaxWidthProperty, null);   // drop the last slide, or it would still hold 0
        Caption.BeginAnimation(OpacityProperty, null);
        Caption.MaxWidth = double.PositiveInfinity;
        Caption.Opacity = 0;
        Caption.Visibility = Visibility.Visible;            // a collapsed element measures as zero
        Caption.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double w = Math.Ceiling(Caption.DesiredSize.Width);
        // The caption slides open while the pill grows from its middle, and fades in: no jump.
        Animate(Caption, MaxWidthProperty, 0, w);
        Animate(Caption, OpacityProperty, 0, 1);
        Resize(w + ListeningWidth);
        await Task.Delay(ms);
        if (mine != _captionSerial || Caption.Visibility != Visibility.Visible || Bars.Visibility != Visibility.Visible) return;
        Animate(Caption, MaxWidthProperty, w, 0);
        Animate(Caption, OpacityProperty, 1, 0);
        Resize(ListeningWidth);
        await Task.Delay(SizeMs + 20);
        if (mine == _captionSerial) Caption.Visibility = Visibility.Collapsed;
    }

    private const int LiveChars = 60;

    /// <summary>The newest words of the take next to the wave while listening; the grey ones may still change.</summary>
    public void ShowLive(string settled, string tentative)
    {
        if (_recorder == null || Bars.Visibility != Visibility.Visible) return;
        string gap = settled.Length > 0 && tentative.Length > 0 ? " " : "";
        string all = settled + gap + tentative;
        if (all.Length == 0) return;
        int cut = Math.Max(0, all.Length - LiveChars);
        if (cut > 0 && all.IndexOf(' ', cut) is >= 0 and var space) cut = space + 1;
        int dark = Math.Max(0, settled.Length + gap.Length - cut);
        string tail = all[cut..];
        _captionSerial++;   // a hint shown meanwhile no longer closes the caption
        Caption.BeginAnimation(MaxWidthProperty, null);
        Caption.BeginAnimation(OpacityProperty, null);
        Caption.MaxWidth = double.PositiveInfinity;
        Caption.Opacity = 1;
        Caption.Inlines.Clear();
        Caption.Inlines.Add(new System.Windows.Documents.Run((cut > 0 ? "…" : "") + tail[..dark]) { Foreground = Label.Foreground });
        Caption.Inlines.Add(new System.Windows.Documents.Run(tail[dark..]) { Foreground = Brushes.Gray });
        Caption.Visibility = Visibility.Visible;
        Caption.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        // Only ever wider: a pill that follows every word would twitch.
        _liveWidth = Math.Max(_liveWidth, Math.Ceiling(Caption.DesiredSize.Width) + ListeningWidth);
        Resize(_liveWidth);
    }

    private double _liveWidth;

    private const int SizeMs = 180;

    private static void Animate(UIElement e, DependencyProperty p, double from, double to) =>
        e.BeginAnimation(p, new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(SizeMs))
        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

    private int _captionSerial;

    /// <summary>Shows a message that stays until the next state, e.g. "Starting the Brain… 12s".</summary>
    public void ShowStatus(string text)
    {
        _hintSerial++;
        ShowText(text);
    }

    private void ShowText(string text)
    {
        _captionSerial++;
        Caption.Visibility = Visibility.Collapsed;
        _timer.Stop();
        _recorder = null;
        _busyRipple = false;
        ApplyTheme();
        Bars.Visibility = Visibility.Collapsed;
        LockIcon.Visibility = Visibility.Collapsed;
        Elapsed.Visibility = Visibility.Collapsed;
        Label.Text = text;
        Label.Visibility = Visibility.Visible;
        Label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Resize(Math.Ceiling(Label.DesiredSize.Width));
        Place();
        Appear();
    }

    // ── dragging ─────────────────────────────────────────────────

    private void OnDragStart(object sender, MouseButtonEventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (!Native.GetWindowRect(hwnd, out _dragWindow)) return;
        _dragStart = PointToScreen(e.GetPosition(this));
        _dragging = true;
        Pill.CaptureMouse();
        e.Handled = true;
    }

    private void OnDragMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        var now = PointToScreen(e.GetPosition(this));
        int x = _dragWindow.Left + (int)(now.X - _dragStart.X);
        int y = _dragWindow.Top + (int)(now.Y - _dragStart.Y);
        var hwnd = new WindowInteropHelper(this).Handle;
        Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
    }

    private void OnDragEnd(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        Pill.ReleaseMouseCapture();
        var hwnd = new WindowInteropHelper(this).Handle;
        if (Native.GetWindowRect(hwnd, out var r))
        {
            // Remember the window's top-left; a differently sized pill (a hint) starts from the same edge.
            _settings.OverlayX = r.Left;
            _settings.OverlayY = r.Top;
            _saveSettings();
        }
        e.Handled = true;
    }

    /// <summary>Forget the dragged position: the pill follows the caret again.</summary>
    public void Unpin()
    {
        _settings.OverlayX = null;
        _settings.OverlayY = null;
        _saveSettings();
    }

    /// <summary>Pill and window sized around the content with equal side padding.</summary>
    private DispatcherTimer? _sizeTimer;

    /// <summary>
    /// New pill width. While shown, it changes over a few frames and grows or shrinks from its
    /// middle, as on macOS; a sudden jump of the window looked like a twitch.
    /// </summary>
    private void Resize(double contentWidth)
    {
        double target = contentWidth + 2 * PillPadding;
        _sizeTimer?.Stop();
        double from = Pill.Width;
        if (!IsVisible || double.IsNaN(from) || Math.Abs(from - target) < 0.5) { SetPillWidth(target); return; }
        var started = DateTime.UtcNow;
        var timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(15) };
        timer.Tick += (_, _) =>
        {
            double x = Math.Min(1, (DateTime.UtcNow - started).TotalMilliseconds / SizeMs);
            double eased = 1 - Math.Pow(1 - x, 3);
            SetPillWidth(from + (target - from) * eased);
            if (x >= 1) timer.Stop();
        };
        _sizeTimer = timer;
        timer.Start();
    }

    private void SetPillWidth(double pillWidth)
    {
        double old = Width;
        Pill.Width = pillWidth;
        Pill.Height = PillHeight;
        Width = pillWidth + 2 * WindowMargin;
        Height = PillHeight + 2 * WindowMargin;
        if (IsVisible && !double.IsNaN(old)) Left -= (Width - old) / 2;   // keep the middle in place
    }

    private void Appear()
    {
        if (IsVisible) return;
        Show();
        // A quick pop, like a tooltip: 92% -> 100% and fade in over 120 ms.
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var d = TimeSpan.FromMilliseconds(120);
        Pill.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, d) { EasingFunction = ease });
        PillScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.92, 1, d) { EasingFunction = ease });
        PillScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.92, 1, d) { EasingFunction = ease });
    }

    private void Tick()
    {
        if (_busyRipple)
        {
            // Gentle wave rolling across the bars: the app is alive, the text is coming.
            _ripplePhase += 0.28;
            for (int i = 0; i < BarCount; i++)
            {
                double s = 0.5 + 0.5 * Math.Sin(_ripplePhase - i * 0.55);
                _bars[i].Height = BarWidth + (0.18 + 0.32 * s) * (BarMaxHeight - BarWidth);
            }
            return;
        }

        UpdateElapsed();
        float level = _demo
            ? (float)(0.25 + 0.55 * Math.Abs(Math.Sin(Environment.TickCount64 / 260.0)) * _rng.NextDouble() + 0.2 * _rng.NextDouble())
            : _recorder?.Level ?? 0;
        // fast attack, slow release: keeps the bars lively without flicker
        _smoothed = level > _smoothed ? _smoothed + (level - _smoothed) * 0.65f : _smoothed * 0.82f;
        for (int i = 0; i < BarCount; i++)
        {
            float center = 1f - Math.Abs(i - (BarCount - 1) / 2f) / ((BarCount - 1) / 2f);
            float target = _smoothed * (0.3f + 0.7f * center) * (0.65f + 0.35f * (float)_rng.NextDouble());
            _heights[i] = target > _heights[i] ? target : _heights[i] * 0.72f;
            _bars[i].Height = BarWidth + _heights[i] * (BarMaxHeight - BarWidth);
        }
    }

    /// <summary>
    /// Always the light pill, as on macOS: white with a thin border reads on both light and dark
    /// windows, and the blue hands-free lock stays visible (on the dark pill it was lost).
    /// </summary>
    private void ApplyTheme()
    {
        Pill.Background = new SolidColorBrush(Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF));
        Pill.BorderBrush = new SolidColorBrush(Color.FromArgb(0x1F, 0x00, 0x00, 0x00));
        Label.Foreground = new SolidColorBrush(Color.FromArgb(0xD9, 0x00, 0x00, 0x00));
    }

    /// <summary>Positions the pill just below the caret, or at the bottom center of the active window's monitor.</summary>
    private void Place()
    {
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        uint dpi = Native.GetDpiForWindow(hwnd);
        double scale = dpi > 0 ? dpi / 96.0 : 1.0;

        int w = (int)Math.Ceiling(Width * scale);
        int h = (int)Math.Ceiling(Height * scale);

        var fg = Native.GetForegroundWindow();
        int x, y;
        if (_settings.OverlayX is int px && _settings.OverlayY is int py)
        {
            x = px;
            y = py;
        }
        else if (TryCaret(fg, out var caret))
        {
            x = caret.X - w / 2;
            y = caret.Y + (int)(6 * scale);
        }
        else
        {
            var mon = Native.MonitorFromWindow(fg != IntPtr.Zero ? fg : hwnd, Native.MONITOR_DEFAULTTONEAREST);
            var mi = new Native.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFO>() };
            Native.GetMonitorInfo(mon, ref mi);
            x = (mi.rcWork.Left + mi.rcWork.Right) / 2 - w / 2;
            y = mi.rcWork.Bottom - h - (int)(40 * scale);
        }

        // keep it on the monitor it landed on
        var pt = new Native.POINT { X = x + w / 2, Y = y + h / 2 };
        var m2 = Native.MonitorFromPoint(pt, Native.MONITOR_DEFAULTTONEAREST);
        var info = new Native.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFO>() };
        if (Native.GetMonitorInfo(m2, ref info))
        {
            x = Math.Clamp(x, info.rcWork.Left, Math.Max(info.rcWork.Left, info.rcWork.Right - w));
            y = Math.Clamp(y, info.rcWork.Top, Math.Max(info.rcWork.Top, info.rcWork.Bottom - h));
        }

        Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
    }

    /// <summary>Caret position in screen pixels for classic Win32 edit controls. Browsers and Electron apps do not report it.</summary>
    private static bool TryCaret(IntPtr foreground, out Native.POINT bottomCenter)
    {
        bottomCenter = default;
        if (foreground == IntPtr.Zero) return false;
        uint thread = Native.GetWindowThreadProcessId(foreground, out _);
        var gti = new Native.GUITHREADINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.GUITHREADINFO>() };
        if (!Native.GetGUIThreadInfo(thread, ref gti) || gti.hwndCaret == IntPtr.Zero) return false;
        var r = gti.rcCaret;
        if (r.Bottom - r.Top <= 0 || r.Bottom - r.Top > 200) return false;
        var p = new Native.POINT { X = (r.Left + r.Right) / 2, Y = r.Bottom };
        if (!Native.ClientToScreen(gti.hwndCaret, ref p)) return false;
        bottomCenter = p;
        return true;
    }
}
