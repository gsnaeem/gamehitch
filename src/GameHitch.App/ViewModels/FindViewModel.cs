using System.Windows.Input;
using GameHitch.Core;
using GameHitch.Core.Settings;
using GameHitch.Platform.SettingsCapture;

namespace GameHitch.App;

public enum FindStep { Closed, Choose, ChangeIt, Working, Results, Confirm, Message }

public sealed record CandidateRow(string File, string Detail, string Path, IReadOnlyList<string> Preview, ChosenFile Choice)
{
    public string AccessibleName => $"Use {File}. {Detail}";
    public string PreviewText => string.Join(" · ", Preview);
}

/// <summary>"Find my settings": GameHitch looks for the file while the player changes a setting, or the player picks it.</summary>
public sealed class FindViewModel : Observable
{
    private const int PreviewLines = 5;
    private readonly AppServices _s;
    private CancellationTokenSource _cancel = new();
    private SettingsCapturer? _capturer;
    private SettingsListing? _listing;
    private GameRecord? _game;
    private ChosenFile? _picked;

    public FindViewModel(AppServices s)
    {
        _s = s;
        StartCommand = new RelayCommand(() => Pending = StartAsync());
        DoneCommand = new RelayCommand(() => Pending = DoneAsync());
        PickCommand = new RelayCommand(() => Pending = PickAsync());
        UseCommand = new RelayCommand(p => { if (p is CandidateRow row) Remember(row.Choice); });
        ConfirmCommand = new RelayCommand(() => { if (_picked is { } choice) Remember(choice); });
        ForgetCommand = new RelayCommand(Forget);
        BackCommand = new RelayCommand(() => { Stop(); Go(FindStep.Choose); });
        CloseCommand = new RelayCommand(Close);
    }

    public ICommand StartCommand { get; }
    public ICommand DoneCommand { get; }
    public ICommand PickCommand { get; }
    public ICommand UseCommand { get; }
    public ICommand ConfirmCommand { get; }
    public ICommand ForgetCommand { get; }
    public ICommand BackCommand { get; }
    public ICommand CloseCommand { get; }
    /// <summary>The scan or check under way, for tests.</summary>
    public Task Pending { get; private set; } = Task.CompletedTask;

    public FindStep Step { get; private set; }
    public bool IsOpen => Step != FindStep.Closed;
    public bool IsChoose => Step == FindStep.Choose;
    public bool IsChangeIt => Step == FindStep.ChangeIt;
    public bool IsWorking => Step == FindStep.Working;
    public bool IsResults => Step == FindStep.Results;
    public bool IsConfirm => Step == FindStep.Confirm;
    public bool IsMessage => Step == FindStep.Message;
    public bool CanGoBack => Step is FindStep.ChangeIt or FindStep.Results or FindStep.Confirm || IsMessage && !_finished;
    public string CloseText => _finished ? "Close" : "Cancel";
    private bool _finished;

    public string Title => _game is null ? "" : $"Find settings for {_game.Name}";
    public string Message { get; private set; } = "";
    public bool HasChoice { get; private set; }
    public bool CanForget => IsChoose && HasChoice;
    public IReadOnlyList<CandidateRow> Candidates { get; private set; } = Array.Empty<CandidateRow>();
    public string ConfirmPath { get; private set; } = "";
    public IReadOnlyList<string> ConfirmPreview { get; private set; } = Array.Empty<string>();

    /// <summary>Screenshots only: shows one step with invented content, without looking at any file.</summary>
    internal void Preview(GameRecord game, FindStep step, string message = "", bool hasChoice = false, bool finished = false,
                          IReadOnlyList<CandidateRow>? candidates = null, string path = "", IReadOnlyList<string>? lines = null)
    {
        _game = game; HasChoice = hasChoice;
        Candidates = candidates ?? Array.Empty<CandidateRow>();
        ConfirmPath = path; ConfirmPreview = lines ?? Array.Empty<string>();
        Go(step, message, finished);
    }

    public void Open(GameRecord game)
    {
        Stop();
        _game = game; _listing = null; _capturer = null;
        HasChoice = _s.Capturer(game).HasChoice(game);
        Go(FindStep.Choose);
    }

    public void Close()
    {
        Stop();
        _listing = null; _capturer = null;             // the listing holds personal paths: keep it no longer than needed
        Candidates = Array.Empty<CandidateRow>();
        Go(FindStep.Closed);
    }

    /// <summary>A recording began: stop looking through files at once.</summary>
    public void OnRecorderChanged()
    {
        if (Step == FindStep.Working && _s.Measuring) { Stop(); Refuse(); }
    }

    private void Stop() { _cancel.Cancel(); _cancel = new CancellationTokenSource(); }

    private void Go(FindStep step, string message = "", bool finished = false)
    {
        Step = step; Message = message; _finished = finished;
        RaiseAll();
    }

    private void Refuse() => Go(FindStep.Message, "You're recording. GameHitch doesn't look through files then. Finish the recording and try again.");

    /// <summary>Runs file work off the UI thread. Its result is dropped if the player has moved on.</summary>
    private async Task Work<T>(string message, Func<CancellationToken, T> work, Action<T> show)
    {
        if (_s.Measuring) { Refuse(); return; }
        Stop();
        var cancel = _cancel.Token;
        Go(FindStep.Working, message);
        try
        {
            var result = await Task.Run(() => work(cancel), cancel);
            if (!cancel.IsCancellationRequested) show(result);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (cancel.IsCancellationRequested) return;
            _s.Log("Finding settings failed: " + ex.GetType().Name);          // the message could quote a path
            Go(FindStep.Message, "Something went wrong while looking. Try again, or pick the file yourself.");
        }
    }

    private Task StartAsync()
    {
        if (_game is not { } game) return Task.CompletedTask;
        var capturer = _capturer = _s.Capturer(game);
        return Work("Noting which files are there now. This can take 20 seconds.", c => capturer.StartFind(game, c),
                    listing => { _listing = listing; Go(FindStep.ChangeIt); });
    }

    private Task DoneAsync()
    {
        if (_game is not { } game || _capturer is not { } capturer || _listing is not { } listing) return Task.CompletedTask;
        return Work("Looking for what changed. This can take 20 seconds.", c => capturer.FinishFind(game, listing, c), found =>
        {
            if (found.Count == 0)
            {
                Go(FindStep.Message, "No settings file changed. Check that you changed a graphics setting and closed the game, or pick the file yourself.");
                return;
            }
            Candidates = found.Select(f => new CandidateRow(System.IO.Path.GetFileName(f.Path), Detail(f), f.Path, Lines(f.Preview), f.Choice)).ToList();
            Go(FindStep.Results);
        });
    }

    private static string Detail(FindCandidate f) => f.ChangedKeys switch
    {
        null => $"This file changed. It holds {Count(f.GraphicsKeys)}.",
        0 => "The game saved this file, but no graphics setting in it changed.",
        1 => "1 setting in it changed.",
        var n => $"{n} settings in it changed.",
    };

    private static string Count(int n) => n == 1 ? "1 graphics setting" : $"{n} graphics settings";

    private static IReadOnlyList<string> Lines(IReadOnlyList<SettingEntry> entries)
    {
        var lines = entries.Take(PreviewLines).Select(e => $"{SettingMeanings.Tidy(e.Key)}: {e.Value}").ToList();
        if (entries.Count > PreviewLines) lines.Add($"and {entries.Count - PreviewLines} more");
        return lines;
    }

    private Task PickAsync()
    {
        if (_game is not { } game) return Task.CompletedTask;
        if (_s.Measuring) { Refuse(); return Task.CompletedTask; }
        if (_s.Outside.PickFile() is not { } path) return Task.CompletedTask;
        var capturer = _s.Capturer(game);
        return Work("Checking the file.", _ => capturer.CheckFile(game, path), check =>
        {
            if (!check.Usable || check.Choice is null) { Go(FindStep.Message, check.Message); return; }
            _picked = check.Choice; ConfirmPath = path; ConfirmPreview = Lines(check.Preview);
            Go(FindStep.Confirm, check.Message);
        });
    }

    private void Remember(ChosenFile choice)
    {
        if (_game is not { } game) return;
        try
        {
            _s.Capturer(game).Remember(game, new[] { choice });
            HasChoice = true; _listing = null;
            Go(FindStep.Message, "Done. GameHitch will use this file from your next recording.", finished: true);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            _s.Log("Saving the chosen settings file failed: " + ex.GetType().Name);
            Go(FindStep.Message, "GameHitch couldn't save your choice. Try again.");
        }
    }

    private void Forget()
    {
        if (_game is not { } game) return;
        try
        {
            _s.Capturer(game).Forget(game);
            HasChoice = false;
            Go(FindStep.Message, "Forgotten. From your next recording GameHitch looks for the settings itself.", finished: true);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            _s.Log("Forgetting the chosen settings file failed: " + ex.GetType().Name);
            Go(FindStep.Message, "GameHitch couldn't forget your choice. Try again.");
        }
    }
}
