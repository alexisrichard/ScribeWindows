using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Scribe.Capture.Audio;
using Scribe.Core;

namespace Scribe.Capture;

/// <summary>
/// Measures a real capture. A capture can start with no error and deliver silence forever, so
/// "it started" proves nothing: this test records for N seconds and measures the samples.
///   ScribeCapture.exe --self-test teams 20      microphone + the meeting app (play audio in it, and speak)
///   ScribeCapture.exe --self-test in-person 10  microphone only (speak during the test)
/// It writes a report to the state folder and shows it. It produces no job.
/// </summary>
internal static class SelfTest
{
    // -60 dBFS. A muted or dead input gives zeros or a few stray samples; speech, and even a
    // quiet room through a working microphone, is above it. One sample above zero proves nothing.
    private const double AudioRms = 0.001;
    // The microphone delivers packets all the time. More inserted silence than this means lost
    // packets: the track is not continuous, whatever its length says.
    private const double MaxMicInsertedShare = 0.02;

    public static int Run(ScribeConfig config, string mode, int seconds)
    {
        var report = new StringBuilder();
        void Line(string text)
        {
            report.AppendLine(text);
            Log.Info($"self-test: {text}");
        }

        var folder = Path.Combine(config.StateDir, "self-test",
                                  DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(folder);
        Line($"Scribe self-test, mode {mode}, {seconds} s, {Environment.OSVersion}");

        CaptureTarget? target = null;
        if (mode == "teams")
        {
            target = ProcessCatalog.FindQuick(config.Quick, config.Blocklist);
            Line(target is null
                ? $"FAIL none of {string.Join(", ", config.Quick)} is running: start Teams and play audio in it"
                : $"target {target.ProcessName}, pid {target.ProcessId} (root of its process tree)");
            if (target is null) return Finish(report, folder, 2);
        }

        var engine = new CaptureEngine();
        try
        {
            engine.StartAsync(folder, target, DateTimeOffset.UtcNow, CancellationToken.None,
                              allowMicrophoneOnly: false).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Line($"FAIL the capture did not start: {ex.Message}");
            return Finish(report, folder, 2);
        }
        Thread.Sleep(TimeSpan.FromSeconds(seconds));
        var (result, formats, estimated, placements) = engine.Stop();
        Line($"formats: {formats}");
        Line($"packets with an estimated timestamp: {estimated}");
        int failures = 0;
        if (result.WriteError is not null)
        {
            failures++;
            Line($"FAIL capture error: {result.WriteError}");
        }

        if (!result.Complete)
        {
            // A thread still holds a file: reading it now gives an exception, not a report.
            Line("FAIL a capture thread did not stop within 10 s; the files are not measured");
            return Finish(report, folder, 1);
        }

        double recorded = result.Seconds;
        foreach (var track in result.Tracks)
        {
            var (frames, rms) = Measure(track.Path);
            var placement = placements.First(p => p.Role == track.Role);
            bool audible = rms >= AudioRms;
            if (!audible) failures++;
            Line(string.Format(CultureInfo.InvariantCulture,
                "{0}: {1} packets, {2:0.00} s on disk for {3:0.00} s recorded, peak {4:0.0000}, rms {5:0.0000} ({6:0} dBFS) -> {7}",
                track.Role, track.Packets, frames / (double)WasapiStream.SampleRate, recorded, track.Peak, rms,
                rms > 0 ? 20 * Math.Log10(rms) : double.NegativeInfinity,
                audible ? "carries audio" : "is SILENT or nearly silent"));
            Line($"  {placement}");
            // The device start (lead-in) is not lost audio: judge the part after the first packet.
            double live = recorded - placement.LeadIn;
            if (track.Role != Roles.Sys && placement.LeadIn > 1.0)
                Line($"NOTE {track.Role}: the device took {placement.LeadIn:0.00} s to deliver its first packet");
            if (track.Role != Roles.Sys && placement.Inserted > live * MaxMicInsertedShare)
            {
                // Not for sys: the meeting app delivers nothing while the far end is quiet.
                failures++;
                Line($"FAIL {track.Role}: {placement.Inserted:0.0} s of the track is inserted silence: the stream lost packets");
            }
            if (track.Role != Roles.Sys && placement.Delivered < live * (1 - MaxMicInsertedShare))
            {
                failures++;
                Line($"FAIL {track.Role}: the stream delivered only {placement.Delivered:0.0} s of {live:0.0} s");
            }
        }
        Line($"roles: [{string.Join(", ", result.Tracks.Select(t => $"\"{t.Role}\""))}]");
        Line($"audio files kept in {folder}");
        Line(failures == 0 ? "RESULT PASS" : $"RESULT FAIL ({failures} problems)");
        return Finish(report, folder, failures == 0 ? 0 : 1);
    }

    private static int Finish(StringBuilder report, string folder, int code)
    {
        var path = Path.Combine(folder, "report.txt");
        File.WriteAllText(path, report.ToString());
        MessageBox.Show(report + Environment.NewLine + $"Report: {path}", "Scribe self-test",
                        MessageBoxButtons.OK, code == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        return code;
    }

    /// <summary>Frame count and RMS level, read back from the file on disk.</summary>
    private static (long Frames, double Rms) Measure(string path)
    {
        var bytes = File.ReadAllBytes(path);
        long count = (bytes.Length - WavWriter.HeaderSize) / 2;
        double sum = 0;
        for (long i = 0; i < count; i++)
        {
            double sample = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan((int)(WavWriter.HeaderSize + i * 2))) / 32768.0;
            sum += sample * sample;
        }
        return (count, count == 0 ? 0 : Math.Sqrt(sum / count));
    }
}
