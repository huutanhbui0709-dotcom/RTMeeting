using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Forms;
using RTMeeting.Audio;
using RTMeeting.Core;
using Application = System.Windows.Application;

namespace RTMeeting.Tray;

public partial class App : Application
{
    private const int HotkeyToggleMic = 9001;
    private const int HotkeyBookmark = 9002;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;

    private Mutex? _singleInstance;
    private NotifyIcon? _trayIcon;
    private Icon? _idleIcon;
    private Icon? _recordingIcon;
    private System.Windows.Interop.HwndSource? _hotkeySource;
    private AudioSessionMonitor? _sessionMonitor;
    private DualChannelRecorder? _recorder;
    private LocalQueueStore? _queue;
    private ManagementWindow? _window;
    private MiniControlBarWindow? _miniBar;
    private RecordPromptWindow? _activePrompt;
    private TrayMenuWindow? _trayMenu;
    private LocalBridgeServer? _localBridge;
    private double? _lastBarLeft;
    private double? _lastBarTop;
    private MeetingJob? _currentJob;
    private CaptureSettings _settings = new();
    private string _appDataDir = "";
    private string _settingsPath = "";
    private readonly HashSet<string> _ignoredApps = new(StringComparer.OrdinalIgnoreCase);
    private const string CloudBaseUrl = "https://rtmeeting.samnach52.workers.dev";
    private readonly Queue<(string MeetingId, string JobPath, Process? ExistingProcess)> _workerQueue = new();
    private readonly HashSet<string> _enqueuedIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _workerLock = new();
    private bool _workerRunning;
    private Process? _liveWorkerProcess;
    private string? _liveReadyListPath;
    private readonly object _liveLogLock = new();
    private CancellationTokenSource? _signInCts;

    public SignedInAccount? CurrentAccount { get; private set; }
    public bool IsSigningIn { get; private set; }
    public event Action? AccountChanged;

    public bool IsRecordingNow => _recorder?.IsRecording == true;

    public int PendingJobsCount
    {
        get { lock (_workerLock) return _workerQueue.Count + (_workerRunning ? 1 : 0); }
    }

    public List<MeetingJob> GetLocalPendingJobs()
    {
        try
        {
            if (_queue is null) return [];
            return _queue.ListPendingJobs()
                .Where(j => Directory.Exists(j.WorkDir) && Directory.GetFiles(j.WorkDir, "*.wav").Length > 0)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    public void RetryPendingJobs()
    {
        RecoverPendingJobsOnStartup();
        UpdateTrayState();
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _singleInstance = new Mutex(true, "Local\\RTMeetingTraySingleton", out var createdNew);
        if (!createdNew)
        {
            Shutdown();
            return;
        }

        _appDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RTMeeting");
        Directory.CreateDirectory(_appDataDir);
        DispatcherUnhandledException += (_, args) =>
        {
            try
            {
                File.AppendAllText(Path.Combine(_appDataDir, "tray.log"),
                    $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] UI Error: {args.Exception}{Environment.NewLine}");
            }
            catch { /* ignore */ }
        };
        _settingsPath = Path.Combine(_appDataDir, "settings.json");
        LoadSettings();
        SyncWindowsStartup(_settings.StartWithWindows);

        _queue = new LocalQueueStore(Path.Combine(_appDataDir, "queue.db"));
        _localBridge = new LocalBridgeServer(this, LogTray);
        _localBridge.Start();
        SetupTrayIcon();
        SetupGlobalHotkeys();
        SetupAudioMonitor();
        RecoverPendingJobsOnStartup();
        _ = RefreshAccountAsync();

        // First-run onboarding on a teammate's new PC: open management dialog immediately if not signed in yet
        if (string.IsNullOrWhiteSpace(new WindowsCredentialStore().Get("CLOUD_SESSION_TOKEN")))
        {
            Dispatcher.BeginInvoke(OpenWindow);
        }
    }

    public async Task RefreshAccountAsync()
    {
        var acc = await DesktopGoogleAuth.FetchCurrentAccountAsync(CloudBaseUrl);
        Dispatcher.BeginInvoke(() =>
        {
            CurrentAccount = acc;
            AccountChanged?.Invoke();
        });
    }

    public async Task<(bool Ok, string Message)> SignInWithGoogleAsync()
    {
        try { _signInCts?.Cancel(); } catch { }
        _signInCts?.Dispose();
        _signInCts = new CancellationTokenSource();
        var ct = _signInCts.Token;

        IsSigningIn = true;
        Dispatcher.BeginInvoke(() => AccountChanged?.Invoke());
        try
        {
            var acc = await DesktopGoogleAuth.SignInAsync(CloudBaseUrl, ct);
            CurrentAccount = acc;
            IsSigningIn = false;
            Dispatcher.BeginInvoke(() =>
            {
                AccountChanged?.Invoke();
                _trayIcon?.ShowBalloonTip(3500, "Sổ Họp", $"Đã đăng nhập: {acc.DisplayName} ({acc.Email})", ToolTipIcon.Info);
            });
            return (true, $"Đã đăng nhập {acc.Email}");
        }
        catch (OperationCanceledException)
        {
            IsSigningIn = false;
            Dispatcher.BeginInvoke(() => AccountChanged?.Invoke());
            return (false, "Đã hủy hoặc hết thời gian chờ đăng nhập.");
        }
        catch (Exception ex)
        {
            LogTray($"SignInWithGoogleAsync error: {ex.Message}");
            IsSigningIn = false;
            Dispatcher.BeginInvoke(() => AccountChanged?.Invoke());
            return (false, ex.Message);
        }
    }

    public async Task SignOutAsync()
    {
        await DesktopGoogleAuth.SignOutAsync(CloudBaseUrl);
        CurrentAccount = null;
        Dispatcher.BeginInvoke(() =>
        {
            AccountChanged?.Invoke();
            _trayIcon?.ShowBalloonTip(3000, "Sổ Họp", "Đã đăng xuất khỏi tài khoản trên máy này.", ToolTipIcon.Info);
        });
    }

    private void SetupGlobalHotkeys()
    {
        if (!OperatingSystem.IsWindows()) return;
        var parameters = new System.Windows.Interop.HwndSourceParameters("RTMeetingHotkeys")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };
        _hotkeySource = new System.Windows.Interop.HwndSource(parameters);
        _hotkeySource.AddHook(HotkeyWndProc);
        // Ctrl+Shift+M = Toggle mic, Ctrl+Shift+B = Add bookmark
        RegisterHotKey(_hotkeySource.Handle, HotkeyToggleMic, ModControl | ModShift, 0x4D);
        RegisterHotKey(_hotkeySource.Handle, HotkeyBookmark, ModControl | ModShift, 0x42);
    }

    private IntPtr HotkeyWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WmHotkey = 0x0312;
        const int WmAppOpenWindow = 0x8001;
        const int WmAppShowMenu = 0x8002;
        const int WmAppCloseUi = 0x8003;
        if (msg == WmHotkey)
        {
            var id = wParam.ToInt32();
            if (id == HotkeyToggleMic) { ToggleMic(); handled = true; }
            else if (id == HotkeyBookmark) { _recorder?.AddBookmark(); handled = true; }
        }
        else if (msg == WmAppOpenWindow) { OpenWindow(); handled = true; }
        else if (msg == WmAppShowMenu)
        {
            var pt = System.Windows.Forms.Control.MousePosition;
            ShowTrayMenuAt(pt.X, pt.Y);
            handled = true;
        }
        else if (msg == WmAppCloseUi)
        {
            _trayMenu?.SafeClose();
            _window?.Close();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void LogTray(string msg)
    {
        try
        {
            File.AppendAllText(Path.Combine(_appDataDir, "tray.log"),
                $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] {msg}{Environment.NewLine}");
        }
        catch { /* ignore */ }
    }

    private void LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                _settings = JsonSerializer.Deserialize<CaptureSettings>(File.ReadAllText(_settingsPath)) ?? new CaptureSettings();
            }
        }
        catch
        {
            _settings = new CaptureSettings();
        }
    }

    public void SaveSettings(CaptureSettings next)
    {
        _settings = next;
        File.WriteAllText(_settingsPath, JsonSerializer.Serialize(next, new JsonSerializerOptions { WriteIndented = true }));
        SyncWindowsStartup(next.StartWithWindows);
    }

    private void SyncWindowsStartup(bool enable)
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !exePath.EndsWith("RTMeeting.Tray.exe", StringComparison.OrdinalIgnoreCase))
                return;

            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (key is null) return;

            const string valueName = "RTMeeting";
            if (enable)
            {
                var desired = $"\"{exePath}\"";
                if (!string.Equals(key.GetValue(valueName) as string, desired, StringComparison.OrdinalIgnoreCase))
                {
                    key.SetValue(valueName, desired);
                }
            }
            else if (key.GetValue(valueName) is not null)
            {
                key.DeleteValue(valueName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            LogTray($"SyncWindowsStartup warning: {ex.Message}");
        }
    }

    private void SetupTrayIcon()
    {
        var idlePath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
        var recPath = Path.Combine(AppContext.BaseDirectory, "Assets", "recording.ico");
        if (File.Exists(idlePath)) _idleIcon = new Icon(idlePath);
        if (File.Exists(recPath)) _recordingIcon = new Icon(recPath);

        // No WinForms ContextMenuStrip (which traps focus & sticks open in WPF apps);
        // handle single Left-click (works reliably in Windows 11 overflow flyout!) and
        // Right-click (opens native dark-glass WPF TrayMenuWindow after overflow flyout settles).
        _trayIcon = new NotifyIcon
        {
            Icon = _idleIcon ?? SystemIcons.Application,
            Text = "Sổ Họp — Đang chờ",
            Visible = true
        };
        _trayIcon.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                Dispatcher.BeginInvoke(OpenWindow);
            }
            else if (e.Button == MouseButtons.Right)
            {
                var pt = System.Windows.Forms.Control.MousePosition;
                Dispatcher.BeginInvoke(() => ScheduleTrayMenu(pt.X, pt.Y));
            }
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.BeginInvoke(OpenWindow);
    }

    private void ScheduleTrayMenu(int screenX, int screenY)
    {
        // Brief 70ms delay lets Windows 11's tray overflow flyout finish closing before showing our WPF menu
        var delay = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(70) };
        delay.Tick += (_, _) =>
        {
            delay.Stop();
            ShowTrayMenuAt(screenX, screenY);
        };
        delay.Start();
    }

    private void ShowTrayMenuAt(int screenX, int screenY)
    {
        try
        {
            _trayMenu?.SafeClose();
            var recording = _recorder?.IsRecording == true;
            var micOn = recording ? _recorder!.IsMicEnabled : _settings.DefaultMicEnabled;
            _trayMenu = new TrayMenuWindow(
                isRecording: recording,
                micOn: micOn,
                pendingJobs: PendingJobsCount,
                accountLabel: CurrentAccount is not null ? CurrentAccount.DisplayName : null,
                anchorScreenX: screenX,
                anchorScreenY: screenY,
                onOpenWindow: OpenWindow,
                onOpenWeb: () => _ = OpenWebDashboardAsync(),
                onSignIn: () => _ = SignInWithGoogleAsync(),
                onToggleRecord: ToggleRecording,
                onToggleMic: ToggleMic,
                onBookmark: () => _recorder?.AddBookmark(),
                onExit: ExitApp);
            _trayMenu.Closed += (_, _) => _trayMenu = null;
            _trayMenu.Show();
        }
        catch (Exception ex)
        {
            LogTray($"ShowTrayMenuAt error: {ex}");
        }
    }

    private void SetupAudioMonitor()
    {
        _sessionMonitor = new AudioSessionMonitor(_settings.AllowApps, _settings.BlockApps);
        _sessionMonitor.MeetingSessionStarted += session => Dispatcher.BeginInvoke(() => OnMeetingDetected(session));
        _sessionMonitor.MeetingSessionEnded += pid => Dispatcher.BeginInvoke(() => OnSessionEnded(pid));
        _sessionMonitor.Start();
    }

    private void OnMeetingDetected(DetectedAudioSession session)
    {
        if (_recorder?.IsRecording == true || _ignoredApps.Contains(session.ProcessName)) return;

        if (_settings.AutoRecord)
        {
            var micPref = _settings.AppMicPreferences?.GetValueOrDefault(session.ProcessName, _settings.DefaultMicEnabled)
                ?? _settings.DefaultMicEnabled;
            StartRecording(micPref, isConfidential: false, session.ProcessId, session.ProcessName);
            return;
        }

        // Prevent duplicate stacked prompts
        if (_activePrompt is not null)
        {
            _activePrompt.Activate();
            return;
        }

        var prompt = new RecordPromptWindow(session.ProcessName);
        _activePrompt = prompt;
        prompt.Closed += (_, _) => { if (ReferenceEquals(_activePrompt, prompt)) _activePrompt = null; };
        prompt.ActionChosen += choice =>
        {
            switch (choice)
            {
                case RecordPromptChoice.RecordBoth:
                    RememberAppMic(session.ProcessName, true);
                    StartRecording(enableMic: true, isConfidential: prompt.IsConfidential, session.ProcessId, session.ProcessName);
                    break;
                case RecordPromptChoice.RecordSystemOnly:
                    RememberAppMic(session.ProcessName, false);
                    StartRecording(enableMic: false, isConfidential: prompt.IsConfidential, session.ProcessId, session.ProcessName);
                    break;
                case RecordPromptChoice.NeverAskForApp:
                    _ignoredApps.Add(session.ProcessName);
                    break;
                case RecordPromptChoice.Ignore:
                default:
                    break;
            }
        };
        prompt.Show();
        prompt.Activate();
    }

    private void OnSessionEnded(uint pid)
    {
        if (_recorder?.IsRecording == true && _trayIcon is not null)
        {
            _trayIcon.ShowBalloonTip(5000, "Sổ Họp", "Cuộc họp dường như đã kết thúc. Bạn có muốn dừng ghi âm không?", ToolTipIcon.Info);
        }
    }

    private void RememberAppMic(string appName, bool micEnabled)
    {
        var prefs = _settings.AppMicPreferences ?? new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        prefs[appName] = micEnabled;
        SaveSettings(_settings with { AppMicPreferences = prefs });
    }

    public void StartRecording(bool enableMic, bool isConfidential, uint? targetPid = null, string? appName = null)
    {
        if (_recorder?.IsRecording == true) return;
        _activePrompt?.Close();
        _activePrompt = null;
        _trayMenu?.SafeClose();
        var meetingId = Guid.NewGuid().ToString();
        var workDir = Path.Combine(_appDataDir, "recordings", meetingId);
        Directory.CreateDirectory(workDir);
        var outDir = Path.Combine(workDir, "out");
        Directory.CreateDirectory(outDir);
        _liveReadyListPath = Path.Combine(outDir, "live_chunks_ready.jsonl");

        _recorder = new DualChannelRecorder(workDir);
        _recorder.HealthAlert += alert => Dispatcher.BeginInvoke(() =>
            _trayIcon?.ShowBalloonTip(4000, "Sổ Họp", alert.Message, ToolTipIcon.Warning));
        _recorder.ChunkClosed += OnLiveChunkClosed;
        _recorder.Start(
            enableMic,
            _settings.EnableRingBuffer,
            targetPid,
            _settings.PreferredMicDeviceId,
            _settings.PreferredRenderDeviceId);

        var nowLocal = DateTimeOffset.Now;
        _currentJob = new MeetingJob(
            MeetingId: meetingId,
            Title: $"Cuộc họp {nowLocal:dd/MM/yyyy HH:mm}" + (appName is not null ? $" ({appName})" : ""),
            MeetingDateIso: nowLocal.ToString("yyyy-MM-dd"),
            StartedAtUtc: DateTimeOffset.UtcNow.ToString("O"),
            MeetingType: "general",
            IsConfidential: isConfidential,
            ConsentConfirmedAtUtc: null,
            ConsentChannel: null,
            MicEnabledAny: enableMic,
            DurationMs: 0,
            WorkDir: workDir,
            MicActiveSpans: [],
            Bookmarks: [],
            State: "recording");
        _queue?.UpsertJob(_currentJob);
        var initialJobPath = Path.Combine(workDir, "job.json");
        File.WriteAllText(initialJobPath, JsonSerializer.Serialize(_currentJob));

        // Launch lightweight cloud-only live 5-min pipeline worker (auto-disabled for Confidential meetings)
        if (!isConfidential)
        {
            TryStartLiveWorker(initialJobPath);
        }

        ShowMiniBar();
        UpdateTrayState();
    }

    private void OnLiveChunkClosed(ClosedAudioChunk chunk)
    {
        var listPath = _liveReadyListPath;
        if (string.IsNullOrEmpty(listPath)) return;
        try
        {
            var line = JsonSerializer.Serialize(new
            {
                chunk.Channel,
                chunk.ChunkIndex,
                chunk.StartMs,
                chunk.EndMs,
                chunk.FilePath,
                chunk.HardCut
            });
            lock (_liveLogLock)
            {
                File.AppendAllText(listPath, line + Environment.NewLine, System.Text.Encoding.UTF8);
            }
        }
        catch (Exception ex)
        {
            LogTray($"OnLiveChunkClosed write failed: {ex.Message}");
        }
    }

    private void TryStartLiveWorker(string jobPath)
    {
        try
        {
            var workerExe = Path.Combine(AppContext.BaseDirectory, "RTMeeting.Worker.exe");
            if (!File.Exists(workerExe)) return;
            var psi = new ProcessStartInfo(workerExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("--live");
            psi.ArgumentList.Add("--job");
            psi.ArgumentList.Add(jobPath);
            if (!_settings.PauseOnBattery) psi.ArgumentList.Add("--ignore-battery");
            _liveWorkerProcess = Process.Start(psi);
        }
        catch (Exception ex)
        {
            LogTray($"Live worker launch warning: {ex.Message}");
            _liveWorkerProcess = null;
        }
    }

    public void StopRecording()
    {
        if (_recorder is null || !_recorder.IsRecording || _currentJob is null) return;
        CloseMiniBar();
        _recorder.Stop();

        var completedJob = _currentJob with
        {
            DurationMs = _recorder.ElapsedMs,
            MicActiveSpans = [.. _recorder.MicActiveSpans],
            Bookmarks = [.. _recorder.Bookmarks],
            State = "pending_worker"
        };
        _recorder.Dispose();
        _recorder = null;
        _currentJob = null;

        _queue?.UpsertJob(completedJob);
        var jobPath = Path.Combine(completedJob.WorkDir, "job.json");
        File.WriteAllText(jobPath, JsonSerializer.Serialize(completedJob));

        // Signal live worker (if running) that final chunk is closed and finalized job.json is ready
        try
        {
            var stopFlag = Path.Combine(completedJob.WorkDir, "out", "recording_stopped.flag");
            Directory.CreateDirectory(Path.GetDirectoryName(stopFlag)!);
            File.WriteAllText(stopFlag, DateTimeOffset.UtcNow.ToString("O"));
        }
        catch { }

        Process? liveProc = null;
        if (_liveWorkerProcess is not null)
        {
            try
            {
                if (!_liveWorkerProcess.HasExited) liveProc = _liveWorkerProcess;
                else _liveWorkerProcess.Dispose();
            }
            catch { }
            _liveWorkerProcess = null;
        }
        _liveReadyListPath = null;

        EnqueueWorkerJob(completedJob.MeetingId, jobPath, showQueuedNotice: true, existingProcess: liveProc);
        UpdateTrayState();
    }

    private void RecoverPendingJobsOnStartup()
    {
        try
        {
            if (_queue is not null)
            {
                foreach (var pending in _queue.ListPendingJobs())
                {
                    if (!Directory.Exists(pending.WorkDir) ||
                        Directory.GetFiles(pending.WorkDir, "*.wav").Length == 0)
                    {
                        _queue.MarkJobState(pending.MeetingId, "completed");
                        continue;
                    }
                    var jobPath = Path.Combine(pending.WorkDir, "job.json");
                    var recovered = pending;
                    if (recovered.DurationMs <= 0)
                    {
                        var maxBytes = Directory.GetFiles(pending.WorkDir, "*.wav").Sum(f => new FileInfo(f).Length);
                        var estMs = Math.Max(1000, maxBytes * 1000L / (AudioUtils.TargetSampleRate * 2 * 2));
                        recovered = recovered with { DurationMs = estMs, State = "pending_worker" };
                    }
                    if (!File.Exists(jobPath))
                    {
                        File.WriteAllText(jobPath, JsonSerializer.Serialize(recovered));
                    }
                    EnqueueWorkerJob(recovered.MeetingId, jobPath, showQueuedNotice: false);
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Tray] Recovery scan error: {ex.Message}");
        }
    }

    private void EnqueueWorkerJob(string meetingId, string jobPath, bool showQueuedNotice, Process? existingProcess = null)
    {
        var workerExe = Path.Combine(AppContext.BaseDirectory, "RTMeeting.Worker.exe");
        if (existingProcess is null && !File.Exists(workerExe))
        {
            Console.WriteLine($"[Tray] Worker executable not found beside tray app; job queued at {jobPath}");
            return;
        }

        var shouldStart = false;
        lock (_workerLock)
        {
            if (!_enqueuedIds.Add(meetingId)) return;
            _workerQueue.Enqueue((meetingId, jobPath, existingProcess));
            if (!_workerRunning)
            {
                _workerRunning = true;
                shouldStart = true;
            }
        }

        if (showQueuedNotice)
        {
            _trayIcon?.ShowBalloonTip(3500, "Sổ Họp", "Đã lưu đoạn ghi âm. Đang hoàn tất xử lý và đồng bộ...", ToolTipIcon.Info);
        }

        if (shouldStart)
        {
            _ = Task.Run(RunWorkerQueueAsync);
        }
    }

    private async Task RunWorkerQueueAsync()
    {
        var workerExe = Path.Combine(AppContext.BaseDirectory, "RTMeeting.Worker.exe");
        while (true)
        {
            (string MeetingId, string JobPath, Process? ExistingProcess) next;
            var queueEmpty = false;
            lock (_workerLock)
            {
                if (_workerQueue.Count == 0)
                {
                    _workerRunning = false;
                    queueEmpty = true;
                    next = default;
                }
                else
                {
                    next = _workerQueue.Dequeue();
                }
            }
            if (queueEmpty)
            {
                // NEVER call Dispatcher.Invoke while holding _workerLock (UpdateTrayState reads PendingJobsCount -> lock(_workerLock)!)
                Dispatcher.BeginInvoke(UpdateTrayState);
                return;
            }

            Dispatcher.BeginInvoke(UpdateTrayState);
            var exitCode = -1;
            try
            {
                Process? proc = next.ExistingProcess;
                if (proc is null)
                {
                    var psi = new ProcessStartInfo(workerExe)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    psi.ArgumentList.Add("--job");
                    psi.ArgumentList.Add(next.JobPath);
                    if (!_settings.PauseOnBattery) psi.ArgumentList.Add("--ignore-battery");
                    proc = Process.Start(psi);
                }

                if (proc is not null)
                {
                    using (proc)
                    {
                        await proc.WaitForExitAsync();
                        exitCode = proc.ExitCode;
                    }
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Tray] Worker launch error: {ex.Message}");
            }

            lock (_workerLock) { _enqueuedIds.Remove(next.MeetingId); }

            Dispatcher.BeginInvoke(() =>
            {
                if (exitCode == 0)
                {
                    _queue?.MarkJobState(next.MeetingId, "completed");
                    _trayIcon?.ShowBalloonTip(4000, "Sổ Họp", "Đã xử lý và lưu cuộc họp lên web thành công.", ToolTipIcon.Info);
                }
                else if (exitCode == 75)
                {
                    _queue?.MarkJobState(next.MeetingId, "deferred_battery");
                    _trayIcon?.ShowBalloonTip(4500, "Sổ Họp", "Đang dùng pin — bản ghi đã lưu an toàn trên máy và sẽ tự xử lý khi cắm sạc.", ToolTipIcon.Info);
                }
                else
                {
                    _queue?.MarkJobState(next.MeetingId, "retry_needed", $"exit={exitCode}");
                    _trayIcon?.ShowBalloonTip(4500, "Sổ Họp", "Bản ghi đã lưu an toàn trên máy nhưng chưa tải lên được.", ToolTipIcon.Warning);
                }
                UpdateTrayState();
            });
        }
    }

    private void ToggleRecording()
    {
        if (_recorder?.IsRecording == true) StopRecording();
        else StartRecording(_settings.DefaultMicEnabled, isConfidential: false);
    }

    public void ToggleMic()
    {
        if (_recorder?.IsRecording == true)
        {
            var next = !_recorder.IsMicEnabled;
            _recorder.SetMicEnabled(next);
            if (_currentJob is not null && next) _currentJob = _currentJob with { MicEnabledAny = true };
        }
        else
        {
            SaveSettings(_settings with { DefaultMicEnabled = !_settings.DefaultMicEnabled });
        }
        UpdateTrayState();
    }

    private void UpdateTrayState()
    {
        var recording = _recorder?.IsRecording == true;
        var micOn = recording ? _recorder!.IsMicEnabled : _settings.DefaultMicEnabled;
        if (_trayIcon is not null)
        {
            var pending = PendingJobsCount;
            _trayIcon.Icon = recording ? (_recordingIcon ?? _idleIcon ?? SystemIcons.Application) : (_idleIcon ?? SystemIcons.Application);
            _trayIcon.Text = recording
                ? $"Sổ Họp — Đang ghi (Mic: {(micOn ? "BẬT" : "TẮT")})"
                : pending > 0
                    ? $"Sổ Họp — Đang xử lý {pending} bản ghi..."
                    : "Sổ Họp — Đang chờ";
        }
    }

    public async Task OpenWebDashboardAsync()
    {
        // Pass local bridge pairing token ONLY via URL #hash (never transmitted to Cloudflare servers)
        var localHash = _localBridge is { IsRunning: true }
            ? $"#local_token={Uri.EscapeDataString(_localBridge.Token)}&local_port={_localBridge.Port}"
            : "";
        try
        {
            var token = new WindowsCredentialStore().Get("CLOUD_SESSION_TOKEN");
            if (!string.IsNullOrWhiteSpace(token))
            {
                using var http = AudioUtils.CreatePreferredIpv4HttpClient(TimeSpan.FromSeconds(10));
                http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
                using var resp = await http.PostAsync($"{CloudBaseUrl}/api/auth/web-ticket", null);
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                    var url = doc.RootElement.GetProperty("url").GetString();
                    if (!string.IsNullOrWhiteSpace(url))
                    {
                        Process.Start(new ProcessStartInfo(url + localHash) { UseShellExecute = true });
                        return;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Web ticket error: {ex.Message}");
        }
        Process.Start(new ProcessStartInfo(CloudBaseUrl + localHash) { UseShellExecute = true });
    }

    private void ShowMiniBar()
    {
        if (_miniBar is not null)
        {
            _miniBar.Activate();
            return;
        }
        _miniBar = new MiniControlBarWindow(this, () => _recorder, _lastBarLeft, _lastBarTop);
        _miniBar.Closed += (_, _) =>
        {
            if (_miniBar is not null)
            {
                _lastBarLeft = _miniBar.Left;
                _lastBarTop = _miniBar.Top;
            }
            _miniBar = null;
        };
        _miniBar.Show();
    }

    private void CloseMiniBar()
    {
        if (_miniBar is null) return;
        _lastBarLeft = _miniBar.Left;
        _lastBarTop = _miniBar.Top;
        _miniBar.Close();
        _miniBar = null;
    }

    public void OpenWindowFromBar() => OpenWindow();

    private void OpenWindow()
    {
        try
        {
            _trayMenu?.SafeClose();
            if (_window is null)
            {
                _window = new ManagementWindow(this, () => _recorder, () => _settings);
                // Close completely on dismiss & gently reclaim WPF visual memory to stay under 150 MB RAM idle
                _window.Closed += (_, _) =>
                {
                    _window = null;
                    GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
                };
                _window.Show();
            }
            if (_window.WindowState == WindowState.Minimized)
            {
                _window.WindowState = WindowState.Normal;
            }
            // Reliably raise above other apps (including after clicking Windows 11 tray overflow flyout)
            _window.Topmost = true;
            _window.Topmost = false;
            var hwnd = new System.Windows.Interop.WindowInteropHelper(_window).Handle;
            if (hwnd != IntPtr.Zero) SetForegroundWindow(hwnd);
            _window.Activate();
            _window.Focus();
        }
        catch (Exception ex)
        {
            LogTray($"OpenWindow error: {ex}");
        }
    }

    private void ExitApp()
    {
        _trayMenu?.SafeClose();
        _activePrompt?.Close();
        CloseMiniBar();
        _window?.Close();
        if (_recorder?.IsRecording == true) StopRecording();
        if (_hotkeySource is not null)
        {
            UnregisterHotKey(_hotkeySource.Handle, HotkeyToggleMic);
            UnregisterHotKey(_hotkeySource.Handle, HotkeyBookmark);
            _hotkeySource.RemoveHook(HotkeyWndProc);
            _hotkeySource.Dispose();
            _hotkeySource = null;
        }
        try
        {
            if (_liveWorkerProcess is not null && !_liveWorkerProcess.HasExited)
            {
                _liveWorkerProcess.Kill(entireProcessTree: true);
            }
            _liveWorkerProcess?.Dispose();
        }
        catch { }
        _sessionMonitor?.Dispose();
        _localBridge?.Dispose();
        _queue?.Dispose();
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        _idleIcon?.Dispose();
        _recordingIcon?.Dispose();
        _singleInstance?.Dispose();
        Shutdown();
    }

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
