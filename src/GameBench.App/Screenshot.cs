using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GameBench.Platform.Config;
using GameBench.Platform.Recording;

namespace GameBench.App;

/// <summary>
/// Developer/support tool: <c>--screenshot out.png [--page Record|Recordings|Games|Settings] [--compare] [--pick text]</c>.
/// Seeds three synthetic recordings into a THROWAWAY data folder (never the user's), renders the real window off-screen, saves a PNG.
/// </summary>
internal static class Screenshot
{
    private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var c = VisualTreeHelper.GetChild(parent, i);
            if (c is T hit) return hit;
            if (FindChild<T>(c) is { } deeper) return deeper;
        }
        return null;
    }

    public static async Task RenderAsync(string path, string page, bool compare, string? pick, double scroll = 0)
    {
        var data = Path.Combine(Path.GetTempPath(), "gb-demo-" + Guid.NewGuid().ToString("N")[..8]);
        Environment.SetEnvironmentVariable("GAMEBENCH_DATA", data);       // must happen before anything touches AppPaths
        try
        {
            var services = new AppServices();
            DemoData.Seed(services.Store, services.Profiles);
            var shell = new ShellViewModel(services);
            var w = new MainWindow { DataContext = shell, Left = -20000, Top = -20000, ShowInTaskbar = false, ShowActivated = false, Width = 1380, Height = 1900 };
            w.Show();
            await services.RescanAsync();

            shell.Recordings.Reload();
            var items = shell.Recordings.Items;
            shell.Recordings.Selected = (pick is null ? null : items.FirstOrDefault(i => i.Name.Contains(pick, StringComparison.OrdinalIgnoreCase))) ?? items.FirstOrDefault();
            if (compare) shell.Recordings.CompareTo = shell.Recordings.CompareChoices.FirstOrDefault(c => !c.IsNone) ?? RecordingItemVm.None;
            shell.Go(Enum.Parse<Page>(page, true));

            for (int i = 0; i < 40 && (shell.Recordings.IsLoading || (page == "Recordings" && !shell.Recordings.HasAnalysis)); i++) await Task.Delay(250);
            await w.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            await Task.Delay(600);
            w.UpdateLayout();
            if (scroll > 0 && FindChild<RecordingsView>(w) is { } rv) { rv.ScrollAnalysisTo(scroll); await Task.Delay(500); w.UpdateLayout(); }

            var rtb = new RenderTargetBitmap((int)w.ActualWidth, (int)w.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(w);
            var enc = new PngBitmapEncoder(); enc.Frames.Add(BitmapFrame.Create(rtb));
            using (var fs = File.Create(path)) enc.Save(fs);
            w.Close();
        }
        finally { try { Directory.Delete(data, true); } catch { } }
    }
}

internal static class VisualTreeExt { }

/// <summary>Synthetic recordings for screenshots and demos: a GPU-bound stretch, a CPU-bound stretch, a loading-screen gap and stalls.</summary>
internal static class DemoData
{
    private sealed record Seg(double Sec, double Gpu, double Cpu, double SpikeEvery = 0, double SpikeMs = 0, double Gap = 0, int Sync = 0);

    public static void Seed(RecordingStore store, ProfileRepository profiles)
    {
        Make(store, "20260301-201500-000", new DateTime(2026, 3, 1, 20, 15, 0, DateTimeKind.Local), "Battlefield 6", "bf6.exe", 4242, 1,
             "Ultra preset · DLSS Quality · RT off · Reflex On",
             new[] { new Seg(40, 5.5, 2.5, Gap: 25), new Seg(150, 11.8, 6.0, 25, 85), new Seg(110, 6.5, 9.2, 40, 70), new Seg(90, 13.2, 7.0, 30, 110) }, null);
        Make(store, "20260301-211000-000", new DateTime(2026, 3, 1, 21, 10, 0, DateTimeKind.Local), "Battlefield 6", "bf6.exe", 5150, 1,
             "High preset · DLSS Balanced · shadows Medium · RT off",
             new[] { new Seg(35, 5.0, 2.4, Gap: 20), new Seg(150, 8.4, 5.8, 60, 60), new Seg(110, 5.8, 8.6, 60, 55), new Seg(90, 9.5, 6.6, 45, 70) }, null);
        Make(store, "20260228-190000-000", new DateTime(2026, 2, 28, 19, 0, 0, DateTimeKind.Local), "Rocket League", "RocketLeague.exe", 3100, 1,
             "Everything on, quality detail",
             new[] { new Seg(240, 3.2, 6.1, 90, 35) }, RocketLeagueSnapshot(profiles));
    }

    private static SettingsSnapshot? RocketLeagueSnapshot(ProfileRepository profiles)
    {
        var p = profiles.Profiles.FirstOrDefault(x => x.Id == "rocket-league");
        if (p is null) return null;
        var levels = new Dictionary<string, int> { ["detail_mode"] = 2, ["dynamic_shadows"] = 1, ["ambient_occlusion"] = 1, ["bloom"] = 1, ["depth_of_field"] = 1, ["light_shafts"] = 1, ["lens_flares"] = 1, ["motion_blur"] = 0, ["anisotropy"] = 3, ["render_scale"] = 2 };
        var snap = new SettingsSnapshot { ProfileId = p.Id, ProfileName = p.DisplayName, Levels = levels };
        foreach (var s in p.Settings) if (levels.TryGetValue(s.Id, out var l)) snap.Labels[s.Label] = s.Levels[l].Label ?? s.Levels[l].Value;
        return snap;
    }

    private static void Make(RecordingStore store, string id, DateTime when, string game, string exe, int pid, int seed, string notes, Seg[] segs, SettingsSnapshot? snap)
    {
        var rng = new Random(seed + pid);
        var csv = store.CsvPath(id);
        double t = 0; int frames = 0;
        using (var w = new StreamWriter(csv))
        {
            w.WriteLine("Application,ProcessID,SwapChainAddress,PresentRuntime,SyncInterval,PresentFlags,AllowsTearing,PresentMode,FrameType,CPUStartTime,FrameTime,CPUBusy,CPUWait,GPULatency,GPUTime,GPUBusy,GPUWait,DisplayLatency");
            foreach (var s in segs)
            {
                double end = t + s.Sec, next = s.SpikeEvery > 0 ? t + s.SpikeEvery : double.MaxValue;
                while (t < end)
                {
                    double g = s.Gpu * (1 + (rng.NextDouble() - 0.5) * 0.10), c = s.Cpu * (1 + (rng.NextDouble() - 0.5) * 0.10), ft = Math.Max(g, c) * 1.02;
                    if (t >= next) { ft = s.SpikeMs * (0.8 + rng.NextDouble() * 0.5); g = 1.5; c = 2.0; next += s.SpikeEvery * (0.7 + rng.NextDouble() * 0.6); }
                    w.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{exe},{pid},0x1,DXGI,{s.Sync},0,1,Hardware: Independent Flip,Application,0,{ft:0.###},{Math.Min(c, ft):0.###},0,1,{Math.Min(g, ft):0.###},{Math.Min(g, ft):0.###},0,{ft + 7:0.##}"));
                    t += ft / 1000; frames++;
                }
                t += s.Gap;
            }
            for (int i = 0; i < 3000; i++) w.WriteLine("discord.exe,777,0x9,DXGI,1,0,0,Composed: Flip,Application,0,16.667,1,0,1,1,1,0,25");
        }
        var meta = new RecordingMeta
        {
            Id = id, CreatedUtc = when.ToUniversalTime(), GameId = "demo:" + game, GameName = game, Process = exe, Pid = pid, Swap = "0x1", DurationSec = t, Frames = frames,
            RefreshHz = 165, Gpu = "NVIDIA GeForce RTX 3080 Ti", Cpu = "AMD Ryzen 7 5800X", Notes = notes, Settings = snap,
            Title = $"{game} · {when:MMM d, HH:mm}",
            Processes = new() { new ProcessInfo { Name = exe, Pid = pid, Swap = "0x1", Frames = frames, DurationSec = t }, new ProcessInfo { Name = "discord.exe", Pid = 777, Swap = "0x9", Frames = 3000, DurationSec = 50 } },
        };
        try { var s = GameBench.Core.Solver.FrameStats.Summarize(PresentMonCsvQuick(csv, exe), 165, 3); meta.AvgFps = s.AvgFps; meta.P1Fps = s.P1Fps; } catch { }
        store.Save(meta);
    }

    private static IReadOnlyList<GameBench.Core.FrameRow> PresentMonCsvQuick(string csv, string exe) =>
        GameBench.Platform.Telemetry.PresentMonCsv.ReadAll(csv).Processes.First(p => p.Name == exe).Frames;
}
