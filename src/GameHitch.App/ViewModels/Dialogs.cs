namespace GameHitch.App;

/// <summary>The questions asked by the app itself.</summary>
public static class Dialogs
{
    public static Dialog KeepsRunning(string hotkey) => new()
    {
        Title = "GameHitch keeps running",
        Message = $"It waits next to the clock so {hotkey} still works in your game. Right click that icon to quit.",
        Buttons = new DialogButton[] { new("Quit instead", "Ghost", 2), new("Keep it running", "Primary", 1) },
    };

    public static Dialog QuitWhileRecording() => new()
    {
        Title = "You're still recording",
        Message = "Quitting stops the recording and saves it first.",
        Buttons = new DialogButton[] { new("Keep recording", "Ghost", 0), new("Stop, save and quit", "Primary", 1) },
    };
}
