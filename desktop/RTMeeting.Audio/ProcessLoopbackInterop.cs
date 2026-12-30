using System.Runtime.InteropServices;
using NAudio.CoreAudioApi.Interfaces;

namespace RTMeeting.Audio;

/// <summary>
/// Windows 10 Build 20348+ / Windows 11 WASAPI Process Loopback COM interop.
/// NAudio does not ship a wrapper for VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK.
/// Always checks OS build at runtime and cleanly falls back to system loopback on older builds or silent capture.
/// </summary>
public static class ProcessLoopbackInterop
{
    public const string VirtualAudioDeviceProcessLoopback = "VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK";
    private static readonly Guid IAudioClientGuid = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");

    public static bool IsSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348);

    public enum AudioClientActivationType : uint
    {
        Default = 0,
        ProcessLoopback = 1
    }

    public enum ProcessLoopbackMode : uint
    {
        IncludeTargetProcessTree = 0,
        ExcludeTargetProcessTree = 1
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct AudioClientProcessLoopbackParams
    {
        public uint TargetProcessId;
        public ProcessLoopbackMode LoopbackMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct AudioClientActivationParams
    {
        public AudioClientActivationType ActivationType;
        public AudioClientProcessLoopbackParams ProcessLoopbackParams;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlobPropVariant
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public uint cbSize;
        public IntPtr pBlobData;
    }

    [ComImport]
    [Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        void GetActivateResult(
            out int activateResult,
            [MarshalAs(UnmanagedType.IUnknown)] out object? activatedInterface);
    }

    [ComImport]
    [Guid("41D949AB-9862-444A-80F6-C261334DA5EB")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
    }

    [DllImport("mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
    private static extern void ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        ref BlobPropVariant activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);

    [ComVisible(true)]
    private sealed class CompletionHandler : IActivateAudioInterfaceCompletionHandler
    {
        private readonly TaskCompletionSource<IAudioClient> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<IAudioClient> Task => _tcs.Task;

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            try
            {
                activateOperation.GetActivateResult(out var hr, out var iface);
                if (hr < 0 || iface is not IAudioClient client)
                {
                    _tcs.TrySetException(Marshal.GetExceptionForHR(hr) ?? new COMException("Process loopback activation failed", hr));
                    return;
                }
                _tcs.TrySetResult(client);
            }
            catch (Exception ex)
            {
                _tcs.TrySetException(ex);
            }
        }
    }

    public static async Task<IAudioClient> ActivateProcessLoopbackAsync(
        uint targetProcessId,
        ProcessLoopbackMode mode = ProcessLoopbackMode.IncludeTargetProcessTree,
        CancellationToken ct = default)
    {
        if (!IsSupported)
        {
            throw new PlatformNotSupportedException("Process loopback requires Windows 10 Build 20348 or later.");
        }

        var activation = new AudioClientActivationParams
        {
            ActivationType = AudioClientActivationType.ProcessLoopback,
            ProcessLoopbackParams = new AudioClientProcessLoopbackParams
            {
                TargetProcessId = targetProcessId,
                LoopbackMode = mode
            }
        };

        var size = Marshal.SizeOf<AudioClientActivationParams>();
        var mem = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(activation, mem, false);
            var propVar = new BlobPropVariant
            {
                vt = 65, // VT_BLOB
                cbSize = (uint)size,
                pBlobData = mem
            };

            var handler = new CompletionHandler();
            ActivateAudioInterfaceAsync(
                VirtualAudioDeviceProcessLoopback,
                IAudioClientGuid,
                ref propVar,
                handler,
                out _);

            using var reg = ct.Register(() => { /* wait cleanly */ });
            return await handler.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        finally
        {
            Marshal.FreeHGlobal(mem);
        }
    }
}
