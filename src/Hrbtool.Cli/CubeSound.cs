using System.Runtime.InteropServices;
using Hrbtool.Core.Audio;

namespace Hrbtool.Cli;

/// <summary>
/// Plays the new-cube sound at the set volume (see <see cref="WavVolume"/>) through a waveOut device that stays open
/// between sounds. An open device keeps the radar's own audio session alive, so Windows lists "Hrbtool" in the volume
/// mixer from the start (own slider, independent of the muted-or-not "System sounds"); with PlaySound the session only
/// came with the first sound. Each sound uses the current default device and can overlap other warnings.
/// </summary>
internal static class CubeSound
{
    private const uint WaveMapper = 0xFFFFFFFF;
    private static readonly int HeaderSize = Marshal.SizeOf<WaveHeader>();
    private static readonly object Gate = new();
    private static readonly List<Playback> Active = [];
    private static Playback? _prepared;
    private static bool _closed;

    /// <summary>Opens the device without playing anything, so the radar shows up in the volume mixer right away.</summary>
    public static void Prepare()
    {
        lock (Gate)
        {
            _closed = false;
            _prepared?.Dispose();
            var beep = WavVolume.Beep(0);
            _prepared = new Playback();
            _prepared.Open(beep, WavVolume.Find(beep)!.Value);
        }
    }

    /// <summary>Plays the user's .wav, or the beep; returns a note for the log when the .wav could not be used as is.</summary>
    public static string? Play(string? wavFile, int volumePct, Func<int, byte[]>? defaultTone = null)
    {
        string? note = null;
        byte[]? wav = null;
        if (wavFile is { Length: > 0 })
        {
            try
            {
                wav = File.ReadAllBytes(wavFile);
                switch (WavVolume.Scale(wav, volumePct))
                {
                    case WavVolume.ScaleResult.NotWav:
                        note = $"sound file is not a WAV file, using the beep: {wavFile}";
                        wav = null;
                        break;
                    case WavVolume.ScaleResult.UnsupportedFormat:
                        note = $"sound file is compressed, volume not adjustable: {wavFile}";
                        break;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                note = $"sound file not readable ({ex.Message}), using the beep";
            }
        }
        if (wav is not null && Start(wav)) return note;
        if (wav is not null) note = $"sound file not playable, using the beep: {wavFile}";
        if (!Start((defaultTone ?? WavVolume.Beep)(volumePct))) note = (note is null ? "" : note + "; ") + "no sound output device";
        return note;
    }

    public static bool PlayXformWarning(int volumePct) => Start(WavVolume.XformWarning(volumePct));

    public static bool PlayCubeChime(int volumePct) => Start(WavVolume.CubeChime(volumePct));

    public static void Close()
    {
        lock (Gate)
        {
            _closed = true;
            foreach (var playback in Active) playback.Dispose();
            Active.Clear();
            _prepared?.Dispose();
            _prepared = null;
        }
    }

    private static bool Start(byte[] wav)
    {
        lock (Gate)
        {
            if (_closed || WavVolume.Find(wav) is not { } layout) return false;
            for (var i = Active.Count - 1; i >= 0; i--)
            {
                if (!Active[i].Done) continue;
                Active[i].Dispose();
                Active.RemoveAt(i);
            }
            var playback = new Playback();
            if (playback.Open(wav, layout) && playback.Write(wav, layout))
            {
                Active.Add(playback);
                return true;
            }
            playback.Dispose();
            return false;
        }
    }

    private sealed class Playback : IDisposable
    {
        private IntPtr _device, _header, _samples;

        public bool Done => (Marshal.PtrToStructure<WaveHeader>(_header).Flags & 1) != 0; // WHDR_DONE

        public bool Write(byte[] wav, WavVolume.Layout layout)
        {
            _samples = Marshal.AllocHGlobal(layout.DataLength);
            Marshal.Copy(wav, layout.DataOffset, _samples, layout.DataLength);
            _header = Marshal.AllocHGlobal(HeaderSize);
            Marshal.StructureToPtr(new WaveHeader { Data = _samples, BufferLength = (uint)layout.DataLength }, _header, false);
            return waveOutPrepareHeader(_device, _header, HeaderSize) == 0 && waveOutWrite(_device, _header, HeaderSize) == 0;
        }

        public bool Open(byte[] wav, WavVolume.Layout layout)
        {
            // The fmt chunk is the WAVEFORMATEX; a plain 16-byte PCM one lacks the trailing cbSize (0).
            var size = Math.Max(layout.FormatLength, 18);
            var format = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.Copy(new byte[size], 0, format, size);
                Marshal.Copy(wav, layout.FormatOffset, format, layout.FormatLength);
                if (waveOutOpen(out _device, WaveMapper, format, IntPtr.Zero, IntPtr.Zero, 0) == 0) return true;
                _device = IntPtr.Zero;
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(format);
            }
        }

        public void Dispose()
        {
            if (_device != IntPtr.Zero)
            {
                waveOutReset(_device);
                if (_header != IntPtr.Zero) waveOutUnprepareHeader(_device, _header, HeaderSize);
                waveOutClose(_device);
                _device = IntPtr.Zero;
            }
            if (_header != IntPtr.Zero) Marshal.FreeHGlobal(_header);
            if (_samples != IntPtr.Zero) Marshal.FreeHGlobal(_samples);
            _header = _samples = IntPtr.Zero;
        }
    }

    /// <summary>WAVEHDR.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHeader
    {
        public IntPtr Data;
        public uint BufferLength, BytesRecorded;
        public IntPtr User;
        public uint Flags, Loops;
        public IntPtr Next, Reserved;
    }

    [DllImport("winmm.dll")]
    private static extern int waveOutOpen(out IntPtr device, uint deviceId, IntPtr format, IntPtr callback, IntPtr instance, uint flags);

    [DllImport("winmm.dll")]
    private static extern int waveOutPrepareHeader(IntPtr device, IntPtr header, int size);

    [DllImport("winmm.dll")]
    private static extern int waveOutUnprepareHeader(IntPtr device, IntPtr header, int size);

    [DllImport("winmm.dll")]
    private static extern int waveOutWrite(IntPtr device, IntPtr header, int size);

    [DllImport("winmm.dll")]
    private static extern int waveOutReset(IntPtr device);

    [DllImport("winmm.dll")]
    private static extern int waveOutClose(IntPtr device);
}
