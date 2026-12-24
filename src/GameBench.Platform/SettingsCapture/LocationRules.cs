using System.Text.Json;
using System.Text.Json.Serialization;
using GameBench.Core.Settings;

namespace GameBench.Platform.SettingsCapture;

public sealed class FileRule
{
    public string Path { get; set; } = "";
    public SettingsFormat Format { get; set; }
    /// <summary>"unreal", "unreal3"... decides which documented key names apply.</summary>
    public string Engine { get; set; } = "";
    /// <summary>The whole file is video settings, so keys need not match a graphics term (the deny list still applies).</summary>
    public bool GraphicsOnly { get; set; }
    public List<string> Sections { get; set; } = new();
}

public sealed class GameRule
{
    public string Id { get; set; } = "";
    /// <summary>Matched against the game name with everything but letters and digits removed.</summary>
    public List<string> Names { get; set; } = new();
    public List<string> SteamAppIds { get; set; } = new();
    /// <summary>Also matched by the game's program name, for libraries that list it under another title.</summary>
    public List<string> Exes { get; set; } = new();
    public List<FileRule> Files { get; set; } = new();
}

public sealed class EngineRule
{
    public string Engine { get; set; } = "";
    /// <summary>Values of GameRecord.Engine this applies to. Games of unknown engine are tried against every engine rule.</summary>
    public List<string> Detect { get; set; } = new();
    public bool UnityRegistry { get; set; }
    public List<FileRule> Files { get; set; } = new();
}

/// <summary>
/// Where games keep their settings. To add a game, add an entry to the JSON below; no C# is needed.
/// Tokens: {Documents} {SavedGames} {LocalAppData} {AppData} {LocalLow} {UserProfile} {InstallDir}, then {GameName} and
/// {Project} (Unreal project folder). "*" matches within one folder or file name. A path must start with a token.
/// </summary>
public sealed class LocationRules
{
    public List<GameRule> Games { get; set; } = new();
    public List<EngineRule> Engines { get; set; } = new();

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static LocationRules Parse(string json) =>
        JsonSerializer.Deserialize<LocationRules>(json, Options) ?? throw new InvalidDataException("Empty location rules");

    public static LocationRules BuiltIn() => Parse(BuiltInJson);

    public const string BuiltInJson = """
    {
      "games": [
        { "id": "apex-legends", "names": ["apexlegends"], "steamAppIds": ["1172470"], "files": [
          { "path": "{SavedGames}/Respawn/Apex/local/videoconfig.txt", "format": "KeyValues", "engine": "source", "graphicsOnly": true },
          { "path": "{SavedGames}/Respawn/Apex/local/settings.cfg", "format": "Cvar", "engine": "source" },
          { "path": "{SavedGames}/Respawn/Apex/profile/profile.cfg", "format": "Cvar", "engine": "source" } ] },
        { "id": "battlefield-6", "names": ["battlefield6"], "steamAppIds": ["2807960"], "exes": ["bf6.exe"], "files": [
          { "path": "{Documents}/Battlefield 6/settings/PROFSAVE*_profile", "format": "Cvar", "engine": "frostbite" },
          { "path": "{Documents}/Battlefield 6/settings/steam/PROFSAVE*_profile", "format": "Cvar", "engine": "frostbite" } ] },
        { "id": "ea-sports-fc-27", "names": ["easportsfc27"], "files": [
          { "path": "{LocalAppData}/EA SPORTS FC 27/fcsetup.ini", "format": "Ini", "engine": "frostbite", "graphicsOnly": true },
          { "path": "{LocalAppData}/EA SPORTS FC 27/settings/overrideAutodetect.lua", "format": "Lua", "engine": "frostbite", "graphicsOnly": true },
          { "path": "{Documents}/FC 27/fcsetup.ini", "format": "Ini", "engine": "frostbite", "graphicsOnly": true } ] },
        { "id": "fortnite", "names": ["fortnite"], "files": [
          { "path": "{LocalAppData}/FortniteGame/Saved/Config/Windows*/GameUserSettings.ini", "format": "Ini", "engine": "unreal" } ] },
        { "id": "just-cause-4", "names": ["justcause4"], "steamAppIds": ["517630"], "files": [
          { "path": "{Documents}/Square Enix/Just Cause 4/LocalData/startup_settings.json", "format": "Json", "graphicsOnly": true } ] },
        { "id": "mortal-shell", "names": ["mortalshell"], "files": [
          { "path": "{Documents}/My Games/MortalShell/Dungeonhaven/Saved/Config/Windows*/GameUserSettings.ini", "format": "Ini", "engine": "unreal" },
          { "path": "{Documents}/My Games/MortalShell/Dungeonhaven/Saved/Config/Windows*/RayTracing.ini", "format": "Ini", "engine": "unreal" },
          { "path": "{LocalAppData}/Dungeonhaven/Saved/Config/Windows*/GameUserSettings.ini", "format": "Ini", "engine": "unreal" } ] },
        { "id": "planetside-2", "names": ["planetside2"], "steamAppIds": ["218230"], "files": [
          { "path": "{InstallDir}/UserOptions.ini", "format": "Ini", "engine": "forgelight", "sections": ["Display", "Rendering"] } ] },
        { "id": "rocket-league", "names": ["rocketleague"], "steamAppIds": ["252950"], "files": [
          { "path": "{Documents}/My Games/Rocket League/TAGame/Config/TASystemSettings.ini", "format": "Ini", "engine": "unreal3", "sections": ["SystemSettings"] } ] },
        { "id": "wolfenstein-2", "names": ["wolfensteinii"], "steamAppIds": ["612880"], "files": [
          { "path": "{SavedGames}/MachineGames/Wolfenstein II The New Colossus/base/*Config.local", "format": "Cvar", "engine": "idtech" } ] }
      ],
      "engines": [
        { "engine": "unreal", "detect": ["Unreal Engine 4/5", "Unreal Engine"], "files": [
          { "path": "{LocalAppData}/{Project}/Saved/Config/Windows*/GameUserSettings.ini", "format": "Ini", "engine": "unreal" },
          { "path": "{Documents}/My Games/{Project}/Saved/Config/Windows*/GameUserSettings.ini", "format": "Ini", "engine": "unreal" },
          { "path": "{Documents}/My Games/{GameName}/*/Saved/Config/Windows*/GameUserSettings.ini", "format": "Ini", "engine": "unreal" } ] },
        { "engine": "unreal3", "detect": ["Unreal Engine 3"], "files": [
          { "path": "{Documents}/My Games/{GameName}/*/Config/*SystemSettings.ini", "format": "Ini", "engine": "unreal3", "sections": ["SystemSettings"] } ] },
        { "engine": "unity", "detect": ["Unity"], "unityRegistry": true },
        { "engine": "source", "detect": ["Source", "Source (Respawn)"], "files": [
          { "path": "{InstallDir}/*/cfg/video.txt", "format": "KeyValues", "engine": "source", "graphicsOnly": true },
          { "path": "{InstallDir}/*/cfg/config.cfg", "format": "Cvar", "engine": "source" },
          { "path": "{SavedGames}/Respawn/{GameName}/local/videoconfig.txt", "format": "KeyValues", "engine": "source", "graphicsOnly": true } ] },
        { "engine": "idtech", "detect": ["id Tech"], "files": [
          { "path": "{SavedGames}/*/{GameName}/base/*Config.local", "format": "Cvar", "engine": "idtech" } ] },
        { "engine": "frostbite", "detect": ["Frostbite"], "files": [
          { "path": "{Documents}/{GameName}/settings/PROFSAVE*_profile", "format": "Cvar", "engine": "frostbite" },
          { "path": "{Documents}/{GameName}/settings/steam/PROFSAVE*_profile", "format": "Cvar", "engine": "frostbite" },
          { "path": "{LocalAppData}/{GameName}/fcsetup.ini", "format": "Ini", "engine": "frostbite", "graphicsOnly": true } ] }
      ]
    }
    """;
}
