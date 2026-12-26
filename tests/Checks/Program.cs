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
            SizeLibraryChecks.Run();
            if (args.Length == 0) return 0;
            if (args is not ["--windows"] and not ["--ui"]) return 2;
            Check(AreDpiAwarenessContextsEqual(GetThreadDpiAwarenessContext(), -4),
                "Tests require the PerMonitorV2 manifest. Start Checks.exe directly.");
            Console.WriteLine("PASS PerMonitorV2");
            if (args[0] == "--windows") NativeChecks();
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
        var libraryFile = Path.Combine(Path.GetTempPath(), $"test-sizes-{Guid.NewGuid():N}.json");
        var view = new MainWindow("fixture", desktop, new SizeLibrary(libraryFile));
        PreviewWindow Output() => Application.Current.Windows.OfType<PreviewWindow>().Single();
        void Choose(string name) => ((RadioButton)view.FindName(name)).IsChecked = true;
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
            Click("Apply");
            await Task.Delay(450);
            var output = Output();
            var visualErrors = new List<string>();
            void CheckPicture()
            {
                try { OutputChecks.CheckPicture(output); }
                catch (InvalidOperationException ex)
                {
                    visualErrors.Add(ex.Message);
                    Console.WriteLine(ex.Message);
                }
            }
            output.Topmost = true; // Keep only the two marker samples clear of other windows.
            Console.WriteLine($"Source {original.Client} DPI {original.Dpi} work {original.Work.Size}");
            void Verify(Pixels requested)
            {
                Check(output.Actual == requested && OutputChecks.Client(output) == requested,
                    $"requested {requested}, actual {output.Actual}, measured {OutputChecks.Client(output)}");
                Check(desktop.Read(original.Key.Handle) == original, "preview changed source");
                Check(((TextBlock)view.FindName("Frame")).Text == requested.ToString(), "stale output field");
            }

            Verify(new(1280, 720));
            OutputChecks.TryResize(output, -80, -40);
            Verify(new(1280, 720));
            Choose("Borderless");
            Verify(new(1280, 720));
            Check(!output.Bordered && !output.Free, "fixed borderless");
            OutputChecks.TryResize(output, 30, 40);
            Verify(new(1280, 720));
            Click("Unlimited");
            await Task.Delay(180);
            Check(output.Free && !output.Bordered, "unlock");
            OutputChecks.CheckEdges(output);
            OutputChecks.TryResize(output, -150, -310);
            await Task.Delay(200);
            Verify(new(1130, 410));
            await OutputChecks.MoveToVisibleDisplay(output);
            Verify(new(1130, 410));
            CheckPicture();
            Choose("Bordered");
            await Task.Delay(180);
            Verify(new(1130, 410));
            OutputChecks.CheckEdges(output);
            OutputChecks.TryResize(output, 70, 90);
            await Task.Delay(180);
            Verify(new(1200, 500));
            CheckPicture();
            Choose("Locked");
            OutputChecks.TryResize(output, -30, -40);
            Verify(new(1200, 500));
            Check(!output.Free && output.Bordered, "locked");
            Console.WriteLine("PASS live style switch, fixed resize rejection, unlock, 8 edges in both modes");
            output.WindowState = WindowState.Minimized;
            await Task.Delay(200);
            output.WindowState = WindowState.Normal;
            await Task.Delay(250);
            Verify(new(1200, 500));
            var placement = (ComboBox)view.FindName("Placement");
            placement.SelectedIndex = (int)Position.Keep;
            foreach (var preset in Pixels.Presets)
            {
                var fit = preset.FitWithin(new(1080, 640));
                input.Text = fit.Width.ToString();
                height.Text = fit.Height.ToString();
                Click("Apply");
                await Task.Delay(170);
                Verify(fit);
                Console.WriteLine($"Visual sample for {preset} at {fit}");
                CheckPicture();
            }
            output.Topmost = false;
            placement.SelectedIndex = (int)Position.Center;
            input.Text = "1200";
            height.Text = "500";
            Click("Apply");
            Verify(new(1200, 500));
            Click("SaveSize");
            input.Text = "854";
            height.Text = "480";
            Click("SaveSize");
            var custom = (WrapPanel)view.FindName("CustomSizes");
            Check(custom.Children.Count == 2 && new SizeLibrary(libraryFile).Items.Count == 2, "saved sizes");
            SavePreview(view, "custom");
            void Saved(int index, int button) => ((Button)((StackPanel)custom.Children[index]).Children[button])
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Saved(1, 0);
            Verify(new(854,480));
            Saved(0, 1);
            Check(new SizeLibrary(libraryFile).Items.Single() == new Pixels(854,480), "delete saved size");
            Saved(0, 1);
            foreach (var button in presets.Children.Cast<Button>())
            {
                var preset = (Pixels)button.Tag;
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(200);
                Check(Pixels.Parse(input.Text, height.Text, out var exact) && exact == preset, "preset changed");
                Verify(preset);
                Check(((TextBlock)view.FindName("Status")).Text.Contains(preset.ToString()), "stale preset status");
                Console.WriteLine($"PASS one-click {preset}, source {original.Client}");
                var fit = preset.FitWithin(PreviewWindow.Available(original, true, false));
                if (fit == preset || !fit.Valid) continue;
                SavePreview(view, "oversize");
                Click("Fit");
                Check(Pixels.Parse(input.Text, height.Text, out var filled) && filled == fit, "fit size");
                Verify(preset);
            }
            Choose("Borderless");
            Choose("Free");
            await Task.Delay(200);
            Verify(Pixels.Presets.Last());
            Click("StopOutput");
            Check(!output.IsVisible, "ended output");
            Console.WriteLine("PASS saved sizes, WPF preset applications and optional work-area sizing");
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
            Click("Unlimited");
            output = Output();
            Verify(target);
            Check(output.Free, "unlimited starts output");
            Click("StopOutput");
            Click("Native");
            await Task.Delay(1750);
            Check(!ButtonNamed("Native").IsEnabled && ButtonNamed("Restore").IsEnabled, "duplicate write");
            var applied = desktop.Read(original.Key.Handle);
            Check(applied?.Client == target, "UI apply");
            Click("Apply");
            output = Output();
            await Task.Delay(200);
            Check(output.Actual == target && output.SourceKey == original.Key, "native + external");
            SavePreview(view, "applied");
            Click("Restore");
            Check(!output.IsVisible, "restore closes preview");
            Check(desktop.Read(original.Key.Handle) == original, "UI restore");
            Click("Theme");
            SavePreview(view, "dark");
            view.Width = view.MinWidth;
            view.Height = view.MinHeight;
            await Task.Delay(120);
            SavePreview(view, "compact");
            Click("Native");
            await Task.Delay(100);
            view.Close();
            Check(desktop.Read(original.Key.Handle) == original, "close restore");
            Console.WriteLine("PASS WPF launch, validation, apply, explicit restore and close restore");
            var abandoned = new PreviewWindow(desktop, original);
            abandoned.Present(new(640, 360), false, true, Position.Center);
            Check(abandoned.IsVisible, "preview absent before source close");
            CloseChild(child);
            await Task.Delay(900);
            Check(!abandoned.IsVisible && abandoned.EndReason != null, "stale preview");
            Console.WriteLine("PASS source exit cleanup");
            Check(visualErrors.Count == 0, string.Join(", ", visualErrors));
        }
        finally { CloseChild(child); File.Delete(libraryFile); }
        await LiveOutputCheck();
    }

    static async Task LiveOutputCheck()
    {
        // A separate controller can preview the chart but has no rights to resize it.
        var owner = new WindowsDesktop();
        var observer = new WindowsDesktop();
        using var child = owner.LaunchFixture(scaleSource: true, layered: true);
        try
        {
            var source = WaitForWindow(owner, child);
            Check(!observer.Owns(source.Key), "unexpected ownership");
            var view = new PreviewWindow(observer, source) { Topmost = true };
            try
            {
                view.Present(new(960, 540), false, true, Position.Center);
                await Task.Delay(250);
                await OutputChecks.MoveToVisibleDisplay(view);
                await OutputChecks.LiveColors(view, source.Client);
                view.SetModes(true, false);
                await Task.Delay(220);
                await OutputChecks.LiveColors(view, source.Client);
                Check(observer.Read(source.Key.Handle) == source, "external source changed");
            }
            finally { if (view.IsVisible) view.Close(); }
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
