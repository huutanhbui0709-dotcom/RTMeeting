using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;

namespace RTMeeting.Tray;

/// <summary>
/// Native WPF dark-glass tray popup menu replacing WinForms ContextMenuStrip.
/// Automatically closes on Deactivated (any outside click) or Escape so it can
/// never get stuck Topmost on screen or trap clicks over other WPF dialogs.
/// </summary>
public sealed class TrayMenuWindow : Window
{
    private bool _closed;
    private long _openedAtTick;
    private readonly int _anchorX;
    private readonly int _anchorY;

    public TrayMenuWindow(
        bool isRecording,
        bool micOn,
        int pendingJobs,
        string? accountLabel,
        int anchorScreenX,
        int anchorScreenY,
        Action onOpenWindow,
        Action onOpenWeb,
        Action onSignIn,
        Action onToggleRecord,
        Action onToggleMic,
        Action onBookmark,
        Action onExit)
    {
        _anchorX = anchorScreenX;
        _anchorY = anchorScreenY;

        Title = "Sổ Họp — Menu";
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        FontFamily = ThemeUi.AppFont;

        var stack = new StackPanel { MinWidth = 236 };

        // Tiny header row with explicit close button (guaranteed dismiss fallback)
        var header = new Grid { Margin = new Thickness(8, 2, 2, 4) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new TextBlock
        {
            Text = pendingJobs > 0 && !isRecording
                ? $"Đang xử lý ({pendingJobs})..."
                : !string.IsNullOrWhiteSpace(accountLabel)
                    ? $"Sổ Họp · {accountLabel}"
                    : "Sổ Họp",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(pendingJobs > 0 && !isRecording ? ThemeUi.AccentCyan : ThemeUi.TextMuted),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });
        var closeBtn = ThemeUi.MakeGhostButton("✕", height: 22);
        closeBtn.Width = 24;
        closeBtn.Padding = new Thickness(0);
        closeBtn.BorderThickness = new Thickness(0);
        closeBtn.FontSize = 10.5;
        closeBtn.Click += (_, _) => SafeClose();
        Grid.SetColumn(closeBtn, 1);
        header.Children.Add(closeBtn);
        stack.Children.Add(header);

        stack.Children.Add(MakeItem("Mở cửa sổ quản lý", onOpenWindow));
        if (string.IsNullOrWhiteSpace(accountLabel))
        {
            stack.Children.Add(MakeItem("Đăng nhập bằng Google", onSignIn, accentColor: ThemeUi.AccentCyan));
        }
        stack.Children.Add(MakeItem(
            string.IsNullOrWhiteSpace(accountLabel) ? "Mở trang web" : "Mở trang web (đã đăng nhập)",
            onOpenWeb));
        stack.Children.Add(MakeItem(
            isRecording ? "Dừng ghi âm" : "Bắt đầu ghi âm",
            onToggleRecord,
            accentColor: isRecording ? ThemeUi.AccentRose : ThemeUi.AccentCyan));
        stack.Children.Add(MakeItem(
            micOn ? "Mic: BẬT  (bấm để tắt)" : "Mic: TẮT  (bấm để bật)",
            onToggleMic));
        if (isRecording)
        {
            stack.Children.Add(MakeItem("Đánh dấu khoảnh khắc", onBookmark));
        }

        stack.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(8, 5, 8, 5),
            Background = new SolidColorBrush(Color.FromArgb(65, 148, 169, 255))
        });

        stack.Children.Add(MakeItem("Thoát", onExit, accentColor: ThemeUi.AccentRose));

        Content = new Border
        {
            Margin = new Thickness(8),
            Padding = new Thickness(6),
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1.1),
            BorderBrush = ThemeUi.MakeRimBorder(),
            Background = new LinearGradientBrush(
                Color.FromArgb(245, 17, 25, 52),
                Color.FromArgb(248, 9, 13, 28),
                new Point(0, 0),
                new Point(1, 1)),
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 18,
                ShadowDepth = 4,
                Opacity = 0.65
            },
            Child = stack
        };

        Loaded += (_, _) =>
        {
            PositionNearAnchor();
            _openedAtTick = Environment.TickCount64;
            BringToFront();
            // Re-assert foreground once after Windows 11 tray overflow flyout finishes closing
            var settle = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            settle.Tick += (_, _) =>
            {
                settle.Stop();
                if (!_closed) BringToFront();
            };
            settle.Start();
        };
        Deactivated += (_, _) =>
        {
            // Ignore spurious focus bounce during the first 380ms while Windows 11 tray flyout dismisses
            if (Environment.TickCount64 - _openedAtTick < 380) return;
            SafeClose();
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) SafeClose();
        };
    }

    private void BringToFront()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero) SetForegroundWindow(hwnd);
        Activate();
        Focus();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private System.Windows.Controls.Button MakeItem(string text, Action action, Color? accentColor = null)
    {
        var btn = ThemeUi.MakeGhostButton(text, height: 32);
        btn.HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left;
        btn.BorderThickness = new Thickness(0);
        btn.Padding = new Thickness(10, 0, 12, 0);
        btn.Margin = new Thickness(0, 1, 0, 1);
        btn.FontSize = 12.5;
        btn.Foreground = new SolidColorBrush(accentColor ?? ThemeUi.TextPrimary);
        btn.Click += (_, _) =>
        {
            SafeClose();
            Dispatcher.BeginInvoke(action);
        };
        return btn;
    }

    private void PositionNearAnchor()
    {
        var source = PresentationSource.FromVisual(this);
        var dpiX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        var dpiY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
        var dipX = _anchorX / dpiX;
        var dipY = _anchorY / dpiY;

        var area = SystemParameters.WorkArea;
        var w = ActualWidth > 0 ? ActualWidth : 256;
        var h = ActualHeight > 0 ? ActualHeight : 250;
        var left = dipX - w + 24;
        var top = dipY - h - 6;
        if (left < area.Left + 8) left = area.Left + 8;
        if (left + w > area.Right - 8) left = area.Right - w - 8;
        if (top < area.Top + 8) top = Math.Min(dipY + 8, area.Bottom - h - 8);
        if (top + h > area.Bottom - 8) top = area.Bottom - h - 8;
        Left = left;
        Top = top;
    }

    public void SafeClose()
    {
        if (_closed) return;
        _closed = true;
        try { Close(); } catch { /* ignore */ }
    }
}
