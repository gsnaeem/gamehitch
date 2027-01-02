using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using GameHitch.Core;
using GameHitch.Core.Settings.Tuning;
using GameHitch.Platform;
using GameHitch.Platform.Changes;
using GameHitch.Platform.Config;
using GameHitch.Platform.Discovery;
using GameHitch.Platform.Engine;
using GameHitch.Platform.Recording;
using GameHitch.Platform.SettingsCapture;

namespace GameHitch.App;

/// <summary>
/// The one thing the MCP server can write: a suggestion for the player, kept in GameHitch's own data folder. It writes no
/// game file; only the app applies one, on the player's click. Nothing it returns holds a path, and backups are never read.
/// </summary>
public sealed class SettingProposals(RecordingQueries queries, Func<IReadOnlyList<GameRecord>> games, SettingChanges changes)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>As the app on this PC would do it. Nothing is read until something is suggested.</summary>
    public static SettingProposals OfThisPc(RecordingQueries queries, Action<string>? log = null)
    {
        var profiles = new Lazy<ProfileRepository>(ProfileRepository.Installed);
        var choices = new Lazy<UserChoiceStore>(() => new UserChoiceStore(AppPaths.Root));
        var catalogue = new Lazy<LudusaviCatalogue>(() => new LudusaviCatalogue(AppPaths.Root));     // never downloads here
        var changes = new SettingChanges(new ChangeStore(AppPaths.Root), DefaultTuning.Table,
            // the player's settings are read each time, so a switch flipped in the app counts at once
            game => GameCapturer.For(game, profiles.Value.Profiles, choices.Value,
                AppSettings.Load().LookUpSettingsLocations ? catalogue.Value : null),
            () => AppSettings.Load().AllowSettingChanges,
            game => SettingsDigest.ProfileFor(game, profiles.Value.Profiles));
        return new SettingProposals(queries, () => new GameScanner().Scan(log), changes);
    }

    /// <exception cref="QueryException">Nothing was saved; the message says why and holds no path.</exception>
    public string Propose(string recording, string? game, string section, string key, string value, string? file = null)
    {
        if (!changes.Enabled)
            throw new QueryException("Changing settings is turned off in GameHitch. The player can turn it on under Settings, Change game settings.");
        var (gameId, name) = queries.GameOf(recording, game);
        var record = games().FirstOrDefault(g => g.Id == gameId)
                     ?? throw new QueryException($"GameHitch can't find {name} installed on this PC now.");
        var result = changes.Propose(record, section, key, value, file);
        if (!result.Ok) throw new QueryException(result.Message);

        var preview = changes.Preview(result.Record!.Proposal, record);
        return JsonSerializer.Serialize(new
        {
            Saved = true, Applied = false, Game = name, Setting = preview.Name, From = preview.OldLabel, To = preview.NewLabel,
            File = result.Record.Proposal.File,
            CannotApplyYet = preview.CanApply ? null : preview.Message,
            Next = "Nothing has been changed. Ask the player to open GameHitch, go to Changes, and apply or dismiss it.",
        }, Json);
    }
}
