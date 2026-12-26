using GameHitch.Core.Settings;

namespace GameHitch.Tests;

public class SettingsDiffTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private static SettingsFile File(params (string key, string value)[] entries) => new()
    {
        Label = "{Documents}/g.ini", Engine = "unreal", Format = SettingsFormat.Ini, Status = SettingsFileStatus.Read, ModifiedUtc = T0.AddDays(-1),
        Hash = string.Join(";", entries.Select(e => e.key + e.value)),
        Entries = entries.Select(e => new SettingEntry(e.key.StartsWith("sg.") ? "ScalabilityGroups" : "", e.key, e.value)).ToList(),
    };

    private static GameSettingsSnapshot Snap(params SettingsFile[] files) => new() { GameId = "test:1", Files = files.ToList() };

    private static RecordingSettings Run(GameSettingsSnapshot? start, int minute = 0, GameSettingsSnapshot? later = null, SystemSettings? system = null) => new()
    {
        StartedUtc = T0.AddMinutes(minute), EndedUtc = T0.AddMinutes(minute + 5), Start = start, Later = later, System = system,
    };

    private static SettingsComparison Compare(GameSettingsSnapshot? a, GameSettingsSnapshot? b) => SettingsComparer.Compare(Run(a), Run(b, 10));

    [Fact]
    public void ChangedAddedRemovedSortedByRelevanceWithDocumentedNames()
    {
        var r = Compare(Snap(File(("sg.ShadowQuality", "1"), ("MotionBlur", "1"), ("ResolutionSizeX", "1920"))),
                        Snap(File(("sg.ShadowQuality", "3"), ("ResolutionSizeX", "2560"), ("GrassQuality", "2"))));
        Assert.Equal(ComparisonOutcome.Changed, r.Outcome);
        Assert.False(r.AskPlayer);
        Assert.Equal(new[] { "Resolution width", "Shadows", "Grass Quality", "Motion Blur" }, r.Changes.Select(c => c.Name));
        var shadows = r.Changes[1];
        Assert.Equal(("Medium", "Epic", false), (shadows.Before, shadows.After, shadows.IsRaw));
        Assert.Equal(ChangeKind.Added, r.Changes[2].Kind);
        Assert.True(r.Changes[2].IsRaw);
        Assert.Equal(ChangeKind.Removed, r.Changes[3].Kind);
    }

    [Fact]
    public void UndocumentedValueOfADocumentedKeyIsRaw()
    {
        var c = Assert.Single(Compare(Snap(File(("sg.ShadowQuality", "3"))), Snap(File(("sg.ShadowQuality", "4")))).Changes);
        Assert.Equal(("Shadows", "4", true), (c.Name, c.After, c.IsRaw));
    }

    [Fact]
    public void NoiseAndNumberFormattingAreNotChanges()
    {
        var r = Compare(
            Snap(File(("FrameRateLimit", "60.000000"), ("bUseVSync", "True"), ("WindowPosX", "10"), ("LastGPUBenchmarkResult", "1.5"), ("LaunchCount", "3"), ("bHasSeenNotice", "0"))),
            Snap(File(("FrameRateLimit", "60"), ("bUseVSync", "true"), ("WindowPosX", "99"), ("LastGPUBenchmarkResult", "2.5"), ("LaunchCount", "4"), ("bHasSeenNotice", "1"))));
        Assert.Equal(ComparisonOutcome.NoSavedChange, r.Outcome);
        Assert.Empty(r.Changes);
    }

    [Fact]
    public void UnchangedFileNeverClaimsNothingChanged()
    {
        var s = Snap(File(("sg.ShadowQuality", "1")));
        var r = Compare(s, s);
        Assert.Equal(ComparisonOutcome.NoSavedChange, r.Outcome);
        Assert.StartsWith("No saved change found.", r.Headline);
        Assert.Contains("doesn't prove nothing changed", r.Headline);
        Assert.True(r.AskPlayer);
    }

    [Fact]
    public void ASaveOnExitIsReportedWithItsUncertainty()
    {
        var old = Snap(File(("sg.ShadowQuality", "1")));
        var saved = File(("sg.ShadowQuality", "3")); saved.ModifiedUtc = T0.AddMinutes(20);
        var r = SettingsComparer.Compare(Run(old), Run(old, 10, later: Snap(saved)));
        Assert.Equal(ComparisonOutcome.SavedLater, r.Outcome);
        Assert.Equal("Shadows", Assert.Single(r.Changes).Name);
        Assert.Contains(r.Notices, n => n.Contains("after the second recording"));
        Assert.True(r.AskPlayer);
    }

    [Fact]
    public void SavesDuringTheFirstRecordingAreFlagged()
    {
        var old = Snap(File(("sg.ShadowQuality", "1")));
        var saved = File(("sg.ShadowQuality", "3")); saved.ModifiedUtc = T0.AddMinutes(2);
        var r = SettingsComparer.Compare(Run(old, later: Snap(saved)), Run(Snap(saved), 10));
        Assert.Equal(ComparisonOutcome.Changed, r.Outcome);
        Assert.Contains(r.Notices, n => n.Contains("during the first recording"));
        Assert.Contains(r.Notices, n => n.Contains("may be out of date"));
    }

    [Fact]
    public void NothingReadableFormatsDifferAndDifferentGames()
    {
        var binary = File(); binary.Status = SettingsFileStatus.Binary;
        Assert.Equal(ComparisonOutcome.NothingReadable, Compare(Snap(binary), Snap(binary)).Outcome);
        Assert.Equal(ComparisonOutcome.NothingReadable, Compare(null, Snap(File(("Width", "1")))).Outcome);

        var json = File(("Width", "1")); json.Format = SettingsFormat.Json;
        Assert.Equal(ComparisonOutcome.FormatsDiffer, Compare(Snap(File(("Width", "1"))), Snap(json)).Outcome);

        var other = Snap(File(("Width", "1"))); other.GameId = "test:2";
        Assert.Equal(ComparisonOutcome.DifferentGames, Compare(Snap(File(("Width", "1"))), other).Outcome);
    }

    [Fact]
    public void TruncatedFilesDoNotInventAdditions()
    {
        var a = File(("Width", "1")); var b = File(("Width", "2"), ("Height", "3")); b.Truncated = true;
        var r = Compare(Snap(a), Snap(b));
        Assert.Equal("Width", Assert.Single(r.Changes).Key);
        Assert.Contains(r.Notices, n => n.Contains("too long"));
    }

    [Fact]
    public void SystemSideAndPlayerNote()
    {
        var s = Snap(File(("Width", "1")));
        var a = Run(s, system: new SystemSettings { Width = 1920, Height = 1080, RefreshHz = 143.98, DriverVersion = "1.0", FrameCap = 0, Hags = true });
        var b = Run(s, 10, system: new SystemSettings { Width = 2560, Height = 1440, RefreshHz = 144.0, DriverVersion = "2.0", FrameCap = 90, GameMode = true })
            with { PlayerNote = "turned shadows down" };
        var r = SettingsComparer.Compare(a, b);
        Assert.Equal(new[] { "Display resolution", "Frame cap", "Graphics driver" }, r.SystemChanges.Select(c => c.Name));
        Assert.Equal("No limit", r.SystemChanges[1].Before);
        Assert.Equal("turned shadows down", r.PlayerNoteAfter);
    }

    [Fact]
    public void SnapshotJsonIsDeterministicRoundTripsAndIsCapped()
    {
        var files = Enumerable.Range(0, 6).Select(i =>
        {
            var f = File(Enumerable.Range(0, 600).Select(k => ($"ShadowQuality{k:D4}", "123456")).ToArray());
            f.Label = "{Documents}/" + (char)('f' - i);
            return f;
        }).ToArray();
        var json = SnapshotBuilder.ToJson(Snap(files));
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(json) <= SnapshotBuilder.MaxJsonBytes);
        var back = SnapshotBuilder.FromJson(json)!;
        Assert.Equal(json, SnapshotBuilder.ToJson(back));
        Assert.Equal("{Documents}/a", back.Files[0].Label);
        Assert.Contains(back.Files, f => f.Truncated);
        Assert.Null(SnapshotBuilder.FromJson("not json"));
    }
}
