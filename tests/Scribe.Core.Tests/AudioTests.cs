using System.Buffers.Binary;
using Scribe.Core;

namespace Scribe.Core.Tests;

public class WavWriterTests
{
    private static short[] ReadSamples(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var samples = new short[(bytes.Length - WavWriter.HeaderSize) / 2];
        for (int i = 0; i < samples.Length; i++)
            samples[i] = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(WavWriter.HeaderSize + i * 2));
        return samples;
    }

    [Fact]
    public void Writes_a_valid_header_and_clamps_without_hiding_the_peak()
    {
        using var sandbox = new Sandbox();
        var path = Path.Combine(sandbox.Root, "a.wav");
        using (var writer = new WavWriter(path, 48_000, 1))
        {
            writer.WriteSamples([0.5f, -1.0f, 1.8f]);
            writer.WriteSilence(2);
            Assert.Equal(5, writer.Frames);
            Assert.Equal(1.8f, writer.Peak);
        }
        var info = WavWriter.ReadInfo(path);
        Assert.Equal(new WavWriter.Info(48_000, 1, 5), info);
        var bytes = File.ReadAllBytes(path);
        Assert.Equal(10u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(40)));
        Assert.Equal(46u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)));
        Assert.Equal([16384, -32767, 32767, 0, 0], ReadSamples(path));
    }

    [Fact]
    public void Window_peak_resets_but_the_total_peak_stays()
    {
        using var sandbox = new Sandbox();
        using var writer = new WavWriter(Path.Combine(sandbox.Root, "a.wav"), 48_000, 1);
        writer.WriteSamples([0.7f]);
        writer.ResetWindowPeak();
        Assert.Equal(0f, writer.WindowPeak);
        writer.WriteSamples([0.1f]);
        Assert.Equal(0.1f, writer.WindowPeak);
        Assert.Equal(0.7f, writer.Peak);
    }

    [Fact]
    public void RepairHeader_fixes_the_sizes_that_a_crash_left()
    {
        using var sandbox = new Sandbox();
        var path = Path.Combine(sandbox.Root, "a.wav");
        // A crash: the header says 0 bytes of data, and the last frame is cut in half.
        using (var stream = File.Create(path))
        {
            stream.Write(WavWriter.BuildHeader(48_000, 1, 0));
            stream.Write(new byte[2 * 1000 + 1]);
        }
        var info = WavWriter.RepairHeader(path);
        Assert.Equal(1000, info.Frames);
        var bytes = File.ReadAllBytes(path);
        Assert.Equal(WavWriter.HeaderSize + 2000, bytes.Length);
        Assert.Equal(2000u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(40)));
    }

    [Fact]
    public void Rejects_a_partial_frame() =>
        Assert.Throws<ArgumentException>(() =>
        {
            using var sandbox = new Sandbox();
            using var writer = new WavWriter(Path.Combine(sandbox.Root, "a.wav"), 48_000, 2);
            writer.WriteSamples([0.1f, 0.2f, 0.3f]);
        });
}

public class TimelineAlignerTests
{
    private const int Rate = 48_000;
    private const long Ms = 10_000; // 100-ns units in one millisecond
    private const long Origin = 5_000_000 * Ms;

    private static TimelineAligner Make() => new(Origin, Rate, toleranceFrames: 960);

    [Fact]
    public void Contiguous_packets_pass_as_is()
    {
        var aligner = Make();
        for (int i = 0; i < 100; i++)
            Assert.Equal(TimelineAligner.Placement.AsIs, aligner.Place(Origin + i * 10 * Ms, 480));
        Assert.Equal(48_000, aligner.Written);
    }

    [Fact]
    public void A_gap_in_the_stream_becomes_silence()
    {
        // The process loopback delivers nothing while the far end is quiet.
        var aligner = Make();
        aligner.Place(Origin, 480);
        var placement = aligner.Place(Origin + 3_000 * Ms, 480);
        Assert.Equal(3 * Rate - 480, placement.SilenceBefore);
        Assert.Equal(3 * Rate + 480, aligner.Written);
    }

    [Fact]
    public void A_track_that_starts_late_is_padded_at_the_start()
    {
        var aligner = Make();
        var placement = aligner.Place(Origin + 500 * Ms, 480);
        Assert.Equal(Rate / 2, placement.SilenceBefore);
    }

    [Fact]
    public void A_packet_from_before_the_origin_is_dropped()
    {
        var aligner = Make();
        var placement = aligner.Place(Origin - 100 * Ms, 480);
        Assert.Equal(480, placement.SkipFrames);
        Assert.Equal(0, aligner.Written);
        // Partly before the origin: only the early part goes.
        placement = aligner.Place(Origin - 25 * Ms, 2400);
        Assert.Equal(1200, placement.SkipFrames);
        Assert.Equal(1200, aligner.Written);
    }

    [Fact]
    public void Drift_inside_the_tolerance_is_not_corrected()
    {
        var aligner = Make();
        aligner.Place(Origin, 480);
        // The device clock is 15 ms late: under the 20 ms tolerance.
        Assert.Equal(TimelineAligner.Placement.AsIs, aligner.Place(Origin + 25 * Ms, 480));
    }

    [Fact]
    public void A_fast_device_clock_is_cut_back_to_the_shared_clock()
    {
        // The device delivers 1 % more frames than real time. Over 60 s the track would be
        // 600 ms long; the aligner keeps the error under the tolerance.
        var aligner = Make();
        long hns = Origin;
        for (int i = 0; i < 6000; i++)
        {
            aligner.Place(hns, 485);  // 485 frames for 10 ms of real time
            hns += 10 * Ms;
        }
        long expected = aligner.FrameAt(hns);
        Assert.InRange(aligner.Written - expected, -960, 960 + 485);
    }

    [Fact]
    public void Queued_packets_without_timestamps_are_placed_back_to_back()
    {
        // Four 10 ms packets read in one wake-up, 40 ms after the first was captured.
        var aligner = Make();
        aligner.Place(Origin, 480);
        long arrival = Origin + 50 * Ms;
        var starts = StampEstimator.BackFromArrival(arrival, [480, 480, 480, 480], Rate);
        Assert.Equal([Origin + 10 * Ms, Origin + 20 * Ms, Origin + 30 * Ms, Origin + 40 * Ms], starts);
        foreach (var start in starts)
            Assert.Equal(TimelineAligner.Placement.AsIs, aligner.Place(start, 480));
        Assert.Equal(0, aligner.InsertedFrames);
        Assert.Equal(0, aligner.CutFrames);
        Assert.Equal(5 * 480, aligner.Written);
    }

    [Fact]
    public void A_gap_above_the_limit_throws_and_writes_nothing()
    {
        var aligner = new TimelineAligner(Origin, Rate, 960, maxGapFrames: 60 * Rate);
        aligner.Place(Origin, 480);
        var error = Assert.Throws<GapTooLongException>(() => aligner.Place(Origin + 3_600_000 * Ms, 480));
        Assert.InRange(error.Seconds, 3599, 3600);
        Assert.Equal(480, aligner.Written);
    }

    [Fact]
    public void Silence_before_the_first_packet_is_lead_in_not_lost_audio()
    {
        var aligner = Make();
        aligner.Place(Origin + 300 * Ms, 480);   // the device needed 300 ms to start
        aligner.Place(Origin + 310 * Ms, 480);
        Assert.Equal(14_400, aligner.LeadInFrames);
        Assert.Equal(0, aligner.InsertedFrames);
    }

    [Fact]
    public void The_counters_report_delivered_inserted_and_cut_frames()
    {
        var aligner = Make();
        aligner.Place(Origin, 480);
        aligner.Place(Origin + 500 * Ms, 480);   // 490 ms gap: silence inserted
        aligner.Place(Origin + 100 * Ms, 480);   // 410 ms behind: cut
        Assert.Equal(1440, aligner.DeliveredFrames);
        Assert.Equal(24_000 - 480, aligner.InsertedFrames);
        Assert.Equal(480, aligner.CutFrames);
    }

    [Fact]
    public void PadTo_extends_the_track_to_the_stop_time_once()
    {
        var aligner = Make();
        aligner.Place(Origin, 480);
        Assert.Equal(2 * Rate - 480, aligner.PadTo(Origin + 2_000 * Ms));
        Assert.Equal(0, aligner.PadTo(Origin + 2_000 * Ms));
    }
}

public class AlignedTrackTests
{
    private const long Ms = 10_000;

    [Fact]
    public void Two_tracks_with_different_gaps_end_with_the_same_length_and_aligned_events()
    {
        using var sandbox = new Sandbox();
        long origin = 1_000_000 * Ms;
        var mic = new AlignedTrack(Path.Combine(sandbox.Root, "mic.wav"), Roles.Mic, origin, 48_000, 960);
        var sys = new AlignedTrack(Path.Combine(sandbox.Root, "sys.wav"), Roles.Sys, origin, 48_000, 960);

        var stereoSilence = new float[480 * 2];
        var stereoClick = Enumerable.Repeat(0.5f, 480 * 2).ToArray();
        // The microphone delivers every 10 ms for 2 s, with one click at 1.0 s.
        for (int i = 0; i < 200; i++)
            mic.Append(origin + i * 10 * Ms, i == 100 ? stereoClick : stereoSilence, 480, 2);
        // The meeting app renders only one packet: the same click at 1.0 s.
        sys.Append(origin + 1_000 * Ms, stereoClick, 480, 2);

        long stop = origin + 2_000 * Ms;
        mic.Finish(stop);
        sys.Finish(stop);

        var micInfo = WavWriter.ReadInfo(mic.Path);
        var sysInfo = WavWriter.ReadInfo(sys.Path);
        Assert.Equal(96_000, micInfo.Frames);
        Assert.Equal(micInfo.Frames, sysInfo.Frames);
        Assert.Equal(FirstNonZeroFrame(mic.Path), FirstNonZeroFrame(sys.Path));
        Assert.Equal(48_000, FirstNonZeroFrame(sys.Path));
        Assert.Equal(1, sys.Packets);
    }

    [Fact]
    public void A_packet_marked_silent_writes_zeros()
    {
        using var sandbox = new Sandbox();
        var track = new AlignedTrack(Path.Combine(sandbox.Root, "a.wav"), Roles.Mic, 0, 48_000, 960);
        track.Append(0, ReadOnlySpan<float>.Empty, 480, 2);
        track.Finish(10 * 10_000);   // the stop is after the end of the packet, as in a real capture
        Assert.Equal(480, WavWriter.ReadInfo(track.Path).Frames);
        Assert.Equal(0f, track.Peak);
    }

    [Fact]
    public void Finish_releases_the_file_even_when_the_end_padding_fails()
    {
        // A full disk in miniature: the file may hold 480 frames, the stop asks for 48 000.
        using var sandbox = new Sandbox();
        var path = Path.Combine(sandbox.Root, "mic.wav");
        var track = new AlignedTrack(path, Roles.Mic, 0, 48_000, 960, maxDataBytes: 960);
        track.Append(0, Enumerable.Repeat(0.5f, 480).ToArray(), 480, 1);
        // While the writer holds the file, an exclusive open fails. That proves the check below.
        Assert.ThrowsAny<IOException>(() => new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());

        var error = track.Finish(stopHns: 10_000_000);

        Assert.NotNull(error);
        Assert.Contains("size limit", error);
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        Assert.Equal(480, WavWriter.ReadInfo(path).Frames);
        Assert.Equal(480, WavWriter.RepairHeader(path).Frames);
    }

    [Fact]
    public void A_long_gap_on_a_limited_track_throws_and_keeps_what_was_written()
    {
        using var sandbox = new Sandbox();
        var track = new AlignedTrack(Path.Combine(sandbox.Root, "mic.wav"), Roles.Mic, 0, 48_000, 960,
                                     maxGapFrames: 60 * 48_000);
        track.Append(0, new float[480], 480, 1);
        Assert.Throws<GapTooLongException>(() => track.Append(8L * 3600 * 10_000_000, new float[480], 480, 1));
        Assert.Equal(480, track.Frames);
        Assert.Equal(480 * 10_000_000L / 48_000, track.EndHns);
        Assert.Null(track.Finish(track.EndHns));
        Assert.Equal(480, WavWriter.ReadInfo(track.Path).Frames);
    }

    [Fact]
    public void After_a_microphone_failure_the_sys_track_is_cut_to_the_microphone_end()
    {
        using var sandbox = new Sandbox();
        long origin = 0;
        var mic = new AlignedTrack(Path.Combine(sandbox.Root, "mic.wav"), Roles.Mic, origin, 48_000, 960,
                                   maxGapFrames: 60 * 48_000);
        var sys = new AlignedTrack(Path.Combine(sandbox.Root, "sys.wav"), Roles.Sys, origin, 48_000, 960,
                                   ceilingHns: () => mic.EndHns);
        for (int i = 0; i < 100; i++) mic.Append(i * 10 * Ms, new float[480], 480, 1);    // 1 s
        for (int i = 0; i < 150; i++) sys.Append(i * 10 * Ms, new float[480], 480, 1);    // 1.5 s, inside the slack

        // The machine sleeps for an hour. The microphone refuses the gap; so does sys.
        Assert.Throws<GapTooLongException>(() => mic.Append(3_600_000 * Ms, new float[480], 480, 1));
        Assert.Throws<GapTooLongException>(() => sys.Append(3_600_000 * Ms, new float[480], 480, 1));

        long stop = mic.EndHns;
        Assert.Null(mic.Finish(stop));
        Assert.Null(sys.Finish(stop));
        Assert.Equal(48_000, WavWriter.ReadInfo(mic.Path).Frames);
        Assert.Equal(48_000, WavWriter.ReadInfo(sys.Path).Frames);
        Assert.Equal(48_000, WavWriter.RepairHeader(sys.Path).Frames);
    }

    [Fact]
    public void Downmix_averages_the_channels()
    {
        var mono = new float[2];
        AlignedTrack.Downmix([1f, 0f, 0.5f, 0.5f], 2, mono);
        Assert.Equal([0.5f, 0.5f], mono);
    }

    private static long FirstNonZeroFrame(string path)
    {
        var bytes = File.ReadAllBytes(path);
        for (int i = WavWriter.HeaderSize; i + 1 < bytes.Length; i += 2)
            if (BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(i)) != 0)
                return (i - WavWriter.HeaderSize) / 2;
        return -1;
    }
}
