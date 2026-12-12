using Hrbtool.Core.Audio;
using Hrbtool.Core.Radar;

namespace Hrbtool.Cli;

internal sealed class KillstreakAnnouncer
{
    private readonly Queue<long> _kills = new();
    private long? _lastKillMs;
    private int _announcedMilestone;

    internal static string SoundFolder => Path.Combine(AppPaths.DataDir, "killstreak-sounds");
    private const string ResourcePrefix = "announcer-sounds/";
    internal static IReadOnlyList<(string Cue, string Label)> Cues { get; } =
    [
        ("double-kill", "Double kill"),
        ("multi-kill", "Multi kill"),
        ("rampage", "Rampage"),
        ("monster-kill", "Monster kill"),
        ("ultra-kill", "Ultra kill"),
        ("godlike", "Godlike"),
    ];

    internal static void PopulateSoundFolder()
    {
        Directory.CreateDirectory(SoundFolder);
        var assembly = typeof(KillstreakAnnouncer).Assembly;
        foreach (var resource in assembly.GetManifestResourceNames())
        {
            if (!resource.StartsWith(ResourcePrefix, StringComparison.Ordinal)) continue;
            using var stream = assembly.GetManifestResourceStream(resource)!;
            var path = Path.Combine(SoundFolder, resource[ResourcePrefix.Length..]);
            if (File.Exists(path)) continue;
            FileStream file;
            try { file = new FileStream(path, FileMode.CreateNew, FileAccess.Write); }
            catch (IOException) when (File.Exists(path)) { continue; }
            using (file) stream.CopyTo(file);
        }
    }

    public string? RecordKill(long timeMs, uint? rank)
    {
        if (_lastKillMs is null || timeMs - _lastKillMs > 5_000)
            _announcedMilestone = 0;
        _lastKillMs = timeMs;

        while (_kills.TryPeek(out var oldest) && timeMs - oldest > 30_000)
            _kills.Dequeue();
        _kills.Enqueue(timeMs);

        var shortWindow = _kills.Count(time => timeMs - time <= 5_000);
        var milestone = _kills.Count == 10 ? 10
            : _kills.Count(time => timeMs - time <= 15_000) == 6 ? 6
            : shortWindow >= 3 ? 3
            : shortWindow == 2 ? 2
            : 0;
        var advances = milestone > _announcedMilestone;
        _announcedMilestone = Math.Max(_announcedMilestone, milestone);

        if (rank == 1) return "ultra-kill";
        if (advances && milestone == 10) return "godlike";
        if (advances && milestone == 6) return "rampage";
        if (PvpRanks.IsGeneralOrHigher(rank)) return "monster-kill";
        if (!advances) return null;
        return milestone switch
        {
            3 => "multi-kill",
            2 => "double-kill",
            _ => null
        };
    }

    public static string? Play(string cue, int volume, string? customPath)
    {
        var path = Path.Combine(SoundFolder, cue + ".wav");
        return CubeSound.Play(customPath ?? (File.Exists(path) ? path : null), volume, percent =>
        {
            using var stream = typeof(KillstreakAnnouncer).Assembly.GetManifestResourceStream($"{ResourcePrefix}{cue}.wav");
            if (stream is null) return WavVolume.Beep(percent);
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            var wav = buffer.ToArray();
            WavVolume.Scale(wav, percent);
            return wav;
        });
    }
}
