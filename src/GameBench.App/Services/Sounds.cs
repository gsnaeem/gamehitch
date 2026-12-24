using System.IO;
using System.Media;

namespace GameBench.App;

public interface ISounds
{
    /// <param name="volume">0 to 100.</param>
    void Play(Cue cue, int volume);
}

/// <summary>Plays the generated cues. The game is full screen, so sound is the main feedback.</summary>
public sealed class WavSounds : ISounds
{
    private SoundPlayer? _player;       // kept so the stream isn't collected while it plays

    public void Play(Cue cue, int volume)
    {
        if (volume <= 0) return;
        try
        {
            _player?.Dispose();
            _player = new SoundPlayer(new MemoryStream(Tones.Wav(cue, volume)));
            _player.Play();
        }
        catch { /* no audio device */ }
    }
}
