using Scribe.Core;

namespace Scribe.Core.Tests;

/// <summary>A temporary folder with a config that points into it.</summary>
public sealed class Sandbox : IDisposable
{
    public Sandbox()
    {
        Root = Path.Combine(Path.GetTempPath(), "scribe-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        Config = new ScribeConfig
        {
            JobsRoot = Path.Combine(Root, "jobs"),
            StateDir = Path.Combine(Root, "state"),
            MinDurationS = 30,
        };
    }

    public string Root { get; }
    public ScribeConfig Config { get; }

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); } catch (IOException) { }
    }

    /// <summary>Writes a WAV of the given length with a constant non-zero level.</summary>
    public static void WriteTone(string path, int frames, float level = 0.25f, int rate = 48_000)
    {
        using var writer = new WavWriter(path, rate, 1);
        var samples = Enumerable.Repeat(level, frames).ToArray();
        writer.WriteSamples(samples);
    }
}
