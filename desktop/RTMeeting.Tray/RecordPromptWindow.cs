using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace RTMeeting.Tray;

public enum RecordPromptChoice
{
    RecordBoth,
    RecordSystemOnly,
    Ignore,
    NeverAskForApp
}

/// <summary>
/// Compact dark-glass 3D meeting detection prompt anchored neatly above the Windows taskbar.
/// </summary>
public sealed class RecordPromptWindow : Window
{
    public bool IsConfidential => _isConfidentialSnapshot ?? (_confidentialCheck.IsChecked == true);
    public event Action<RecordPromptChoice>? ActionChosen;

    private readonly System.Windows.Controls.CheckBox _confidentialCheck;
    private bool? _isConfidentialSnapshot;

    public RecordPromptWindow(string appName)
    {
        Title = "Sổ Họp";
        Width = 408;
        Height = 278;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;

        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - 12;
        Top = area.Bottom - Height - 12;

        var body = new StackPanel { Margin = new Thickness(18, 4, 18, 16) };
        body.Children.Add(new TextBlock
        {
            Text = $"Phát hiện cuộc gọi trên {appName}",
            FontFamily = ThemeUi.AppFont,
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(ThemeUi.TextPrimary),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 4)
        });
        body.Children.Add(new TextBlock
        {
            Text = "Hãy xin phép người dự trước khi bắt đầu ghi âm.",
            FontFamily = ThemeUi.AppFont,
            FontSize = 11.8,
            Foreground = new SolidColorBrush(ThemeUi.TextMuted),
            Margin = new Thickness(0, 0, 0, 10)
        });

        _confidentialCheck = ThemeUi.MakeDarkCheckBox("Họp mật (chỉ xử lý nội bộ / riêng tư)");
        _confidentialCheck.Margin = new Thickness(0, 0, 0, 12);
        body.Children.Add(_confidentialCheck);

        var primaryRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        primaryRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        primaryRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        primaryRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var btnBoth = ThemeUi.MakePrimaryButton("Ghi cả micro", height: 38);
        btnBoth.Click += (_, _) => Choose(RecordPromptChoice.RecordBoth);
        primaryRow.Children.Add(btnBoth);

        var btnSys = ThemeUi.MakeSecondaryButton("Chỉ âm thanh máy", height: 38);
        btnSys.Click += (_, _) => Choose(RecordPromptChoice.RecordSystemOnly);
        Grid.SetColumn(btnSys, 2);
        primaryRow.Children.Add(btnSys);
        body.Children.Add(primaryRow);

        var quietRow = new Grid();
        quietRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        quietRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        quietRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.6, GridUnitType.Star) });

        var btnSkip = ThemeUi.MakeGhostButton("Bỏ qua", height: 32);
        btnSkip.Click += (_, _) => Choose(RecordPromptChoice.Ignore);
        quietRow.Children.Add(btnSkip);

        var btnMuteApp = ThemeUi.MakeGhostButton("Không hỏi app này", height: 32);
        btnMuteApp.Click += (_, _) => Choose(RecordPromptChoice.NeverAskForApp);
        Grid.SetColumn(btnMuteApp, 2);
        quietRow.Children.Add(btnMuteApp);
        body.Children.Add(quietRow);

        Content = ThemeUi.MakeWindowShell(this, body, "Sổ Họp", showMinimize: false);
        KeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape) Choose(RecordPromptChoice.Ignore);
        };
    }

    private bool _chosen;

    private void Choose(RecordPromptChoice choice)
    {
        if (_chosen) return;
        _chosen = true;
        _isConfidentialSnapshot = _confidentialCheck.IsChecked == true;
        Close();
        Dispatcher.BeginInvoke(() => ActionChosen?.Invoke(choice));
    }
}
