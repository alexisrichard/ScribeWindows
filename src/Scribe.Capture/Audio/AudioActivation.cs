using System.Runtime.InteropServices;
using Scribe.Capture.Interop;

namespace Scribe.Capture.Audio;

/// <summary>Gets an IAudioClient for the microphone or for the audio of a process tree.</summary>
internal static class AudioActivation
{
    public const int MinimumBuild = 20348;

    /// <summary>The default input device. Call it on an MTA thread.</summary>
    public static IAudioClient DefaultMicrophone(out string deviceId)
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        try
        {
            // "Console" is the device that Windows names "Default Device" in Sound settings.
            // VERIFY: a headset set only as the "Default Communication Device" is not chosen here.
            AudClnt.Check(enumerator.GetDefaultAudioEndpoint(EDataFlow.Capture, ERole.Console, out var device),
                          "GetDefaultAudioEndpoint");
            try
            {
                device.GetId(out deviceId);
                var iid = AudClnt.IidAudioClient;
                AudClnt.Check(device.Activate(ref iid, AudClnt.ClsCtxAll, IntPtr.Zero, out var client),
                              "IMMDevice.Activate");
                return (IAudioClient)client;
            }
            finally
            {
                Marshal.ReleaseComObject(device);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(enumerator);
        }
    }

    /// <summary>
    /// The audio that a process and all its descendants render (decision W-02). Meeting apps
    /// render audio in helper processes (WebView2 for Teams), so the app captures the whole tree.
    /// Needs Windows 10 build 20348 or later. Call it on an MTA thread.
    /// </summary>
    public static IAudioClient ProcessTree(int processId, TimeSpan timeout)
    {
        if (Environment.OSVersion.Version.Build < MinimumBuild)
            throw new PlatformNotSupportedException(
                $"process audio capture needs Windows build {MinimumBuild} or later; this is {Environment.OSVersion.Version}");
        var parameters = new AudioClientActivationParams
        {
            ActivationType = AudClnt.ActivationTypeProcessLoopback,
            TargetProcessId = (uint)processId,
            ProcessLoopbackMode = AudClnt.ProcessLoopbackModeIncludeTargetProcessTree,
        };
        IntPtr paramsPtr = Marshal.AllocHGlobal(Marshal.SizeOf<AudioClientActivationParams>());
        IntPtr variantPtr = Marshal.AllocHGlobal(Marshal.SizeOf<PropVariantBlob>());
        try
        {
            Marshal.StructureToPtr(parameters, paramsPtr, false);
            Marshal.StructureToPtr(new PropVariantBlob
            {
                VarType = PropVariantBlob.VtBlob,
                BlobSize = (uint)Marshal.SizeOf<AudioClientActivationParams>(),
                BlobData = paramsPtr,
            }, variantPtr, false);

            var handler = new ActivationHandler();
            var iid = AudClnt.IidAudioClient;
            AudClnt.Check(NativeMethods.ActivateAudioInterfaceAsync(
                    AudClnt.VirtualAudioDeviceProcessLoopback, ref iid, variantPtr, handler, out var operation),
                "ActivateAudioInterfaceAsync");
            try
            {
                if (!handler.Completed.Wait(timeout))
                {
                    // A late completion must not leak an audio client: release it when it comes.
                    handler.Completed.ContinueWith(t => Marshal.ReleaseComObject(t.Result),
                                                   TaskContinuationOptions.OnlyOnRanToCompletion);
                    throw new TimeoutException("process loopback activation did not complete");
                }
                // GetAwaiter().GetResult() throws the real error, not an AggregateException.
                return handler.Completed.GetAwaiter().GetResult();
            }
            finally
            {
                Marshal.ReleaseComObject(operation);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(variantPtr);
            Marshal.FreeHGlobal(paramsPtr);
        }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        private readonly TaskCompletionSource<IAudioClient> _source =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IAudioClient> Completed => _source.Task;

        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
        {
            try
            {
                int hr = operation.GetActivateResult(out int result, out var activated);
                if (hr < 0)
                    _source.TrySetException(new COMException($"GetActivateResult failed: 0x{hr:X8}", hr));
                else if (result < 0)
                    _source.TrySetException(new COMException($"process loopback activation failed: 0x{result:X8}", result));
                else
                    _source.TrySetResult((IAudioClient)activated);
            }
            catch (Exception ex)
            {
                _source.TrySetException(ex);
            }
            return 0;
        }
    }
}
