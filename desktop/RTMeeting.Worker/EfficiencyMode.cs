using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RTMeeting.Worker;

/// <summary>
/// Puts the post-meeting worker process into Windows Efficiency Mode (EcoQoS), BelowNormal
/// priority, and pins CPU affinity to at most 2 logical cores so background processing never
/// slows down the user's machine. Exiting the process guarantees 100% native ONNX RAM reclaim.
/// </summary>
public static class EfficiencyMode
{
    private const int ProcessPowerThrottling = 4;
    private const uint ProcessPowerThrottlingCurrentVersion = 1;
    private const uint ProcessPowerThrottlingExecutionSpeed = 0x1;

    public static void Apply(int maxLogicalThreads = 2)
    {
        if (!OperatingSystem.IsWindows()) return;

        var proc = Process.GetCurrentProcess();
        try
        {
            proc.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch { /* best effort */ }

        try
        {
            var cores = Math.Clamp(Math.Min(maxLogicalThreads, Environment.ProcessorCount), 1, 2);
            long mask = 0;
            for (var i = 0; i < cores; i++) mask |= 1L << i;
            proc.ProcessorAffinity = (IntPtr)mask;
        }
        catch { /* best effort */ }

        try
        {
            var state = new ProcessPowerThrottlingState
            {
                Version = ProcessPowerThrottlingCurrentVersion,
                ControlMask = ProcessPowerThrottlingExecutionSpeed,
                StateMask = ProcessPowerThrottlingExecutionSpeed
            };
            SetProcessInformation(proc.Handle, ProcessPowerThrottling, ref state, Marshal.SizeOf<ProcessPowerThrottlingState>());
        }
        catch { /* best effort on older Win10 builds */ }
    }

    public static bool IsOnBatteryPower()
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (!GetSystemPowerStatus(out var status)) return false;
        // ACLineStatus == 0 means offline (running on battery)
        return status.ACLineStatus == 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(
        IntPtr hProcess, int processInformationClass, ref ProcessPowerThrottlingState processInformation, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
}
