using System.IO;
namespace GameBench.App;

public enum Cue { Started, Stopped, Saved, Error }

/// <summary>
/// GameBench's own short sounds, generated here (no audio files): start rises, stop falls, saved is a small chime,
/// and an error is a low double buzz. 44.1 kHz mono 16-bit WAV.
/// </summary>
public static class Tones
{
    public const int Rate = 44100;

    private readonly record struct Note(double Start, double Length, double Hz, double Gain, double Decay, double Third = 0);

    private static Note[] Score(Cue cue) => cue switch
    {
        Cue.Started => new[] { new Note(0, 0.11, 523.25, 0.8, 14), new Note(0.09, 0.19, 783.99, 0.9, 12) },
        Cue.Stopped => new[] { new Note(0, 0.11, 783.99, 0.8, 14), new Note(0.09, 0.19, 523.25, 0.9, 12) },
        Cue.Saved => new[] { new Note(0, 0.40, 659.25, 0.55, 9), new Note(0.07, 0.40, 830.61, 0.5, 9), new Note(0.14, 0.46, 987.77, 0.6, 8) },
        _ => new[] { new Note(0, 0.14, 196.00, 0.9, 6, 0.35), new Note(0.19, 0.20, 185.00, 0.9, 6, 0.35) },
    };

    /// <param name="volume">0 to 100.</param>
    public static byte[] Wav(Cue cue, int volume)
    {
        var notes = Score(cue);
        var samples = new double[(int)(notes.Max(n => n.Start + n.Length) * Rate) + 1];
        foreach (var n in notes)
        {
            int first = (int)(n.Start * Rate), count = (int)(n.Length * Rate);
            for (int i = 0; i < count && first + i < samples.Length; i++)
            {
                double t = i / (double)Rate;
                double envelope = Math.Min(1, t / 0.006) * Math.Exp(-n.Decay * t) * Math.Min(1, (n.Length - t) / 0.02);   // no clicks
                double wave = Math.Sin(2 * Math.PI * n.Hz * t) + n.Third * Math.Sin(2 * Math.PI * 3 * n.Hz * t);
                samples[first + i] += wave * envelope * n.Gain;
            }
        }

        double peak = Math.Max(1e-9, samples.Max(Math.Abs));
        double v = Math.Clamp(volume, 0, 100) / 100.0;
        double level = 0.55 * v * v / peak;          // squared: the slider feels even to the ear
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write("RIFF"u8); w.Write(36 + samples.Length * 2); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(Rate); w.Write(Rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(samples.Length * 2);
        foreach (var s in samples) w.Write((short)Math.Round(s * level * short.MaxValue));
        w.Flush();
        return ms.ToArray();
    }
}
