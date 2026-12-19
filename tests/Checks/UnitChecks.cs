using System.Runtime.CompilerServices;
using WindowProbe;

internal static class UnitChecks
{
    // Model fixed physical non-client margins. Every call, even a rejected one, counts as a write.
    private sealed class Desktop(WindowInfo? current) : IDesktop
    {
        public WindowInfo? Current { get; set; } = current;
        public List<Bounds> Writes { get; } = [];
        public int Error { get; set; }
        public bool IgnorePlacement { get; set; }

        public WindowInfo? Read(nint handle) => Current?.Key.Handle == handle ? Current : null;

        public int Place(Identity expected, Bounds frame)
        {
            Writes.Add(frame);
            if (Current is not { } old || old.Key != expected)
                throw new InvalidOperationException("尝试调整失效窗口");
            if (Error != 0) return Error;
            if (!IgnorePlacement)
                Current = old with
                {
                    Frame = frame,
                    Client = new(old.Client.Width + frame.Width - old.Frame.Width,
                                 old.Client.Height + frame.Height - old.Frame.Height)
                };
            return 0;
        }
    }

    public static int Run()
    {
        int count = 0;
        void Check(bool ok, string context = "", [CallerLineNumber] int line = 0,
                   [CallerArgumentExpression(nameof(ok))] string? expression = null)
        {
            if (!ok) throw new InvalidOperationException($"UnitChecks.cs 第 {line} 行失败  {expression}  {context}");
            count++;
        }

        Check(Pixels.Parse(" 2880", "1600 ", out var parsed) && parsed == new Pixels(2880, 1600));
        Check(Pixels.Parse("1", "32767", out _));
        foreach (string invalid in new[] { "", " ", "0", "-1", "+2", "1.5", "2e3", "1 2", "32768", "2147483648" })
        {
            Check(!Pixels.Parse(invalid, "720", out _), invalid);
            Check(!Pixels.Parse("1280", invalid, out _), invalid);
        }
        Check(default(Pixels).Ratio == "—");
        Check(Pixels.Presets.SequenceEqual(new Pixels[] {
            new(2560, 1440), new(2880, 1600), new(2880, 1800),
            new(3200, 1800), new(3440, 1440), new(3840, 2160)
        }));
        Check(Pixels.Presets.Select(p => p.Ratio).SequenceEqual(new[] { "16:9", "9:5", "8:5", "16:9", "43:18", "16:9" }));
        var available = new Pixels(2542, 1333);
        Check(Pixels.Presets.Select(p => p.FitWithin(available)).SequenceEqual(new Pixels[] {
            new(2368, 1332), new(2394, 1330), new(2128, 1330), new(2368, 1332),
            new(2537, 1062), new(2368, 1332)
        }));
        Check(new Pixels(1280, 720).FitWithin(available) == new Pixels(1280, 720));
        Check(!new Pixels(3001, 1999).FitWithin(available).Valid);
        Check(!default(Pixels).FitWithin(available).Valid);
        Check(!new Pixels(16,9).FitWithin(new(0, 72)).Valid);

        foreach (var (id, process, title) in new[] {
            ("wuwa", "client-win64-shipping", "鸣潮"),
            ("promilia", "AzurPromilia", "蓝色星原：旅谣"),
            ("starrail", "STARRAIL", "Honkai: Star Rail")
        })
        {
            var profile = Profile.Games.Single(g => g.Id == id);
            Check(profile.Matches(process, title), id);
            Check(!profile.Matches("Launcher", title), id);
            Check(!profile.Matches(process, "Other Window"), id);
            foreach (string suffix in new[] { "launcher", "UPDATER", "Crash", "登录", "启动器", "更新器", "错误" })
                Check(!profile.Matches(process, $"{title} {suffix}"), id + suffix);
        }

        var key = new Identity(42, 17, 61234567890, 7, "TestWindow", 99);
        var window = new WindowInfo(key, "StretchFixture", new(-1800, 40, 824, 560), new(800, 500),
            0x00C40000, 0, new(-1920, -120, 1920, 1080), "Left", 144, false, false);
        var target = new Pixels(1000, 600);
        var center = new Bounds(-1472, 90, 1024, 660);
        var oversized = new Pixels(3200, 1800);
        var popup = window with { Style = 0x80000000 };
        Check(window.WorkClient == new Pixels(1896, 1020));
        foreach (var preset in Pixels.Presets)
        {
            var fit = preset.FitWithin(window.WorkClient);
            Check(fit.Ratio == preset.Ratio && window.Plan(fit, Position.Center).Fits(window.Work));
        }
        Check(window.Ordinary && window.Resizable && window.Mode == "窗口化");
        Check(!popup.Ordinary && popup.Mode == "无边框候选");
        Check((window with { Style = 0 }).Mode == "未知");
        Check(window.Plan(target, Position.Center) == center);
        Check(window.Plan(target, Position.Left) == center with { X = -1920 });
        Check(window.Plan(target, Position.Right) == center with { X = -1024 });
        Check(window.Plan(target, Position.Keep) == center with { X = -1800, Y = 40 });
        var offscreen = window with { Frame = new(-900, -200, 824, 560) };
        Check(offscreen.Plan(target, Position.Keep) == new Bounds(-1024, -120, 1024, 660));
        var at96 = window with { Dpi = 96, Frame = new(-1800, 40, 816, 540) };
        Check(at96.Plan(target, Position.Center) == new Bounds(-1468, 100, 1016, 640));
        Check(window.Plan(oversized, Position.Right) == new Bounds(-1920, -120, 3224, 1860));
        Check(window.Plan(new(1896, 1020), Position.Center).Fits(window.Work));
        Check(!window.Plan(new(1897, 1020), Position.Center).Fits(window.Work));

        var desktop = new Desktop(window);
        bool permitted = false;
        var trial = new Trial(desktop, k => permitted && k == key);
        Outcome Apply() => trial.Apply(window, target, Position.Center, false);
        Check(!Apply().Success && desktop.Writes.Count == 0);
        permitted = true;
        Check(!trial.Apply(window, window.Client, Position.Keep, false).Success);
        Check(!trial.Apply(window, default, Position.Center, true).Success);
        Check(!trial.Apply(window, new(32767, 1), Position.Center, true).Success);
        Check(!trial.Apply(window, oversized, Position.Center, false).Success);
        foreach (var changed in new WindowInfo?[] {
            null, popup, at96, window with { Minimized = true }, window with { Maximized = true },
            window with { Style = 0x00C00000 }, window with { ExStyle = 1 },
            window with { Work = new(0, 0, 1920, 1080) }, window with { Key = key with { Generation = 100 } }
        })
        {
            desktop.Current = changed;
            Check(!Apply().Success && trial.Original is null && desktop.Writes.Count == 0);
        }

        desktop.Current = window;
        desktop.Error = 5;
        Check(Apply() is { Success: false, Code: 5 });
        Check(trial.Original is null && trial.Requested is null && !trial.Restore().Success);
        Check(desktop.Writes.Count == 1);
        desktop.Error = 0;
        desktop.Writes.Clear();
        Check(Apply().Success && trial.Original == window && trial.Requested == target);
        Check(!Apply().Success);
        Check(trial.Observe() is { Success: true, Observed.Client: var actual } && actual == target);
        Check(trial.Observe().Success && desktop.Writes.SequenceEqual(new[] { center }));
        Check(trial.Restore().Success && desktop.Current == window);
        Check(!trial.Restore().Success && !trial.Observe().Success && trial.Original is null && trial.Requested is null);
        Check(desktop.Writes.SequenceEqual(new[] { center, window.Frame }));

        desktop.Writes.Clear();
        Check(trial.Apply(window, oversized, Position.Right, true).Success);
        Check(desktop.Writes.Single() == new Bounds(-1920, -120, 3224, 1860));
        desktop.Current = window; // Target snapped back on its own.
        Check(!trial.Observe().Success && !trial.Observe().Success);
        Check(trial.Restore().Success && desktop.Writes.Count == 1);

        desktop.Writes.Clear();
        Check(Apply().Success);
        var resized = desktop.Current!;
        desktop.Current = null;
        Check(!trial.Observe().Success && !trial.Restore().Success && desktop.Writes.Count == 1);
        desktop.Current = resized with { ExStyle = 1 };
        Check(!trial.Restore().Success && desktop.Writes.Count == 1);
        foreach (var changed in new[] { resized with { Dpi = 120 }, resized with { Monitor = "Other" },
            resized with { Work = new(0,0,800,600) } })
        {
            desktop.Current = changed;
            Check(!trial.Restore().Success && desktop.Writes.Count == 1);
        }
        desktop.Current = resized;
        desktop.Error = 5;
        Check(trial.Restore() is { Success: false, Code: 5 } && trial.Original == window);
        desktop.Error = 0;
        desktop.IgnorePlacement = true;
        Check(!trial.Restore().Success && trial.Original == window);
        desktop.IgnorePlacement = false;
        Check(trial.Restore().Success && desktop.Current == window && desktop.Writes.Count == 4);

        foreach (var replacement in new[] {
            key with { ProcessId = 18 }, key with { Started = 61234567891 },
            key with { ThreadId = 8 }, key with { ClassName = "Other" }, key with { Generation = 100 }
        })
        {
            desktop.Current = window;
            desktop.Writes.Clear();
            Check(Apply().Success);
            desktop.Current = resized with { Key = replacement };
            Check(!trial.Observe().Success && !trial.Restore().Success);
            Check(trial.Original is null && trial.Requested is null && desktop.Writes.Count == 1);
        }
        desktop.Current = window;
        desktop.Writes.Clear();
        Check(Apply().Success);
        permitted = false;
        Check(!trial.Restore().Success && trial.Original is null && desktop.Writes.Count == 1);
        return count;
    }
}
