using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using RTMeeting.Audio;
using RTMeeting.Core;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using Color = System.Windows.Media.Color;
using Orientation = System.Windows.Controls.Orientation;

namespace RTMeeting.Tray;

/// <summary>
/// Lazy dark-glass 3D management dialog matching the Sổ Họp web theme.
/// Created ONLY when opened, completely disposed on Close(), and paints audio level meters
/// ONLY while visible so idle CPU stays ~0% and RAM stays under 150 MB.
/// </summary>
public sealed class ManagementWindow : Window
{
    private readonly App _app;
    private readonly Func<DualChannelRecorder?> _getRecorder;
    private readonly Func<CaptureSettings> _getSettings;
    private readonly DispatcherTimer _meterTimer;

    private readonly Ellipse _statusDot = new() { Width = 10, Height = 10, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _statusText = new() { FontFamily = ThemeUi.AppFont, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(ThemeUi.TextPrimary) };
    private readonly TextBlock _statusSub = new() { FontFamily = ThemeUi.AppFont, FontSize = 11.8, Foreground = new SolidColorBrush(ThemeUi.TextMuted) };
    private readonly Border _micPill = new() { CornerRadius = new CornerRadius(99), Padding = new Thickness(9, 3, 9, 3), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _micPillText = new() { FontFamily = ThemeUi.AppFont, FontSize = 11.2, FontWeight = FontWeights.SemiBold };
    private readonly Border _micTrack;
    private readonly Border _micFill;
    private readonly Border _sysTrack;
    private readonly Border _sysFill;
    private readonly Button _recordBtn;
    private readonly Button _micBtn;
    private readonly CheckBox _confidentialCheck;
    private readonly TextBlock _toastFeedback = new() { FontFamily = ThemeUi.AppFont, FontSize = 11.5, Foreground = new SolidColorBrush(ThemeUi.AccentGreen), Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed };
    private readonly Border _localPendingCard;
    private readonly StackPanel _localPendingList = new();
    private readonly Ellipse _accountDot = new() { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _accountTitle = new() { FontFamily = ThemeUi.AppFont, FontSize = 12.8, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(ThemeUi.TextPrimary), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _accountSub = new() { FontFamily = ThemeUi.AppFont, FontSize = 11.2, Foreground = new SolidColorBrush(ThemeUi.TextMuted), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Button _googleSignInBtn;
    private readonly Button _signOutBtn;
    private string _lastVisualMode = "";
    private string _lastLocalSnapshot = "";
    private bool? _lastMicOn;

    public ManagementWindow(App app, Func<DualChannelRecorder?> getRecorder, Func<CaptureSettings> getSettings)
    {
        _app = app;
        _getRecorder = getRecorder;
        _getSettings = getSettings;

        Title = "Sổ Họp — Quản lý ghi âm";
        Width = 480;
        Height = 680;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        ResizeMode = ResizeMode.CanMinimize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = ThemeUi.AppFont;

        var body = new StackPanel { Margin = new Thickness(18, 4, 18, 18) };

        // --- Card 1: Status + Live Dual Level Meters ---
        var statusCardContent = new StackPanel();
        var headerRow = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftStatus = new StackPanel();
        var dotTitleRow = new StackPanel { Orientation = Orientation.Horizontal };
        dotTitleRow.Children.Add(_statusDot);
        _statusText.Margin = new Thickness(8, 0, 0, 0);
        dotTitleRow.Children.Add(_statusText);
        leftStatus.Children.Add(dotTitleRow);
        _statusSub.Margin = new Thickness(18, 2, 0, 0);
        leftStatus.Children.Add(_statusSub);
        headerRow.Children.Add(leftStatus);

        _micPill.Child = _micPillText;
        Grid.SetColumn(_micPill, 1);
        headerRow.Children.Add(_micPill);
        statusCardContent.Children.Add(headerRow);

        statusCardContent.Children.Add(new TextBlock
        {
            Text = "Micro của tôi",
            FontSize = 11.8,
            Foreground = new SolidColorBrush(ThemeUi.TextMuted),
            Margin = new Thickness(0, 0, 0, 5)
        });
        _micTrack = ThemeUi.MakeMeter(out _micFill, Color.FromRgb(34, 211, 238), Color.FromRgb(79, 124, 255));
        statusCardContent.Children.Add(_micTrack);

        statusCardContent.Children.Add(new TextBlock
        {
            Text = "Âm thanh người khác",
            FontSize = 11.8,
            Foreground = new SolidColorBrush(ThemeUi.TextMuted),
            Margin = new Thickness(0, 11, 0, 5)
        });
        _sysTrack = ThemeUi.MakeMeter(out _sysFill, Color.FromRgb(139, 92, 246), Color.FromRgb(56, 189, 248));
        statusCardContent.Children.Add(_sysTrack);

        body.Children.Add(ThemeUi.MakeCard(statusCardContent));

        // --- Card 1b: Account (Google Sign-In / Switch / Sign-Out) ---
        var accountContent = new StackPanel();
        var accountRow = new Grid();
        accountRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        accountRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var accLeft = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        var accTitleRow = new StackPanel { Orientation = Orientation.Horizontal };
        accTitleRow.Children.Add(_accountDot);
        _accountTitle.Margin = new Thickness(7, 0, 0, 0);
        accTitleRow.Children.Add(_accountTitle);
        accLeft.Children.Add(accTitleRow);
        _accountSub.Margin = new Thickness(15, 2, 0, 0);
        accLeft.Children.Add(_accountSub);
        accountRow.Children.Add(accLeft);

        var accBtns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _googleSignInBtn = ThemeUi.MakeSecondaryButton("Đăng nhập Google", height: 30);
        _googleSignInBtn.FontSize = 11.8;
        _googleSignInBtn.Padding = new Thickness(12, 0, 12, 0);
        _googleSignInBtn.Click += async (_, _) =>
        {
            _googleSignInBtn.IsEnabled = false;
            _googleSignInBtn.Content = "Đang mở trình duyệt...";
            var (ok, msg) = await _app.SignInWithGoogleAsync();
            ShowFeedback(ok ? msg : $"Chưa đăng nhập được: {msg}");
            RefreshAccountCard();
        };
        accBtns.Children.Add(_googleSignInBtn);

        _signOutBtn = ThemeUi.MakeGhostButton("Đăng xuất", height: 30);
        _signOutBtn.FontSize = 11.5;
        _signOutBtn.Padding = new Thickness(9, 0, 9, 0);
        _signOutBtn.Margin = new Thickness(6, 0, 0, 0);
        _signOutBtn.Visibility = Visibility.Collapsed;
        _signOutBtn.Click += async (_, _) =>
        {
            await _app.SignOutAsync();
            ShowFeedback("Đã đăng xuất tài khoản trên máy này.");
            RefreshAccountCard();
        };
        accBtns.Children.Add(_signOutBtn);

        Grid.SetColumn(accBtns, 1);
        accountRow.Children.Add(accBtns);
        accountContent.Children.Add(accountRow);
        body.Children.Add(ThemeUi.MakeCard(accountContent));

        // --- Card 2: Recording Controls ---
        var controlContent = new StackPanel();
        _recordBtn = ThemeUi.MakePrimaryButton("Bắt đầu ghi âm", height: 42);
        _recordBtn.Click += (_, _) =>
        {
            if (_getRecorder()?.IsRecording == true) _app.StopRecording();
            else _app.StartRecording(_getSettings().DefaultMicEnabled, _confidentialCheck!.IsChecked == true);
            UpdateMeters();
        };
        controlContent.Children.Add(_recordBtn);

        var secondaryGrid = new Grid { Margin = new Thickness(0, 10, 0, 10) };
        secondaryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        secondaryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        secondaryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        secondaryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        secondaryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _micBtn = ThemeUi.MakeSecondaryButton("Mic: TẮT");
        _micBtn.ToolTip = "Bấm để bật / tắt micro (Ctrl+Shift+M)";
        _micBtn.Click += (_, _) => { _app.ToggleMic(); UpdateMeters(); };
        secondaryGrid.Children.Add(_micBtn);

        var bookmarkBtn = ThemeUi.MakeSecondaryButton("Đánh dấu");
        bookmarkBtn.Click += (_, _) =>
        {
            _getRecorder()?.AddBookmark();
            ShowFeedback("Đã đánh dấu khoảnh khắc hiện tại.");
        };
        Grid.SetColumn(bookmarkBtn, 2);
        secondaryGrid.Children.Add(bookmarkBtn);

        var openWebBtn = ThemeUi.MakeSecondaryButton("Mở web");
        openWebBtn.Click += (_, _) => _ = _app.OpenWebDashboardAsync();
        Grid.SetColumn(openWebBtn, 4);
        secondaryGrid.Children.Add(openWebBtn);
        controlContent.Children.Add(secondaryGrid);

        _confidentialCheck = ThemeUi.MakeDarkCheckBox("Chế độ họp mật (giữ dữ liệu nội bộ)");
        controlContent.Children.Add(_confidentialCheck);

        var copyConsent = ThemeUi.MakeGhostButton("Chép câu xin phép ghi âm vào clipboard", height: 32);
        copyConsent.Margin = new Thickness(0, 10, 0, 0);
        copyConsent.Click += (_, _) =>
        {
            System.Windows.Clipboard.SetText("Mình xin phép ghi âm cuộc họp này để tóm tắt nội dung và ghi lại các việc cần làm. Nếu ai không đồng ý xin báo để mình tắt ngay nhé.");
            ShowFeedback("Đã chép câu thông báo vào clipboard.");
        };
        controlContent.Children.Add(copyConsent);
        controlContent.Children.Add(_toastFeedback);

        body.Children.Add(ThemeUi.MakeCard(controlContent));

        // --- Card 2b: Local Saved / Pending Recordings (visible ONLY when local recordings exist on disk) ---
        var pendingContent = new StackPanel();
        var pendingHeader = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        pendingHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pendingHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        pendingHeader.Children.Add(new TextBlock
        {
            Text = "Bản ghi đang lưu trên máy",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(ThemeUi.AccentAmber),
            VerticalAlignment = VerticalAlignment.Center
        });
        var retryAllBtn = ThemeUi.MakeSecondaryButton("Xử lý & tải lại", height: 28);
        retryAllBtn.FontSize = 11.5;
        retryAllBtn.Padding = new Thickness(10, 0, 10, 0);
        retryAllBtn.Click += (_, _) =>
        {
            _app.RetryPendingJobs();
            ShowFeedback("Đang xử lý và tải lại các bản ghi trên máy...");
            UpdateMeters();
        };
        Grid.SetColumn(retryAllBtn, 1);
        pendingHeader.Children.Add(retryAllBtn);
        pendingContent.Children.Add(pendingHeader);
        pendingContent.Children.Add(_localPendingList);
        _localPendingCard = ThemeUi.MakeCard(pendingContent);
        _localPendingCard.Visibility = Visibility.Collapsed;
        body.Children.Add(_localPendingCard);

        // --- Card 3: Audio & Micro Settings ---
        var audioSettingsContent = new StackPanel();
        audioSettingsContent.Children.Add(new TextBlock
        {
            Text = "Thiết bị âm thanh & tùy chọn",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(ThemeUi.TextPrimary),
            Margin = new Thickness(0, 0, 0, 8)
        });

        var curSettings = _getSettings();
        var micCombo = ThemeUi.MakeDarkComboBox();
        var micItems = new List<DeviceOption> { new("", "Mặc định Windows") };
        micItems.AddRange(DualChannelRecorder.ListCaptureDevices().Select(d => new DeviceOption(d.Id, d.FriendlyName)));
        micCombo.ItemsSource = micItems;
        micCombo.SelectedValue = curSettings.PreferredMicDeviceId ?? "";

        var sysCombo = ThemeUi.MakeDarkComboBox();
        var sysItems = new List<DeviceOption> { new("", "Mặc định Windows") };
        sysItems.AddRange(DualChannelRecorder.ListRenderDevices().Select(d => new DeviceOption(d.Id, d.FriendlyName)));
        sysCombo.ItemsSource = sysItems;
        sysCombo.SelectedValue = curSettings.PreferredRenderDeviceId ?? "";

        audioSettingsContent.Children.Add(new TextBlock { Text = "Micro ghi âm", FontSize = 11.5, Foreground = new SolidColorBrush(ThemeUi.TextMuted), Margin = new Thickness(0, 0, 0, 4) });
        audioSettingsContent.Children.Add(micCombo);
        audioSettingsContent.Children.Add(new TextBlock { Text = "Nguồn âm thanh người khác", FontSize = 11.5, Foreground = new SolidColorBrush(ThemeUi.TextMuted), Margin = new Thickness(0, 9, 0, 4) });
        audioSettingsContent.Children.Add(sysCombo);

        var chkDefaultMic = ThemeUi.MakeDarkCheckBox("Mặc định bật micro khi bắt đầu ghi");
        chkDefaultMic.IsChecked = curSettings.DefaultMicEnabled;
        chkDefaultMic.Margin = new Thickness(0, 10, 0, 2);
        var chkAutoRec = ThemeUi.MakeDarkCheckBox("Tự động ghi khi phát hiện cuộc gọi");
        chkAutoRec.IsChecked = curSettings.AutoRecord;
        var chkRing = ThemeUi.MakeDarkCheckBox("Giữ 60 giây đệm trước khi bấm ghi");
        chkRing.IsChecked = curSettings.EnableRingBuffer;
        var chkBattery = ThemeUi.MakeDarkCheckBox("Tạm hoãn xử lý khi đang dùng pin");
        chkBattery.IsChecked = curSettings.PauseOnBattery;
        var chkLiveMic = ThemeUi.MakeDarkCheckBox("Nghe micro liên tục (họp trực tiếp)");
        chkLiveMic.IsChecked = curSettings.ContinuousMicListen;
        var chkStartup = ThemeUi.MakeDarkCheckBox("Tự khởi động cùng Windows (tự đồng bộ tiếp)");
        chkStartup.IsChecked = curSettings.StartWithWindows;

        var settingsSaved = new TextBlock { Text = "Đã lưu cài đặt.", FontSize = 11.2, Foreground = new SolidColorBrush(ThemeUi.AccentGreen), Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed };

        void SaveAudioSettings()
        {
            var micId = micCombo.SelectedValue as string;
            var sysId = sysCombo.SelectedValue as string;
            _app.SaveSettings(_getSettings() with
            {
                PreferredMicDeviceId = string.IsNullOrEmpty(micId) ? null : micId,
                PreferredRenderDeviceId = string.IsNullOrEmpty(sysId) ? null : sysId,
                DefaultMicEnabled = chkDefaultMic.IsChecked == true,
                AutoRecord = chkAutoRec.IsChecked == true,
                EnableRingBuffer = chkRing.IsChecked == true,
                PauseOnBattery = chkBattery.IsChecked == true,
                ContinuousMicListen = chkLiveMic.IsChecked == true,
                StartWithWindows = chkStartup.IsChecked == true
            });
            settingsSaved.Visibility = Visibility.Visible;
        }

        micCombo.SelectionChanged += (_, _) => SaveAudioSettings();
        sysCombo.SelectionChanged += (_, _) => SaveAudioSettings();
        chkDefaultMic.Click += (_, _) => SaveAudioSettings();
        chkAutoRec.Click += (_, _) => SaveAudioSettings();
        chkRing.Click += (_, _) => SaveAudioSettings();
        chkBattery.Click += (_, _) => SaveAudioSettings();
        chkLiveMic.Click += (_, _) => SaveAudioSettings();
        chkStartup.Click += (_, _) => SaveAudioSettings();

        audioSettingsContent.Children.Add(chkDefaultMic);
        audioSettingsContent.Children.Add(chkAutoRec);
        audioSettingsContent.Children.Add(chkRing);
        audioSettingsContent.Children.Add(chkBattery);
        audioSettingsContent.Children.Add(chkLiveMic);
        audioSettingsContent.Children.Add(chkStartup);
        audioSettingsContent.Children.Add(settingsSaved);

        body.Children.Add(ThemeUi.MakeCard(audioSettingsContent));

        // --- Card 4: Optional Secure Keys (Windows Credential Manager) ---
        var keysContent = new StackPanel();
        keysContent.Children.Add(new TextBlock
        {
            Text = "Khóa kết nối mở rộng (tùy chọn)",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(ThemeUi.TextPrimary),
            Margin = new Thickness(0, 0, 0, 3)
        });
        keysContent.Children.Add(new TextBlock
        {
            Text = "Được mã hóa an toàn ngay trên Windows.",
            FontSize = 11.2,
            Foreground = new SolidColorBrush(ThemeUi.TextMuted),
            Margin = new Thickness(0, 0, 0, 10)
        });

        var storeInit = new WindowsCredentialStore();
        var hasPrimaryInit = !string.IsNullOrWhiteSpace(storeInit.Get("GEMINI_API_KEY"));
        var hasBackupInit = !string.IsNullOrWhiteSpace(storeInit.Get("GROQ_API_KEY"));

        var keyPrimary = ThemeUi.MakePasswordBox();
        var keyBackup = ThemeUi.MakePasswordBox();
        var primaryLabel = new TextBlock
        {
            Text = hasPrimaryInit ? "Khóa dịch vụ chính (đã lưu trên máy)" : "Khóa dịch vụ chính",
            FontSize = 11.5,
            Foreground = new SolidColorBrush(hasPrimaryInit ? ThemeUi.AccentGreen : ThemeUi.TextMuted),
            Margin = new Thickness(0, 0, 0, 4)
        };
        var backupLabel = new TextBlock
        {
            Text = hasBackupInit ? "Khóa dịch vụ dự phòng (đã lưu trên máy)" : "Khóa dịch vụ dự phòng",
            FontSize = 11.5,
            Foreground = new SolidColorBrush(hasBackupInit ? ThemeUi.AccentGreen : ThemeUi.TextMuted),
            Margin = new Thickness(0, 9, 0, 4)
        };
        keysContent.Children.Add(primaryLabel);
        keysContent.Children.Add(keyPrimary);
        keysContent.Children.Add(backupLabel);
        keysContent.Children.Add(keyBackup);

        var saveStatus = new TextBlock { FontSize = 11.5, Foreground = new SolidColorBrush(ThemeUi.AccentGreen), Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed };
        var saveBtn = ThemeUi.MakeSecondaryButton("Lưu khóa bảo mật", height: 36);
        saveBtn.Margin = new Thickness(0, 12, 0, 0);
        saveBtn.Click += (_, _) =>
        {
            var store = new WindowsCredentialStore();
            var saved = false;
            if (!string.IsNullOrWhiteSpace(keyPrimary.Password))
            {
                store.Set("GEMINI_API_KEY", keyPrimary.Password.Trim());
                primaryLabel.Text = "Khóa dịch vụ chính (đã lưu trên máy)";
                primaryLabel.Foreground = new SolidColorBrush(ThemeUi.AccentGreen);
                saved = true;
            }
            if (!string.IsNullOrWhiteSpace(keyBackup.Password))
            {
                store.Set("GROQ_API_KEY", keyBackup.Password.Trim());
                backupLabel.Text = "Khóa dịch vụ dự phòng (đã lưu trên máy)";
                backupLabel.Foreground = new SolidColorBrush(ThemeUi.AccentGreen);
                saved = true;
            }
            keyPrimary.Clear();
            keyBackup.Clear();
            saveStatus.Text = saved ? "Đã lưu bảo mật trên máy." : "Chưa nhập khóa nào.";
            saveStatus.Foreground = new SolidColorBrush(saved ? ThemeUi.AccentGreen : ThemeUi.AccentAmber);
            saveStatus.Visibility = Visibility.Visible;
        };
        keysContent.Children.Add(saveBtn);
        keysContent.Children.Add(saveStatus);

        body.Children.Add(ThemeUi.MakeCard(keysContent, margin: new Thickness(0)));

        var scroller = new ScrollViewer
        {
            Content = body,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        scroller.Resources.Add(typeof(System.Windows.Controls.Primitives.ScrollBar), ThemeUi.MakeDarkScrollBarStyle());
        Content = ThemeUi.MakeWindowShell(this, scroller, "Sổ Họp");

        _meterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _meterTimer.Tick += (_, _) => UpdateMeters();
        _meterTimer.Start();
        _app.AccountChanged += OnAccountChanged;
        Closed += (_, _) =>
        {
            _meterTimer.Stop();
            _app.AccountChanged -= OnAccountChanged;
        };
        RefreshAccountCard();
        _ = _app.RefreshAccountAsync();
        UpdateMeters();
    }

    private void OnAccountChanged() => Dispatcher.BeginInvoke(RefreshAccountCard);

    private void RefreshAccountCard()
    {
        var acc = _app.CurrentAccount;
        var busy = _app.IsSigningIn;
        if (acc is not null)
        {
            _accountDot.Fill = new SolidColorBrush(ThemeUi.AccentGreen);
            _accountTitle.Text = string.IsNullOrWhiteSpace(acc.DisplayName) ? acc.Email : acc.DisplayName;
            _accountSub.Text = acc.Email;
            _googleSignInBtn.Content = busy ? "Đang mở trình duyệt..." : "Đổi tài khoản";
            _googleSignInBtn.IsEnabled = !busy;
            _signOutBtn.Visibility = Visibility.Visible;
            _signOutBtn.IsEnabled = !busy;
        }
        else
        {
            _accountDot.Fill = new SolidColorBrush(ThemeUi.AccentAmber);
            _accountTitle.Text = "Chưa đăng nhập";
            _accountSub.Text = "Đăng nhập Google để lưu và chia sẻ cuộc họp";
            _googleSignInBtn.Content = busy ? "Đang mở trình duyệt..." : "Đăng nhập Google";
            _googleSignInBtn.IsEnabled = !busy;
            _signOutBtn.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowFeedback(string text)
    {
        _toastFeedback.Text = text;
        _toastFeedback.Visibility = Visibility.Visible;
    }

    private void UpdateMeters()
    {
        var rec = _getRecorder();
        var recording = rec?.IsRecording == true;
        var pending = _app.PendingJobsCount;
        var micOn = recording ? rec!.IsMicEnabled : _getSettings().DefaultMicEnabled;
        var mode = recording ? (micOn ? "rec_on" : "rec_off") : pending > 0 ? $"pending_{pending}" : "idle";

        if (recording)
        {
            var ts = TimeSpan.FromMilliseconds(rec!.ElapsedMs);
            _statusText.Text = $"Đang ghi âm · {ts:hh\\:mm\\:ss}";
        }

        if (mode != _lastVisualMode)
        {
            _lastVisualMode = mode;
            if (recording)
            {
                _statusDot.Fill = new SolidColorBrush(ThemeUi.AccentRose);
                _statusDot.Effect = new DropShadowEffect { Color = ThemeUi.AccentRose, BlurRadius = 10, ShadowDepth = 0, Opacity = 0.85 };
                _statusSub.Text = micOn
                    ? "Phím tắt: Ctrl+Shift+M micro · Ctrl+Shift+B đánh dấu"
                    : "Micro đang tắt — bấm Mic: TẮT hoặc Ctrl+Shift+M để bật";
                _recordBtn.Content = "Dừng ghi âm";
                ThemeUi.ApplyPrimaryOrDanger(_recordBtn, isDanger: true);
                _meterTimer.Interval = TimeSpan.FromMilliseconds(120);
            }
            else if (pending > 0)
            {
                _statusDot.Fill = new SolidColorBrush(ThemeUi.AccentCyan);
                _statusDot.Effect = new DropShadowEffect { Color = ThemeUi.AccentCyan, BlurRadius = 10, ShadowDepth = 0, Opacity = 0.8 };
                _statusText.Text = $"Đang xử lý & tải lên ({pending})";
                _statusSub.Text = "Cuộc họp sẽ tự xuất hiện trên web ngay khi xử lý xong";
                _recordBtn.Content = "Bắt đầu ghi âm";
                ThemeUi.ApplyPrimaryOrDanger(_recordBtn, isDanger: false);
                _meterTimer.Interval = TimeSpan.FromMilliseconds(500);
            }
            else
            {
                _statusDot.Fill = new SolidColorBrush(ThemeUi.AccentGreen);
                _statusDot.Effect = new DropShadowEffect { Color = ThemeUi.AccentGreen, BlurRadius = 10, ShadowDepth = 0, Opacity = 0.7 };
                _statusText.Text = "Đang chờ cuộc họp";
                _statusSub.Text = "Tự nhắc khi phát hiện ứng dụng gọi thoại";
                _recordBtn.Content = "Bắt đầu ghi âm";
                ThemeUi.ApplyPrimaryOrDanger(_recordBtn, isDanger: false);
                _meterTimer.Interval = TimeSpan.FromMilliseconds(500);
            }
        }

        if (_lastMicOn != micOn)
        {
            _lastMicOn = micOn;
            _micPillText.Text = micOn ? "Micro: BẬT" : "Micro: TẮT";
            _micPillText.Foreground = new SolidColorBrush(micOn ? ThemeUi.AccentCyan : ThemeUi.TextMuted);
            _micPill.Background = new SolidColorBrush(micOn ? Color.FromArgb(46, 56, 189, 248) : Color.FromArgb(38, 148, 169, 255));
            _micPill.BorderBrush = new SolidColorBrush(micOn ? Color.FromArgb(120, 56, 189, 248) : Color.FromArgb(60, 148, 169, 255));
            _micPill.BorderThickness = new Thickness(1);
            _micBtn.Content = micOn ? "Mic: BẬT" : "Mic: TẮT";
            _micBtn.Foreground = new SolidColorBrush(micOn ? ThemeUi.AccentCyan : ThemeUi.TextMuted);
            _micBtn.BorderBrush = new SolidColorBrush(micOn ? Color.FromArgb(145, 56, 189, 248) : Color.FromArgb(80, 148, 169, 255));
        }

        if (recording)
        {
            var micTrackW = _micTrack.ActualWidth > 0 ? _micTrack.ActualWidth - 2 : 360;
            var sysTrackW = _sysTrack.ActualWidth > 0 ? _sysTrack.ActualWidth - 2 : 360;
            _micFill.Width = micOn ? Math.Clamp(rec!.CurrentMicPeak * 1.4, 0, 1) * micTrackW : 0;
            _sysFill.Width = Math.Clamp(rec!.CurrentSystemPeak * 1.4, 0, 1) * sysTrackW;
        }
        else if (_micFill.Width != 0 || _sysFill.Width != 0)
        {
            _micFill.Width = 0;
            _sysFill.Width = 0;
        }

        RefreshLocalPendingCard(recording);
    }

    private void RefreshLocalPendingCard(bool isRecordingNow)
    {
        var localJobs = _app.GetLocalPendingJobs()
            .Where(j => !(isRecordingNow && j.State == "recording"))
            .ToList();
        var progressById = new Dictionary<string, LocalProgressInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var j in localJobs)
        {
            var pPath = System.IO.Path.Combine(j.WorkDir, "out", "progress.json");
            if (System.IO.File.Exists(pPath))
            {
                try
                {
                    var p = System.Text.Json.JsonSerializer.Deserialize<LocalProgressInfo>(System.IO.File.ReadAllText(pPath));
                    if (p is not null) progressById[j.MeetingId] = p;
                }
                catch { }
            }
        }
        var snapshot = string.Join("|", localJobs.Select(j =>
        {
            progressById.TryGetValue(j.MeetingId, out var p);
            return $"{j.MeetingId}:{j.State}:{_app.PendingJobsCount}:{p?.Percent}:{p?.Label}";
        }));
        if (snapshot == _lastLocalSnapshot) return;
        _lastLocalSnapshot = snapshot;

        if (localJobs.Count == 0)
        {
            _localPendingCard.Visibility = Visibility.Collapsed;
            return;
        }

        _localPendingList.Children.Clear();
        foreach (var j in localJobs)
        {
            var dur = TimeSpan.FromMilliseconds(Math.Max(0, j.DurationMs));
            var durStr = dur.TotalHours >= 1 ? dur.ToString(@"hh\:mm\:ss") : dur.ToString(@"mm\:ss");
            progressById.TryGetValue(j.MeetingId, out var prog);
            var stateLabel = !string.IsNullOrWhiteSpace(prog?.Label)
                ? $"{prog.Label} ({prog.Percent}%)"
                : j.State switch
                {
                    "deferred_battery" => "Chờ cắm sạc để xử lý",
                    "retry_needed" => "Chưa tải lên được — bấm Xử lý & tải lại",
                    _ => _app.PendingJobsCount > 0 ? "Đang xử lý & tải lên..." : "Đang chờ xử lý"
                };
            var row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var info = new StackPanel();
            info.Children.Add(new TextBlock
            {
                Text = $"{j.Title} ({durStr})",
                FontSize = 12.2,
                FontWeight = FontWeights.Medium,
                Foreground = new SolidColorBrush(ThemeUi.TextPrimary),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            info.Children.Add(new TextBlock
            {
                Text = stateLabel,
                FontSize = 11,
                Foreground = new SolidColorBrush(j.State == "retry_needed" ? ThemeUi.AccentAmber : ThemeUi.TextMuted)
            });
            row.Children.Add(info);

            var openDirBtn = ThemeUi.MakeGhostButton("Thư mục", height: 26);
            openDirBtn.FontSize = 11;
            openDirBtn.Padding = new Thickness(8, 0, 8, 0);
            openDirBtn.VerticalAlignment = VerticalAlignment.Center;
            openDirBtn.Click += (_, _) =>
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", j.WorkDir) { UseShellExecute = true }); }
                catch { /* ignore */ }
            };
            Grid.SetColumn(openDirBtn, 1);
            row.Children.Add(openDirBtn);
            _localPendingList.Children.Add(row);
        }
        _localPendingCard.Visibility = Visibility.Visible;
    }

    private sealed record DeviceOption(string Id, string Label)
    {
        public override string ToString() => Label;
    }
}
