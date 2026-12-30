using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using RTMeeting.Audio;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using Orientation = System.Windows.Controls.Orientation;
using Point = System.Windows.Point;

namespace RTMeeting.Tray;

/// <summary>
/// Sleek always-on-top floating pill bar displayed automatically while recording.
/// Lets the user toggle mic, bookmark a moment, open the main dialog, or stop recording in 1 click.
/// Drag anywhere on the pill to reposition; completely closed when recording stops to save RAM.
/// </summary>
public sealed class MiniControlBarWindow : Window
{
    private readonly App _app;
    private readonly Func<DualChannelRecorder?> _getRecorder;
    private readonly DispatcherTimer _timer;
    private readonly TextBlock _timerText;
    private readonly Button _micBtn;
    private readonly Button _bookmarkBtn;
    private readonly Ellipse _recDot;
    private bool _pulseOn = true;

    public MiniControlBarWindow(App app, Func<DualChannelRecorder?> getRecorder, double? left = null, double? top = null)
    {
        _app = app;
        _getRecorder = getRecorder;

        Title = "Sổ Họp";
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;

        var area = SystemParameters.WorkArea;
        Left = left ?? (area.Right - 360);
        Top = top ?? (area.Top + 18);

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        // Drag handle area: glowing recording dot + live timer
        var dragArea = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Background = System.Windows.Media.Brushes.Transparent,
            Cursor = System.Windows.Input.Cursors.SizeAll,
            Margin = new Thickness(4, 0, 10, 0)
        };
        dragArea.MouseLeftButtonDown += (_, e) =>
        {
            if (e.LeftButton == MouseButtonState.Pressed) DragMove();
        };

        _recDot = new Ellipse
        {
            Width = 10,
            Height = 10,
            Fill = new SolidColorBrush(ThemeUi.AccentRose),
            VerticalAlignment = VerticalAlignment.Center,
            Effect = new DropShadowEffect
            {
                Color = ThemeUi.AccentRose,
                BlurRadius = 10,
                ShadowDepth = 0,
                Opacity = 0.9
            }
        };
        dragArea.Children.Add(_recDot);

        _timerText = new TextBlock
        {
            Text = "00:00",
            FontFamily = ThemeUi.AppFont,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(ThemeUi.TextPrimary),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Kéo để di chuyển thanh nổi"
        };
        dragArea.Children.Add(_timerText);
        row.Children.Add(dragArea);

        // Quick Mic toggle
        _micBtn = ThemeUi.MakeSecondaryButton("Mic: BẬT", height: 30);
        _micBtn.Margin = new Thickness(0, 0, 6, 0);
        _micBtn.Padding = new Thickness(10, 0, 10, 0);
        _micBtn.ToolTip = "Bật / tắt micro (Ctrl+Shift+M)";
        _micBtn.Click += (_, _) =>
        {
            _app.ToggleMic();
            RefreshState();
        };
        row.Children.Add(_micBtn);

        // Quick Bookmark
        _bookmarkBtn = ThemeUi.MakeGhostButton("★", height: 30);
        _bookmarkBtn.Width = 32;
        _bookmarkBtn.Padding = new Thickness(0);
        _bookmarkBtn.Margin = new Thickness(0, 0, 6, 0);
        _bookmarkBtn.ToolTip = "Đánh dấu khoảnh khắc (Ctrl+Shift+B)";
        _bookmarkBtn.Click += (_, _) =>
        {
            _getRecorder()?.AddBookmark();
            _bookmarkBtn.Foreground = new SolidColorBrush(ThemeUi.AccentAmber);
            var reset = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
            reset.Tick += (_, _) =>
            {
                _bookmarkBtn.Foreground = new SolidColorBrush(ThemeUi.TextMuted);
                reset.Stop();
            };
            reset.Start();
        };
        row.Children.Add(_bookmarkBtn);

        // Stop Recording CTA
        var stopBtn = ThemeUi.MakePrimaryButton("Dừng", height: 30);
        ThemeUi.ApplyPrimaryOrDanger(stopBtn, isDanger: true);
        stopBtn.Padding = new Thickness(12, 0, 12, 0);
        stopBtn.Margin = new Thickness(0, 0, 5, 0);
        stopBtn.FontSize = 12.2;
        stopBtn.ToolTip = "Dừng ghi âm và xử lý";
        stopBtn.Click += (_, _) => _app.StopRecording();
        row.Children.Add(stopBtn);

        // Open full management window
        var expandBtn = ThemeUi.MakeGhostButton("↗", height: 30);
        expandBtn.Width = 30;
        expandBtn.Padding = new Thickness(0);
        expandBtn.ToolTip = "Mở cửa sổ quản lý";
        expandBtn.Click += (_, _) => _app.OpenWindowFromBar();
        row.Children.Add(expandBtn);

        Content = new Border
        {
            Margin = new Thickness(10),
            Padding = new Thickness(14, 9, 12, 9),
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1.2),
            BorderBrush = ThemeUi.MakeRimBorder(),
            Background = new LinearGradientBrush(
                Color.FromArgb(236, 17, 25, 52),
                Color.FromArgb(242, 9, 13, 28),
                new Point(0, 0),
                new Point(1, 1)),
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 18,
                ShadowDepth = 4,
                Opacity = 0.65
            },
            Child = row
        };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += (_, _) => RefreshState();
        _timer.Start();
        Closed += (_, _) => _timer.Stop();
        RefreshState();
    }

    private void RefreshState()
    {
        var rec = _getRecorder();
        if (rec is null || !rec.IsRecording) return;

        var ts = TimeSpan.FromMilliseconds(rec.ElapsedMs);
        _timerText.Text = ts.TotalHours >= 1 ? ts.ToString(@"hh\:mm\:ss") : ts.ToString(@"mm\:ss");

        _pulseOn = !_pulseOn;
        _recDot.Opacity = _pulseOn ? 1.0 : 0.45;

        var micOn = rec.IsMicEnabled;
        _micBtn.Content = micOn ? "Mic: BẬT" : "Mic: TẮT";
        _micBtn.Foreground = new SolidColorBrush(micOn ? ThemeUi.AccentCyan : ThemeUi.TextMuted);
        _micBtn.BorderBrush = new SolidColorBrush(micOn ? Color.FromArgb(145, 56, 189, 248) : Color.FromArgb(65, 148, 169, 255));
    }
}
