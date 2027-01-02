using System.Globalization;
using System.Windows.Input;
using GameHitch.Core;
using GameHitch.Core.Settings.Changes;
using GameHitch.Platform.Changes;

namespace GameHitch.App;

/// <summary>The suggestion waiting for the player, exactly as the screen shows it.</summary>
/// <param name="Proposal">What Apply hands to the engine: nothing else is ever written.</param>
/// <param name="File">The full path, for the player only; the short label when the file isn't found.</param>
/// <param name="Status">Why it can't be applied right now, or that it can.</param>
public sealed record PendingChange(
    ChangeProposal Proposal, GameRecord? Game, string Name, string GameName, string From, string To, string InFile, string File,
    string Status, bool CanApply, string Suggested);

/// <summary>One earlier suggestion and what became of it.</summary>
/// <param name="Tone">"Good", "Warn", "Bad" or "" for how <paramref name="Note"/> should look.</param>
public sealed record PastChange(
    string Id, GameRecord? Game, string Title, string Values, string State, string Note, string Tone, string File, bool CanUndo)
{
    public bool HasNote => Note.Length > 0;
    public string UndoName => "Undo " + Title;
}

/// <summary>
/// The Changes page. A change is written only by <see cref="ApplyCommand"/> and <see cref="UndoCommand"/>, which are bound
/// to buttons and to nothing else.
/// </summary>
public sealed class ChangesViewModel : Observable
{
    public const string Ready = "Ready to apply. GameHitch saves a copy of the file first.";

    private readonly AppServices _s;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, (ChangeState, KeptState, ChangeDescription)> _described = new();
    private string? _announced;
    private bool _previewed;

    public ChangesViewModel(AppServices s)
    {
        _s = s;
        ApplyCommand = new RelayCommand(ApplyAsync);
        DismissCommand = new RelayCommand(DismissAsync);
        UndoCommand = new RelayCommand(UndoAsync);
    }

    /// <summary>A suggestion appeared that this run hasn't shown yet.</summary>
    public event Action? Arrived;

    public ICommand ApplyCommand { get; }
    public ICommand DismissCommand { get; }
    public ICommand UndoCommand { get; }

    private PendingChange? _pending;
    public PendingChange? Pending
    {
        get => _pending;
        private set { if (Set(ref _pending, value)) RaiseState(); }
    }

    private IReadOnlyList<PastChange> _history = Array.Empty<PastChange>();
    public IReadOnlyList<PastChange> History
    {
        get => _history;
        private set
        {
            if (_history.SequenceEqual(value)) return;          // the same rows: keep the buttons (and focus) where they are
            _history = value;
            Raise();
            RaiseState();
        }
    }

    private bool _enabled;
    public bool Enabled => _previewed ? _enabled : _s.Settings.AllowSettingChanges;
    public bool IsOff => !Enabled;
    public bool HasPending => Pending is not null;
    public bool NothingWaiting => Enabled && Pending is null;
    public bool HasHistory => History.Count > 0;
    /// <summary>The page is in the rail once changes are on, and stays there while there is something to undo.</summary>
    public bool ShowNav => Enabled || HasHistory;

    public void RaiseState()
    {
        foreach (var name in new[] { nameof(Enabled), nameof(IsOff), nameof(HasPending), nameof(NothingWaiting), nameof(HasHistory), nameof(ShowNav) }) Raise(name);
    }

    private string _message = "";
    /// <summary>What the last click did.</summary>
    public string Message { get => _message; private set { Set(ref _message, value); Raise(nameof(HasMessage)); } }
    public bool HasMessage => Message.Length > 0;
    private bool _problem;
    public bool MessageIsProblem { get => _problem; private set => Set(ref _problem, value); }

    private bool _busy;
    public bool Busy { get => _busy; private set { Set(ref _busy, value); Raise(nameof(NotBusy)); } }
    public bool NotBusy => !Busy;

    /// <summary>Forget what was worked out about past changes: the games were looked up again.</summary>
    public void Forget() { lock (_described) _described.Clear(); }

    // ---- reading -------------------------------------------------------------------------------------------------------

    /// <summary>Looks at everything again. Reads only, and not while a recording is being made.</summary>
    public async Task RefreshAsync()
    {
        if (_previewed || _s.Measuring) return;
        await _gate.WaitAsync();
        try
        {
            var (pending, history) = await Task.Run(Read);
            Pending = pending;
            History = history;
            RaiseState();
            if (pending is not null && pending.Proposal.Id != _announced)
            {
                _announced = pending.Proposal.Id;
                Arrived?.Invoke();
            }
        }
        catch (Exception ex) { _s.Log("Looking at suggested changes failed: " + ex.GetType().Name); }     // no message: it could quote a path
        finally { _gate.Release(); }
    }

    /// <summary>The cheap look, made now and then: only a new or gone suggestion causes a full one.</summary>
    public async Task PollAsync()
    {
        if (_previewed || _s.Measuring || !Enabled) return;
        if (await Task.Run(() => _s.Changes.Pending()?.Id) != Pending?.Proposal.Id) await RefreshAsync();
    }

    private (PendingChange?, IReadOnlyList<PastChange>) Read()
    {
        var games = _s.Games;
        GameRecord? Find(ChangeProposal p) => games.FirstOrDefault(g => SettingChanges.IsFor(p, g));

        PendingChange? pending = null;
        if (_s.Changes.Pending() is { } proposal)
        {
            var game = Find(proposal);
            pending = Card(game is null ? null : _s.Changes.Preview(proposal, game), proposal, game);
        }

        var records = _s.Changes.History();
        lock (_described)
        {
            foreach (var group in records.Where(r => !_described.TryGetValue(r.Proposal.Id, out var d) || d.Item1 != r.State || d.Item2 != r.Kept)
                         .GroupBy(r => r.Proposal.GameId))
            {
                var list = group.ToList();
                if (Find(list[0].Proposal) is not { } game) continue;
                foreach (var (record, description) in list.Zip(_s.Changes.Describe(list, game)))
                    _described[record.Proposal.Id] = (record.State, record.Kept, description);
            }
            return (pending, records.Select(r => Row(r,
                _described.TryGetValue(r.Proposal.Id, out var d) ? d.Item3 : null, Find(r.Proposal))).ToList());
        }
    }

    /// <param name="preview">Null when the game isn't found, so nothing can be checked.</param>
    internal static PendingChange Card(ChangePreview? preview, ChangeProposal p, GameRecord? game) => new(
        p, game,
        preview?.Name ?? p.Key,
        game?.Name ?? "a game GameHitch can't find",
        preview?.OldLabel ?? p.OldValue,
        preview?.NewLabel ?? p.NewValue,
        $"{(p.Section.Length > 0 ? $"[{p.Section}] " : "")}{p.Key}: {p.OldValue} → {p.NewValue}",
        preview?.FilePath ?? p.File,
        preview is null ? "GameHitch can't find this game on this PC right now, so it can't apply the change."
            : preview.CanApply ? Ready : preview.Message,
        preview?.CanApply == true,
        $"Suggested {When(p.CreatedUtc)}. It expires {When(p.CreatedUtc + SettingChanges.Lifetime)}.");

    internal static PastChange Row(ChangeRecord r, ChangeDescription? d, GameRecord? game)
    {
        var p = r.Proposal;
        bool undoable = r.State is ChangeState.Applied or ChangeState.Applying or ChangeState.Unverified;
        var (state, note, tone) = r.State switch
        {
            ChangeState.Applied => ($"Applied {When(r.AppliedUtc)}", r.Kept switch
            {
                KeptState.Kept => "The game kept it.",
                KeptState.NotKept => $"The game didn't keep it. Its file said {d?.FoundLabel ?? r.FoundValue} when GameHitch checked.",
                KeptState.Superseded => "A later change replaced it before GameHitch could check.",
                _ => "Record the game again to see whether it keeps this.",
            }, r.Kept switch { KeptState.Kept => "Good", KeptState.NotKept => "Warn", _ => "" }),
            ChangeState.Applying => ("Not finished", "GameHitch stopped while writing this. Undo puts the old value back if it was written.", "Warn"),
            ChangeState.Unverified => ($"Applied {When(r.AppliedUtc)}, not checked",
                "GameHitch saved the file but couldn't read it back to check it. Undo puts the old value back.", "Warn"),
            ChangeState.Undone => ($"Undone {When(r.UndoneUtc)}", "", ""),
            ChangeState.Failed => ("Failed", "The file didn't come out as expected. GameHitch kept a copy of it from before.", "Bad"),
            _ => ("Dismissed", "Nothing was written.", ""),
        };
        if (undoable && game is null) (note, tone) = ("GameHitch can't find this game right now, so it can't undo this.", "Warn");
        return new PastChange(p.Id, game, $"{d?.Name ?? r.Name} · {r.GameName}", $"{d?.OldLabel ?? p.OldValue} → {d?.NewLabel ?? p.NewValue}",
            state, note, tone, d?.FilePath ?? p.File, undoable && game is not null);
    }

    private static string When(DateTime? utc) =>
        utc is { } t ? t.ToLocalTime().ToString("MMM d, HH:mm", CultureInfo.InvariantCulture) : "";

    // ---- the player's clicks -------------------------------------------------------------------------------------------

    /// <summary>Only the card on screen, handed in by its own button.</summary>
    internal Task ApplyAsync(object? parameter) =>
        parameter is PendingChange { CanApply: true, Game: { } game } shown && shown == Pending
            ? Click(() => _s.Changes.Apply(shown.Proposal, game), shown.Proposal.Id,
                    "Changed. GameHitch saved a copy of the file first. Record again to see whether the game keeps it.")
            : Task.CompletedTask;

    internal Task DismissAsync(object? parameter) =>
        parameter is PendingChange shown
            ? Click(() => _s.Changes.Dismiss(shown.Proposal.Id), shown.Proposal.Id, "Dismissed. Nothing was written.")
            : Task.CompletedTask;

    internal Task UndoAsync(object? parameter) =>
        parameter is PastChange { CanUndo: true, Game: { } game } row
            ? Click(() => _s.Changes.Undo(row.Id, game), row.Id, null)
            : Task.CompletedTask;

    private async Task Click(Func<ChangeResult> work, string id, string? done)
    {
        if (Busy) return;
        Busy = true;
        try
        {
            Message = "";
            var result = await Task.Run(work);
            MessageIsProblem = !result.Ok;
            Message = result.Ok ? done ?? result.Message
                : result.Problem == ChangeProblem.RestoreFailed ? $"{result.Message} The copy is at {_s.Changes.BackupPath(id)}"
                : result.Message;
            await RefreshAsync();
        }
        finally { Busy = false; }
    }

    // ---- did the game keep it ------------------------------------------------------------------------------------------

    /// <summary>
    /// Looks at applied changes whose game has been recorded since. Call it at start-up and when a recording's settings are
    /// saved (<paramref name="recordingId"/>). Reads only.
    /// </summary>
    public async Task CheckKeptAsync(string? recordingId = null)
    {
        if (_previewed || _s.Measuring) return;
        try
        {
            await Task.Run(() =>
            {
                var open = _s.Changes.History()
                    .Where(r => r.State is ChangeState.Applied or ChangeState.Unverified && r.Kept == KeptState.NotChecked).ToList();
                if (open.Count == 0) return;
                var recordings = _s.Store.List().Where(m => recordingId is null || m.Id == recordingId).ToList();
                foreach (var change in open.Select(r => r.Proposal).DistinctBy(p => p.GameId))
                    if (_s.Games.FirstOrDefault(g => SettingChanges.IsFor(change, g)) is { } game
                        && recordings.Where(m => m.GameId == game.Id).Select(m => (DateTime?)m.CreatedUtc).Max() is { } newest)
                        _s.Changes.CheckKept(game, newest);
            });
        }
        catch (Exception ex) { _s.Log("Checking whether a game kept a change failed: " + ex.GetType().Name); }
        await RefreshAsync();
    }

    /// <summary>Made-up contents for off-screen screenshots.</summary>
    internal void Preview(bool enabled, PendingChange? pending, IReadOnlyList<PastChange> history, string message = "")
    {
        _previewed = true;
        _enabled = enabled;
        _announced = pending?.Proposal.Id;
        Pending = pending;
        History = history;
        Message = message;
        RaiseState();
    }
}
