using GameBench.Core.Settings;

namespace GameBench.App;

public sealed record SettingLine(SettingGroup Group, string Name, string Value, bool AsWritten);
public sealed record SettingSection(string Title, IReadOnlyList<SettingLine> Lines);

/// <summary>Settings shown in groups, in the order of their likely effect on performance.</summary>
public static class SettingLines
{
    /// <summary>A longer list shows this many and "Show all".</summary>
    public const int Shown = 12;

    public static string Title(SettingGroup group) => group switch
    {
        SettingGroup.Display => "Display", SettingGroup.Upscaling => "Upscaling", SettingGroup.FrameRate => "Frame rate",
        SettingGroup.RayTracing => "Ray tracing", SettingGroup.Preset => "Preset", SettingGroup.Shadows => "Shadows",
        SettingGroup.Lighting => "Lighting", SettingGroup.TexturesAndDetail => "Textures and detail", SettingGroup.Effects => "Effects",
        SettingGroup.Latency => "Delay and latency", _ => "Other graphics",
    };

    public static IReadOnlyList<SettingSection> Sections(IEnumerable<SettingLine> lines) =>
        lines.GroupBy(l => l.Group).OrderBy(g => g.Key).Select(g => new SettingSection(Title(g.Key), g.ToList())).ToList();
}
