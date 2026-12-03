using Hrbtool.Core.Audio;
using Hrbtool.Core.Radar;

namespace Hrbtool.Cli;

internal sealed class KillstreakAnnouncer
{
    private readonly Queue<long> _kills = new();

    internal static string SoundFolder => Path.Combine(AppPaths.DataDir, "killstreak-sounds");

    public string? RecordKill(long timeMs, uint? rank)
    {
        while (_kills.TryPeek(out var oldest) && timeMs - oldest > 30_000)
            _kills.Dequeue();
        _kills.Enqueue(timeMs);

        if (rank == 1) return "ultra-kill";
        if (_kills.Count == 10) return "godlike";
        if (_kills.Count(time => timeMs - time <= 15_000) == 6) return "rampage";
        if (PvpRanks.IsGeneralOrHigher(rank)) return "monster-kill";
        return _kills.Count(time => timeMs - time <= 5_000) switch
        {
            3 => "multi-kill",
            2 => "double-kill",
            _ => null
        };
    }

    public static string? Play(string cue, int volume)
    {
        var path = Path.Combine(SoundFolder, cue + ".wav");
        return CubeSound.Play(File.Exists(path) ? path : null, volume, percent =>
        {
            using var stream = typeof(KillstreakAnnouncer).Assembly.GetManifestResourceStream($"announcer-sounds/{cue}.wav");
            if (stream is null) return WavVolume.Beep(percent);
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            var wav = buffer.ToArray();
            WavVolume.Scale(wav, percent);
            return wav;
        });
    }
}
