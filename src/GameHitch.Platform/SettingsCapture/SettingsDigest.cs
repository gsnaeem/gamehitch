using System.Globalization;
using GameHitch.Core.Profiles;
using GameHitch.Core.Settings;
using GameHitch.Platform.Config;

namespace GameHitch.Platform.SettingsCapture;

/// <param name="Value">A name the game's menu would use where one is known, otherwise the file's own text.</param>
/// <param name="AsWritten">The value is exactly what the game's file says.</param>
/// <param name="Known">The name comes from a game profile or a documented list, not just from tidying the key.</param>
public sealed record SettingItem(SettingGroup Group, string Name, string Value, bool AsWritten, bool Known, string File);

/// <summary>
/// Turns a filtered snapshot into what a player reads: names for the settings, the frame limit, frame generation and the
/// resolution. It only looks at the snapshot, so the game's files are read in one place (<see cref="SettingsCapturer"/>).
/// </summary>
public static class SettingsDigest
{
    private const int MaxLabels = 60;
    private enum Kind { Raw, OnOff, Fps, Hz }

    // Battlefield 6 ("GstRender.Name value"). No published source maps the quality numbers to the menu's words.
    private static readonly Dictionary<string, (string Label, Kind Kind)> Frostbite = new (string, string, Kind)[]
    {
        ("ResolutionScale", "Resolution scale", Kind.Raw), ("FixedResolutionScale", "Fixed resolution scale", Kind.Raw),
        ("DRSEnabled", "Dynamic resolution", Kind.OnOff), ("DRSMinimumResolutionScale", "Dynamic resolution minimum", Kind.Raw), ("DRSFrameRateTarget", "Dynamic resolution target", Kind.Fps),
        ("NvidiaUpscalingTechnique", "Upscaling (NVIDIA)", Kind.Raw), ("AMDIntelUpscalingTechnique", "Upscaling (AMD/Intel)", Kind.Raw),
        ("AMDNvidiaUpscalingQuality", "Upscaling quality (AMD/NVIDIA)", Kind.Raw), ("IntelUpscalingQuality", "Upscaling quality (Intel)", Kind.Raw),
        ("NvidiaAntiAliasing", "Anti-aliasing (NVIDIA)", Kind.Raw), ("AMDIntelAntiAliasing", "Anti-aliasing (AMD/Intel)", Kind.Raw), ("NvidiaDLSSModel", "DLSS model", Kind.Raw),
        ("FrameGeneration", "Frame generation", Kind.Raw), ("NVIDIAFrameGenerationEnabled", "Frame generation (NVIDIA)", Kind.OnOff),
        ("NVIDIADynamicFrameGenerationEnabled", "Dynamic frame generation (NVIDIA)", Kind.OnOff), ("NvidiaMultiFrameGeneration", "Multi frame generation (NVIDIA)", Kind.Raw),
        ("AMDFrameGenerationEnabled", "Frame generation (AMD)", Kind.OnOff), ("IntelFrameGenerationEnabled", "Frame generation (Intel)", Kind.OnOff),
        ("IntelMultiFrameGeneration", "Multi frame generation (Intel)", Kind.Raw),
        ("FrameRateLimiterEnable", "Frame rate limiter", Kind.OnOff), ("FrameRateLimit", "Frame rate limit value", Kind.Fps), ("FutureFrameRendering", "Future frame rendering", Kind.Raw),
        ("VSyncMode", "V-Sync", Kind.Raw), ("NvidiaLowLatency", "Low latency (NVIDIA)", Kind.Raw), ("AMDLowLatency", "Low latency (AMD)", Kind.Raw), ("IntelLowLatency", "Low latency (Intel)", Kind.Raw),
        ("OverallGraphicsQuality", "Overall graphics preset", Kind.Raw), ("PerformanceMode", "Performance mode", Kind.Raw),
        ("TextureQuality", "Texture quality", Kind.Raw), ("TextureFiltering", "Texture filtering", Kind.Raw), ("MeshQuality", "Mesh quality", Kind.Raw),
        ("LightingQuality", "Lighting quality", Kind.Raw), ("ShadowQuality", "Shadow quality", Kind.Raw), ("SunShadowQuality", "Sun shadow quality", Kind.Raw),
        ("LocalLightShadowQuality", "Local light shadow quality", Kind.Raw), ("ShadowFiltering", "Shadow filtering", Kind.Raw), ("EffectsQuality", "Effects quality", Kind.Raw),
        ("PostProcessQuality", "Post process quality", Kind.Raw), ("ReflectionQuality", "Reflection quality", Kind.Raw), ("ScreenSpaceReflections", "Screen space reflections", Kind.Raw),
        ("AmbientOcclusion", "Ambient occlusion", Kind.Raw), ("RaytracingAmbientOcclusion", "Ray traced ambient occlusion", Kind.Raw),
        ("TerrainQuality", "Terrain quality", Kind.Raw), ("UndergrowthQuality", "Undergrowth quality", Kind.Raw), ("VolumetricQuality", "Volumetric quality", Kind.Raw),
        ("ShaderQuality", "Shader quality", Kind.Raw), ("FullscreenEnabled", "Fullscreen", Kind.OnOff), ("FullscreenMode", "Fullscreen mode", Kind.Raw),
        ("ResolutionHertz", "Refresh rate", Kind.Hz), ("Dx12Enabled", "DirectX 12", Kind.OnOff),
    }.ToDictionary(k => "GstRender." + k.Item1, k => (k.Item2, k.Item3), StringComparer.Ordinal);

    private static readonly string[] FrameGenFlags =
        { "NVIDIAFrameGenerationEnabled", "NVIDIADynamicFrameGenerationEnabled", "AMDFrameGenerationEnabled", "IntelFrameGenerationEnabled" };

    /// <summary>The first game profile that describes this game, whether or not its own file paths exist.</summary>
    public static GameProfile? ProfileFor(GameHitch.Core.GameRecord game, IEnumerable<GameProfile> profiles) =>
        profiles.FirstOrDefault(p => ProfileRepository.Matches(p, game));

    /// <summary>Every stored setting, once. Where two files hold the same one, the game's main file wins.</summary>
    public static IReadOnlyList<SettingItem> Items(GameSettingsSnapshot? snapshot, GameProfile? profile) => Merge(snapshot, profile).Items;

    /// <summary><see cref="Items"/>, and which other files held a different value for one of them.</summary>
    public static (IReadOnlyList<SettingItem> Items, IReadOnlyList<DifferingFile> Differing) Merge(GameSettingsSnapshot? snapshot, GameProfile? profile)
    {
        var items = new List<SettingItem>();
        var keys = new Dictionary<(string, string), SettingItem>();
        var names = new Dictionary<string, List<SettingItem>>(StringComparer.Ordinal);
        var differing = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var file in Ordered(snapshot))
            foreach (var e in file.Entries)
            {
                var key = (e.Section.ToLowerInvariant(), e.Key.ToLowerInvariant());
                var item = Describe(file, e, profile);
                var match = SettingMeanings.MatchName(item.Name);
                if (!names.TryGetValue(match, out var same)) names[match] = same = new();
                // already told by a file that counts for more
                var earlier = keys.TryGetValue(key, out var held) && held.File != file.Label ? new() { held }
                    : same.Where(i => i.File != file.Label).ToList();
                if (earlier.Count > 0)
                {
                    if (earlier.Any(i => Agree(i.Value, item.Value))) continue;
                    if (!differing.TryGetValue(file.Label, out var which)) differing[file.Label] = which = new(StringComparer.Ordinal);
                    which.Add(match);
                    continue;
                }
                if (!keys.TryAdd(key, item)) continue;
                // the same key in two sections reads as one line unless the values differ
                if (same.Any(i => i.Name == item.Name && i.Value == item.Value)) continue;
                same.Add(item);
                items.Add(item);
            }
        return (items.OrderBy(i => i.Group).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList(),
                differing.Select(d => new DifferingFile(d.Key, d.Value.Count)).OrderBy(d => d.File, StringComparer.Ordinal).ToList());
    }

    private static bool Agree(string a, string b)
    {
        static string Flag(string v) => v.Trim().ToLowerInvariant() switch { "true" or "on" => "1", "false" or "off" => "0", _ => v };
        return SettingsComparer.SameValue(Flag(a), Flag(b));
    }

    /// <summary>The main file first; files with no order among them go newest first.</summary>
    private static IEnumerable<SettingsFile> Ordered(GameSettingsSnapshot? s) =>
        (s?.Files ?? new()).Where(f => f.Status == SettingsFileStatus.Read && f.Entries.Count > 0)
        .OrderBy(f => f.Rank ?? int.MaxValue).ThenByDescending(f => f.ModifiedUtc);

    private static bool At(SettingEntry e, SettingLocator at) =>
        at.CfgKey is { } cfg ? e.Key.Equals(cfg, StringComparison.OrdinalIgnoreCase)
        : at.Key is { } key && e.Key.Equals(key, StringComparison.OrdinalIgnoreCase)
          && (at.Section is null || e.Section.Equals(at.Section, StringComparison.OrdinalIgnoreCase));

    private static SettingItem Describe(SettingsFile file, SettingEntry e, GameProfile? profile)
    {
        if (profile?.Settings.FirstOrDefault(s => At(e, s.Locator)) is { } setting)
        {
            // exact matches only: no nearest-level guessing, this records what was set
            var level = setting.Levels.FirstOrDefault(l => ConfigReader.ValueEquals(l.Value, e.Value));
            return new(SettingMeanings.Classify(e.Key), setting.Label, level is null ? e.Value : level.Label ?? level.Value, level is null, true, file.Label);
        }
        if (Frostbite.TryGetValue(e.Key, out var known))
        {
            var n = Number(e.Value);
            var (value, raw) = (known.Kind, n) switch
            {
                (Kind.OnOff, 0) => ("Off", false), (Kind.OnOff, 1) => ("On", false),
                (Kind.Fps, double f) => ($"{Format(f)} FPS", false), (Kind.Hz, double f) => ($"{Format(f)} Hz", false),
                (_, double f) => (Format(f), true), _ => (e.Value, true),
            };
            return new(SettingMeanings.Classify(e.Key), known.Label, value, raw, true, file.Label);
        }
        var d = SettingMeanings.Describe(file.Engine, e.Section, e.Key, e.Value);
        return new(d.Group, d.Name, d.Value, d.IsRaw, !d.IsRaw, file.Label);
    }

    /// <summary>Gives a compared setting the same name and value words as <see cref="Items"/>, so every screen agrees.</summary>
    public static SettingChange Rename(SettingChange change, GameProfile? profile)
    {
        var probe = new SettingEntry(change.Section, change.Key, "");
        if (!Frostbite.ContainsKey(change.Key) && profile?.Settings.Any(s => At(probe, s.Locator)) != true) return change;
        var file = new SettingsFile { Label = change.File };
        SettingItem Item(string value) => Describe(file, probe with { Value = value }, profile);
        var name = Item("").Name;
        if (!change.IsRaw) return change with { Name = name };       // the values already have a documented meaning
        var before = change.Before is null ? null : Item(change.Before);
        var after = change.After is null ? null : Item(change.After);
        return change with { Name = name, Before = before?.Value, After = after?.Value, IsRaw = before?.AsWritten == true || after?.AsWritten == true };
    }

    /// <summary>The short form that feeds the summary; null when the snapshot holds no setting.</summary>
    public static SettingsSnapshot? Digest(GameSettingsSnapshot? snapshot, GameProfile? profile)
    {
        var files = Ordered(snapshot).ToList();
        if (files.Count == 0) return null;
        var all = files.SelectMany(f => f.Entries.Select(e => (File: f, Entry: e))).ToList();
        SettingEntry? Find(string key) => all.FirstOrDefault(x => x.Entry.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Entry;
        double? Positive(string? text) => Number(text) is double v and > 0 ? v : null;

        var (items, differing) = Merge(snapshot, profile);
        bool frostbite = all.Any(x => x.Entry.Key.StartsWith("GstRender.", StringComparison.Ordinal));
        var digest = new SettingsSnapshot
        {
            ProfileId = profile?.Id ?? "", ProfileName = profile?.DisplayName ?? "", Verified = profile?.Verified ?? false,
            SourceFile = files[0].Label, SourceModifiedUtc = files[0].ModifiedUtc,
            DifferingFiles = differing.Count > 0 ? differing.ToList() : null,
        };
        // a game GameHitch knows about shows its curated settings; any other shows what its file holds
        bool curated = frostbite || profile is not null && items.Any(i => profile.Settings.Any(s => s.Label == i.Name));
        foreach (var i in items.Where(i => !curated || i.Known && (frostbite || profile!.Settings.Any(s => s.Label == i.Name)))
                     .OrderByDescending(i => i.Known).Take(MaxLabels))
            digest.Labels.TryAdd(i.Name, i.AsWritten ? $"{i.Value} (raw)" : i.Value);

        if (Positive(Find("GstRender.ResolutionWidth")?.Value ?? Find("ResolutionSizeX")?.Value ?? Find("ResX")?.Value) is double w
            && Positive(Find("GstRender.ResolutionHeight")?.Value ?? Find("ResolutionSizeY")?.Value ?? Find("ResY")?.Value) is double h)
            digest.Labels["Resolution"] = $"{Format(w)}x{Format(h)}";
        if (Find("bUseVSync")?.Value is { } vsync)
            digest.Labels["V-Sync"] = vsync.Equals("True", StringComparison.OrdinalIgnoreCase) ? "On" : vsync.Equals("False", StringComparison.OrdinalIgnoreCase) ? "Off" : $"{vsync} (raw)";
        if (profile?.Config.Adapter == "ue-gameusersettings" && Find("FullscreenMode")?.Value is { } mode) digest.Labels["Fullscreen mode"] = $"{mode} (raw)";

        double? limit = null;
        if (profile?.FrameCap is { } cap) limit = Positive(all.FirstOrDefault(x => At(x.Entry, cap.Locator)).Entry?.Value);
        else if (frostbite)
        {
            if (Number(Find("GstRender.FrameRateLimiterEnable")?.Value) == 1) limit = Positive(Find("GstRender.FrameRateLimit")?.Value);
        }
        else limit = Positive(all.FirstOrDefault(x => x.File.Engine == "unreal" && x.Entry.Key.Equals("FrameRateLimit", StringComparison.OrdinalIgnoreCase)).Entry?.Value);
        if (limit is double fps)
        {
            digest.FrameLimitFps = fps;                                  // 0 means no limit
            if (!frostbite) digest.Labels["Frame rate limit"] = $"{Format(fps)} FPS";
        }

        if (frostbite)
        {
            var flags = FrameGenFlags.Select(k => Find("GstRender." + k)).Where(e => e is not null).Select(e => Number(e!.Value)).ToList();
            if (flags.Any(f => f == 1)) digest.FrameGen = true;
            else if (flags.Count > 0 && flags.All(f => f == 0) && (Find("GstRender.FrameGeneration") is not { } fg || Number(fg.Value) == 0)) digest.FrameGen = false;
        }
        return digest;
    }

    private static double? Number(string? s) => double.TryParse(s?.TrimEnd('f'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;
    private static string Format(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>The files a profile names, as location rules, so games described only by a profile are still read.</summary>
    public static IEnumerable<GameRule> Rules(GameHitch.Core.GameRecord game, IEnumerable<GameProfile> profiles)
    {
        // engine-wide profiles (matched by exe pattern) are covered by the engine rules
        var profile = ProfileFor(game, profiles);
        if (profile is null || profile.Match is { SteamAppId: null, EpicAppName: null, NameContains.Count: 0, ExeNames.Count: 0 }) yield break;
        var name = new string(game.Name.Where(char.IsAsciiLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        if (name.Length == 0) yield break;
        var files = profile.Config.Files.Select(f => new FileRule
        {
            Path = f.PathTemplate.Replace("%LOCALAPPDATA%", "{LocalAppData}", StringComparison.OrdinalIgnoreCase)
                .Replace("%APPDATA%", "{AppData}", StringComparison.OrdinalIgnoreCase)
                .Replace("%USERPROFILE%", "{UserProfile}", StringComparison.OrdinalIgnoreCase).Replace('\\', '/'),
            Format = f.Format.Equals("kv-cfg", StringComparison.OrdinalIgnoreCase) ? SettingsFormat.KeyValues : SettingsFormat.Ini,
            Engine = profile.Config.Adapter == "ue-gameusersettings" ? "unreal" : "",
        }).ToList();
        yield return new GameRule { Id = profile.Id, Names = new() { name }, Files = files };
    }
}
