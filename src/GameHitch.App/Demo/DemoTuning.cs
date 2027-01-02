using GameHitch.Core.Settings.Tuning;

namespace GameHitch.App;

/// <summary>A small made-up table for screenshots of the invented recordings. None of these ratings is a real fact about a game.</summary>
internal sealed class DemoTuning : ITuningTable
{
    private static readonly TuningValue[] Levels = { new("0", "Low"), new("1", "Medium"), new("2", "High"), new("3", "Ultra"), new("4", "Extreme") };

    private static TuningEntry Choice(string key, string name, Affects affects, Rating cost, Rating visual, double saving) =>
        new("", null, "GstRender." + key, name, Levels, affects, cost, visual, saving, "made up for screenshots");

    private static readonly TuningEntry[] Entries =
    {
        new("", null, "GstRender.ResolutionScale", "Resolution scale", Array.Empty<TuningValue>(), Affects.Graphics | Affects.GraphicsMemory,
            Rating.High, Rating.High, 0.12, "made up for screenshots", 50, 100),
        Choice("ShadowQuality", "Shadow quality", Affects.Graphics | Affects.Processor, Rating.High, Rating.Medium, 0.07),
        Choice("LightingQuality", "Lighting quality", Affects.Graphics, Rating.Medium, Rating.Medium, 0.05),
        Choice("VolumetricQuality", "Volumetric quality", Affects.Graphics, Rating.Medium, Rating.Low, 0.04),
        Choice("EffectsQuality", "Effects quality", Affects.Graphics, Rating.Low, Rating.Low, 0.02),
        Choice("MeshQuality", "Mesh quality", Affects.Processor, Rating.Medium, Rating.Medium, 0.05),
        Choice("TextureQuality", "Texture quality", Affects.GraphicsMemory, Rating.Low, Rating.High, 0.01),
    };

    public TuningEntry? Find(string engine, string section, string key) => Entries.FirstOrDefault(e => e.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
}
