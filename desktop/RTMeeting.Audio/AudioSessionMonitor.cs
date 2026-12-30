using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace RTMeeting.Audio;

public sealed record DetectedAudioSession(uint ProcessId, string ProcessName, string EndpointType);

/// <summary>
/// Event-driven Layer-(a) meeting detector: listens to audio sessions on the default capture
/// endpoint WITHOUT opening a capture stream (so Windows mic indicator never turns on!).
/// Also checks optional allowlist/blocklist so music/video apps never trigger prompts.
/// </summary>
public sealed class AudioSessionMonitor : IDisposable
{
    private static readonly string[] DefaultMeetingApps =
    [
        "ms-teams", "teams", "zoom", "zalo", "chrome", "msedge", "firefox", "brave", "webex", "slack", "discord"
    ];

    private readonly MMDeviceEnumerator _enumerator = new();
    private MMDevice? _captureDevice;
    private AudioSessionManager? _captureManager;
    private readonly List<string> _allowApps;
    private readonly List<string> _blockApps;
    private readonly HashSet<uint> _activePids = [];

    public event Action<DetectedAudioSession>? MeetingSessionStarted;
    public event Action<uint>? MeetingSessionEnded;

    public AudioSessionMonitor(IEnumerable<string>? allowApps = null, IEnumerable<string>? blockApps = null)
    {
        _allowApps = (allowApps ?? DefaultMeetingApps).Select(a => a.ToLowerInvariant()).ToList();
        _blockApps = (blockApps ?? []).Select(b => b.ToLowerInvariant()).ToList();
    }

    public void Start()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            _captureDevice = _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
            _captureManager = _captureDevice.AudioSessionManager;
            _captureManager.OnSessionCreated += OnSessionCreated;
            ScanCurrentSessions();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"AudioSessionMonitor start error: {ex.Message}");
        }
    }

    private void OnSessionCreated(object sender, IAudioSessionControl newSession)
    {
        try
        {
            var ctrl = new AudioSessionControl(newSession);
            InspectSession(ctrl);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"AudioSessionMonitor OnSessionCreated error: {ex.Message}");
        }
    }

    public void ScanCurrentSessions()
    {
        if (_captureManager is null) return;
        _captureManager.RefreshSessions();
        var sessions = _captureManager.Sessions;
        for (var i = 0; i < sessions.Count; i++)
        {
            InspectSession(sessions[i]);
        }
    }

    private void InspectSession(AudioSessionControl ctrl)
    {
        var pid = ctrl.GetProcessID;
        if (pid == 0 || pid == (uint)Environment.ProcessId) return;

        string procName;
        try
        {
            procName = Process.GetProcessById((int)pid).ProcessName.ToLowerInvariant();
        }
        catch
        {
            return;
        }

        if (_blockApps.Any(b => procName.Contains(b))) return;
        if (_allowApps.Count > 0 && !_allowApps.Any(a => procName.Contains(a))) return;

        if (ctrl.State == AudioSessionState.AudioSessionStateActive && _activePids.Add(pid))
        {
            MeetingSessionStarted?.Invoke(new DetectedAudioSession(pid, procName, "capture"));
        }

        ctrl.RegisterEventClient(new SessionStateWatcher(pid, procName,
            onActive: () =>
            {
                if (_activePids.Add(pid))
                    MeetingSessionStarted?.Invoke(new DetectedAudioSession(pid, procName, "capture"));
            },
            onInactive: () =>
            {
                if (_activePids.Remove(pid))
                    MeetingSessionEnded?.Invoke(pid);
            }));
    }

    public void Dispose()
    {
        if (_captureManager is not null)
        {
            _captureManager.OnSessionCreated -= OnSessionCreated;
        }
        _captureDevice?.Dispose();
        _enumerator.Dispose();
    }

    private sealed class SessionStateWatcher(uint pid, string name, Action onActive, Action onInactive)
        : IAudioSessionEventsHandler
    {
        private readonly uint _pid = pid;
        private readonly string _name = name;

        public void OnVolumeChanged(float volume, bool isMuted) { }
        public void OnDisplayNameChanged(string displayName) { }
        public void OnIconPathChanged(string iconPath) { }
        public void OnChannelVolumeChanged(uint channelCount, nint newVolumes, uint channelIndex) { }
        public void OnGroupingParamChanged(ref Guid groupingId) { }

        public void OnStateChanged(AudioSessionState state)
        {
            Console.WriteLine($"[AudioSession] {_name}({ _pid }) -> {state}");
            if (state == AudioSessionState.AudioSessionStateActive) onActive();
            else onInactive();
        }

        public void OnSessionDisconnected(AudioSessionDisconnectReason disconnectReason) => onInactive();
    }
}
