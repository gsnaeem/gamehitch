using GameHitch.Core;
using GameHitch.Core.Profiles;
using GameHitch.Platform.Recording;

namespace GameHitch.Platform.SettingsCapture;

public static class GameCapturer
{
    /// <summary>
    /// The one way a reader for a game's settings is built. The app and the MCP server both use it, so a change suggested
    /// through one is found in the same file by the other.
    /// </summary>
    /// <param name="catalogue">The downloaded list of settings locations, or null when the player turned it off.</param>
    public static SettingsCapturer For(GameRecord game, IEnumerable<GameProfile> profiles, UserChoiceStore choices,
        LudusaviCatalogue? catalogue, UserFolders? folders = null, ICurrentUserRegistry? registry = null)
    {
        var rules = LocationRules.BuiltIn();
        rules.Games.AddRange(SettingsDigest.Rules(game, profiles));
        return new SettingsCapturer(rules, folders, registry, choices: choices, catalogue: catalogue);
    }
}
