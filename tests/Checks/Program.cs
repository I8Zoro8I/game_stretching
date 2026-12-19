using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GameStretching;
using WindowProbe;

internal static class Program
{
    [DllImport("user32.dll")] static extern nint GetThreadDpiAwarenessContext();
    [DllImport("user32.dll")] static extern bool AreDpiAwarenessContextsEqual(nint a, nint b);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            Console.WriteLine($"PASS unit checks: {UnitChecks.Run()}");
            if (args.Length == 0) return 0;
            if (args is not ["--windows"]) return 2;
            Check(AreDpiAwarenessContextsEqual(GetThreadDpiAwarenessContext(), -4),
                "Tests require the PerMonitorV2 manifest. Start Checks.exe directly.");
            Console.WriteLine("PASS PerMonitorV2");
            NativeChecks();
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            int result = 1;
            app.Startup += async (_, _) =>
            {
                try { await UiChecks(); result = 0; }
                catch (Exception e) { Console.Error.WriteLine(e); }
                finally { app.Shutdown(result); }
            };
            return app.Run();
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            return 1;
        }
    }

    static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    static WindowInfo WaitForWindow(WindowsDesktop desktop, Process child, Identity? previous = null)
    {
        var end = Stopwatch.StartNew();
        while (!child.HasExited && end.Elapsed < TimeSpan.FromSeconds(10))
        {
            var current = desktop.Find(pid: child.Id).FirstOrDefault(w => desktop.Owns(w.Key));
            if (current != null && current.Key != previous && current.Ordinary) return current;
            Thread.Sleep(80);
        }
        throw new TimeoutException("No matching test window");
    }

    static void CloseChild(Process p)
    {
        if (p.HasExited) return;
        p.Refresh();
        Check(p.CloseMainWindow() && p.WaitForExit(5000), "Close fixture");
    }

    static void NativeChecks()
    {
        var desktop = new WindowsDesktop();
        var trial = new Trial(desktop, desktop.Owns);
        var nonce = DateTime.UtcNow.Ticks.ToString();
        using var recreate = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\StretchFixture.Recreate." + nonce);
        using var child = desktop.LaunchFixture(nonce);
        try
        {
            var before = WaitForWindow(desktop, child);
            Console.WriteLine($"Fixture client {before.Client} / frame {before.Frame.Size} / DPI {before.Dpi} / work {before.Work.Size}");
            Console.WriteLine($"Default system max tracking size {GetSystemMetrics(59)} x {GetSystemMetrics(60)}");
            bool FreshPaint(uint last, Pixels expected, int timeoutMs)
            {
                var elapsed = Stopwatch.StartNew();
                do
                {
                    var paint = desktop.LastPaint(before.Key);
                    if (paint.Sequence != 0 && paint.Sequence != last && paint.Size == expected) return true;
                    Thread.Sleep(30);
                } while (elapsed.ElapsedMilliseconds < timeoutMs);
                return false;
            }
            Check(FreshPaint(0, before.Client, 2000), $"Missing initial paint {desktop.LastPaint(before.Key)}");
            Check(before.Resizable, "no native sizing frame");
            var unowned = new WindowsDesktop();
            Check(!unowned.Owns(before.Key) && unowned.Place(before.Key, before.Frame) != 0, "foreign controller");
            var fits = Pixels.Presets.Select(p => p.FitWithin(before.WorkClient)).Where(p => p.Valid);
            var sizes = new[] { new Pixels(640, 360), new Pixels(1024, 576), new Pixels(1280, 720) }
                .Concat(Pixels.Presets).Concat(fits).Distinct();
            var failures = new List<Pixels>();
            foreach (var request in sizes)
            {
                var plan = before.Plan(request, Position.Center);
                var old = desktop.LastPaint(before.Key);
                var apply = trial.Apply(before, request, Position.Center, true);
                Check(apply.Success, $"{apply.Message} ({apply.Code})");
                Thread.Sleep(250);
                var a = trial.Observe();
                Thread.Sleep(1250);
                var b = trial.Observe();
                var paint = desktop.LastPaint(before.Key);
                var restore = trial.Restore();
                bool painted = paint.Sequence != 0 && paint.Sequence != old.Sequence && paint.Size == request;
                bool restored = restore.Success && restore.Observed == before && FreshPaint(paint.Sequence, before.Client, 2000)
                    && desktop.Read(before.Key.Handle) == before;
                bool matched = a.Success && b.Success && a.Observed?.Frame == plan && b.Observed?.Frame == plan;
                Console.WriteLine($"request {request} / 250ms {a.Observed?.Client} / 1500ms {b.Observed?.Client} / frame {b.Observed?.Frame.Size} / paint {paint.Size} / fits {plan.Fits(before.Work)} / match {matched} / repainted {painted} / restored {restored}");
                Check(restored, $"Restore or repaint failed: {restore.Message}");
                if (!matched || !painted) failures.Add(request);
            }
            Check(failures.Count == 0, "Window or paint mismatch: " + string.Join(", ", failures));

            Check(trial.Apply(before, new(680, 390), Position.Left, false).Success, "before recreation");
            recreate.Set();
            var next = WaitForWindow(desktop, child, before.Key);
            Check(next.Key.Generation != before.Key.Generation, "generation unchanged");
            Check(!trial.Restore().Success && desktop.Read(next.Key.Handle) == next, "stale write after recreation");
            trial.Forget();
            Check(trial.Apply(next, new(720, 420), Position.Right, false).Success, "before close");
            CloseChild(child);
            Check(!trial.Restore().Success, "stale write after close");
            Console.WriteLine("PASS ownership, handle recreation and process exit");
        }
        finally { CloseChild(child); }
    }

    static async Task UiChecks()
    {
        var desktop = new WindowsDesktop();
        var view = new MainWindow("fixture", desktop);
        Button ButtonNamed(string name) => (Button)view.FindName(name);
        void Click(string name)
        {
            var item = ButtonNamed(name);
            Check(item.IsEnabled && item.IsVisible, "button unavailable: " + name);
            item.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        view.Show();
        await Task.Delay(200);
        Check(!ButtonNamed("Apply").IsEnabled, "write before selecting fixture");
        SavePreview(view, "start");
        Click("Launch");
        using var child = desktop.LaunchFixture();
        try
        {
            for (int i=0; i<60 && !ButtonNamed("Apply").IsEnabled; i++) await Task.Delay(100);
            var original = WaitForWindow(desktop, child);
            var input = (TextBox)view.FindName("WidthInput");
            var height = (TextBox)view.FindName("HeightInput");
            var presets = (UniformGrid)view.FindName("Presets");
            for (var i = 0; i < Pixels.Presets.Length; i++)
            {
                var preset = Pixels.Presets[i];
                ((Button)presets.Children[i]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(Pixels.Parse(input.Text, height.Text, out var exact) && exact == preset, "preset changed");
                Check(((TextBlock)view.FindName("Status")).Text.Contains(preset.ToString()), "stale preset status");
                var fit = preset.FitWithin(original.WorkClient);
                if (fit == preset || !fit.Valid) continue;
                if (i == Pixels.Presets.Length - 1) SavePreview(view, "oversize");
                Click("Fit");
                Check(Pixels.Parse(input.Text, height.Text, out var filled) && filled == fit, "fit size");
                Check(desktop.Read(original.Key.Handle) == original, "fit must not apply automatically");
            }
            Console.WriteLine("PASS WPF six preset selections and optional work-area sizing");
            input.Text = "-1";
            Check(!ButtonNamed("Apply").IsEnabled, "negative width");
            Click("ResetSize");
            var target = new Pixels(1280, 720);
            if (!original.Plan(target, Position.Center).Fits(original.Work))
            {
                target = new(640, 360);
                Check(original.Plan(target, Position.Center).Fits(original.Work), "work area too small for UI checks");
                input.Text = "640";
                ((TextBox)view.FindName("HeightInput")).Text = "360";
            }
            Click("Apply");
            await Task.Delay(1750);
            Check(!ButtonNamed("Apply").IsEnabled && ButtonNamed("Restore").IsEnabled, "duplicate write");
            var applied = desktop.Read(original.Key.Handle);
            Check(applied?.Client == target, "UI apply");
            SavePreview(view, "applied");
            Click("Restore");
            Check(desktop.Read(original.Key.Handle) == original, "UI restore");
            Click("Theme");
            SavePreview(view, "dark");
            Click("Apply");
            await Task.Delay(100);
            view.Close();
            Check(desktop.Read(original.Key.Handle) == original, "close restore");
            Console.WriteLine("PASS WPF launch, validation, apply, explicit restore and close restore");
        }
        finally { CloseChild(child); }
    }

    static void SavePreview(Window view, string name)
    {
        // Render only the probe's WPF visual tree. No desktop or external window capture.
        view.UpdateLayout();
        var content = (FrameworkElement)view.Content;
        var surface = new RenderTargetBitmap((int)content.ActualWidth, (int)content.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        surface.Render((Visual)view.Content);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(surface));
        var folder = Directory.CreateDirectory("artifacts/checks");
        using var stream = File.Create(Path.Combine(folder.FullName, name + ".png"));
        png.Save(stream);
    }
}
