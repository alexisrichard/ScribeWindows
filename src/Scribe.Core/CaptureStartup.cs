namespace Scribe.Core;

/// <summary>Open the streams in order off the UI thread. Only this operation owns them until it finishes.</summary>
public static class CaptureStartup
{
    public static Task OpenAsync(Action startMicrophone, Action? startMeeting,
                                 Action releaseMicrophone, Action releaseMeeting,
                                 CancellationToken cancellation, bool allowMicrophoneOnly)
    {
        return Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            bool openingMeeting = false;
            try
            {
                startMicrophone();
                cancellation.ThrowIfCancellationRequested();
                if (startMeeting is null) return;
                openingMeeting = true;
                try
                {
                    startMeeting();
                }
                catch (Exception ex) when (allowMicrophoneOnly && !cancellation.IsCancellationRequested
                                           && ex is not OperationCanceledException)
                {
                    // Keep the live microphone and the audio it already captured.
                    Log.Warn($"meeting audio did not start: {ex.GetType().Name}");
                    openingMeeting = false;
                    releaseMeeting();
                }
                cancellation.ThrowIfCancellationRequested();
            }
            catch
            {
                try { releaseMicrophone(); }
                finally { if (openingMeeting) releaseMeeting(); }
                throw;
            }
        });
    }
}
