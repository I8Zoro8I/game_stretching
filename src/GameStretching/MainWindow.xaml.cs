using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using WindowProbe;

namespace GameStretching;

public partial class MainWindow : Window
{
    readonly WindowsDesktop desktop;
    readonly Trial trial;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(3) };
    readonly Queue<string> events = new();
    Profile? game;
    Process? child;
    WindowInfo? current;
    PreviewWindow? preview;
    Identity? manual;
    bool dark, ready, closing;
    int sequence;
    string Scope => game?.Id ?? (manual == null ? "fixture" : "manual");

    readonly SizeLibrary library;
    bool syncing;
    bool HasSource => game == null && current is { Minimized: false, Client.Valid: true } w &&
        (desktop.Owns(w.Key) || manual == w.Key);

    public MainWindow(string id, WindowsDesktop? driver = null, SizeLibrary? sizes = null)
    {
        desktop = driver ?? new();
        library = sizes ?? new();
        InitializeComponent();
        Width = Math.Clamp(SystemParameters.WorkArea.Width, MinWidth, Width);
        Height = Math.Clamp(SystemParameters.WorkArea.Height, MinHeight, Height);
        trial = new(desktop, desktop.Owns);
        VersionText.Text = $"{typeof(MainWindow).Assembly.GetName().Version?.ToString(3)}    ·    本地运行";
        foreach (var pixels in SizeLibrary.BuiltIns) Presets.Children.Add(SizeButton(pixels));
        ShowSavedSizes();
        ready = true;
        ShowPage(id);
        if (library.Warning != null) Record(library.Warning);
        timer.Tick += (_, _) => RefreshWindow();
        Loaded += (_, _) => timer.Start();
    }

    Button SizeButton(Pixels size)
    {
        var button = new Button { Content = $"{size}    ·    {size.Ratio}", FontSize = 13,
            Tag = size, Margin = new Thickness(4, 3, 4, 3), Padding = new Thickness(6, 7, 6, 7) };
        button.Click += (_, _) =>
        {
            SetSize(size);
            if (HasSource) StartOutput(size);
            else Record($"已选 {size}，请先选择或还原源窗口。");
        };
        return button;
    }

    void ShowSavedSizes()
    {
        CustomSizes.Children.Clear();
        foreach (var size in library.Items)
        {
            var group = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0,0,6,0) };
            var remove = new Button { Content = "×", Padding = new Thickness(8, 0, 8, 0),
                Margin = new Thickness(0,3,0,3), ToolTip = $"删除 {size}" };
            System.Windows.Automation.AutomationProperties.SetName(remove, $"删除 {size}");
            remove.Click += (_, _) => ChangeLibrary(size, false);
            group.Children.Add(SizeButton(size));
            group.Children.Add(remove);
            CustomSizes.Children.Add(group);
        }
    }

    void SaveClick(object sender, RoutedEventArgs e)
    {
        if (Pixels.Parse(WidthInput.Text, HeightInput.Text, out var size)) ChangeLibrary(size, true);
    }

    void ChangeLibrary(Pixels size, bool add)
    {
        try
        {
            if (add) library.Add(size);
            else library.Remove(size);
            ShowSavedSizes();
            Record($"{(add ? "已保存" : "已删除")}自定义尺寸 {size}。");
        }
        catch (InvalidOperationException e) { Record(e.Message); }
    }

    void ShowPage(string id)
    {
        preview?.Close();
        game = Profile.Games.SingleOrDefault(x => x.Id == id);
        Studio.Visibility = game == null ? Visibility.Visible : Visibility.Collapsed;
        manual = null;
        foreach (var nav in new[] { FixtureNav, WuwaNav, PromiliaNav, StarrailNav })
        {
            bool selected = (string)nav.Tag == id;
            nav.Background = nav.BorderBrush = Brush(selected ? "#284B78" : "#12213B");
            nav.Foreground = Brush(selected ? "#FFFFFF" : "#C3D1E8");
            nav.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
        }
        PageScroll.ScrollToTop();
        PageTitle.Text = game?.Name ?? "窗口缩放";
        Badge.Text = game == null ? "实时预览" : "待验证  ·  只读";
        Hint.Text = game?.Restriction ?? "选择允许预览的源窗口。画面会铺满独立输出窗，比例不同时会变形，鼠标和键盘不会转发。";
        Launch.Visibility = game == null ? Visibility.Visible : Visibility.Collapsed;
        FrameLabel.Text = game == null ? "实际输出 · px" : "源外框 · px";
        Pick.Content = game == null ? "选择窗口" : "手动选择";
        Advice.Text = game == null
            ? "右键输出画面可切换模式。无边框时拖动画面可移动窗口，按 Esc 结束拉伸。"
            : "候选只供核对。手动选择不会授予改窗权限，也不会改变兼容性结论。";
        Status.Text = game == null ? "选择窗口或打开测试窗，再点击快捷分辨率。" : "只读检测。此页不会调整窗口或改变游戏设置。";
        RefreshWindow();
    }

    void SwitchPage(object sender, RoutedEventArgs e)
    {
        string id = (string)((Button)sender).Tag;
        if (id == (game?.Id ?? "fixture")) return;
        if (trial.Original != null && !RestoreNow()) return;
        ShowPage(id);
    }

    void RefreshWindow()
    {
        if (closing) return;
        if (game == null && manual == null)
        {
            bool running = child is { HasExited: false };
            Launch.IsEnabled = !running;
            current = running ? desktop.Find(pid: child!.Id).FirstOrDefault(w => desktop.Owns(w.Key)) : null;
            if (trial.Original is { } old && (!running || (current != null && current.Key != old.Key)))
            {
                sequence++;
                trial.Forget();
                Record("原测试窗已关闭或重建。旧快照已丢弃。");
            }
            if (current != null && trial.Original != null && trial.Requested != current.Client)
                Status.Text = $"请求 {trial.Requested}，现为 {current.Client}。窗口已变化，未重复调整。";
        }
        else if (manual is { } key)
        {
            current = desktop.Read(key.Handle);
            if (current?.Key != key)
            {
                current = null;
                if (game != null) manual = null;
                if (WindowName.Text != "请选择源窗口") Record("手动选择的窗口已变化，请重新选择。");
            }
        }
        else current = desktop.Find(game).FirstOrDefault();

        if (game == null && manual != null) Launch.IsEnabled = true;
        WindowName.Text = current == null
            ? game == null ? "请选择源窗口" : "未发现匹配的主窗口"
            : desktop.Owns(current.Key) ? $"自有测试窗   ·   PID {current.Key.ProcessId}"
            : $"{current.ProcessName}.exe   /   PID {current.Key.ProcessId}   ·   {(manual == null ? "候选" : "手动选择")}";
        WindowName.ToolTip = WindowName.Text;
        Actual.Text = current?.Client.ToString() ?? "—";
        Display.Text = current == null ? "—" : $"{current.Monitor} / {current.Dpi}";
        Mode.Text = current?.Mode ?? "未知";
        Details.Text = current == null ? "窗口状态每 3 秒刷新" :
            $"工作区 {current.Work.Size}    /    源外框 {current.Frame.Size}    /    {(current.Resizable ? "有可调边框" : "未见可调边框")}";
        if (current != null && desktop.Owns(current.Key))
        {
            var paint = desktop.LastPaint(current.Key);
            if (paint.Sequence > 0) Details.Text += $"    /    最近绘制 {paint.Size}";
        }
        UpdateForm();
    }

    Pixels Available => current == null ? default : PreviewWindow.Available(current,
        Bordered.IsChecked == true, Free.IsChecked == true);

    void UpdateForm()
    {
        if (!ready) return;
        bool valid = Pixels.Parse(WidthInput.Text, HeightInput.Text, out var size);
        Ratio.Text = valid ? size.Ratio : "无效";
        if (game == null) Badge.Text = preview != null ? "拉伸中" : HasSource ? "源窗口已就绪" : "实时预览";
        PresetHint.Text = HasSource ? "点击尺寸立即拉伸" : "选择源窗口后可一键拉伸";
        var fit = valid && HasSource ? size.FitWithin(Available) : default;
        Fit.Visibility = fit.Valid && fit != size ? Visibility.Visible : Visibility.Collapsed;
        if (fit.Valid) Fit.Content = $"等比缩小至 {fit}";
        SizeNote.Text = !valid ? "宽高须为 1 到 32767 的正整数，外框也不能超过上限。"
            : current?.Minimized == true ? "请先还原源窗口。"
            : HasSource && fit != size ? "尺寸超出工作区，边缘可能不可见。可按 Esc 结束。"
            : Free.IsChecked == true ? "拖动四边或四角可独立调整宽高。"
            : "固定输出客户区的物理像素，允许移动，禁止拖动改尺寸。";
        NativePanel.Visibility = game == null && manual == null && (current != null || trial.Original != null)
            ? Visibility.Visible : Visibility.Collapsed;
        Native.IsEnabled = valid && trial.Original == null && current is { Ordinary: true } w &&
            desktop.Owns(w.Key) && size.Width + w.Frame.Width - w.Client.Width <= 32767 &&
            size.Height + w.Frame.Height - w.Client.Height <= 32767;
        Restore.IsEnabled = trial.Original != null;
        Apply.IsEnabled = valid && HasSource;
        Apply.Content = preview == null ? "开始拉伸" : "应用尺寸";
        Unlimited.IsEnabled = HasSource && (valid || preview != null);
        SaveSize.IsEnabled = valid;
        StopOutput.IsEnabled = preview != null;
        Frame.Text = (game == null ? preview?.Actual : current?.Frame.Size)?.ToString() ?? "—";
        foreach (Button button in Presets.Children)
        {
            bool active = preview?.Actual == (Pixels)button.Tag;
            if (button.FontWeight == (active ? FontWeights.SemiBold : FontWeights.Normal)) continue;
            button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            button.SetResourceReference(BackgroundProperty, active ? "Tint" : "Sheet");
            button.SetResourceReference(ForegroundProperty, active ? "Green" : "Ink");
            button.SetResourceReference(BorderBrushProperty, active ? "Green" : "Line");
        }
    }

    void StartOutput(Pixels size)
    {
        if (!HasSource || current == null) return;
        if (preview?.SourceKey != current.Key) preview?.Close();
        if (preview == null)
        {
            var window = new PreviewWindow(desktop, current);
            preview = window;
            window.Updated += SyncOutput;
            window.Closed += (_, _) =>
            {
                window.Updated -= SyncOutput;
                preview = null;
                if (closing) return;
                Record(window.EndReason ?? "已结束拉伸。");
                UpdateForm();
            };
        }
        preview.Present(size, Bordered.IsChecked == true, Free.IsChecked == true, (Position)Placement.SelectedIndex);
        if (preview != null) Record($"源 {current.Client} → 输出 {preview.Actual} px，{(preview.Free ? "可自由拉伸" : "固定分辨率")}。");
    }

    void SyncOutput()
    {
        if (preview == null) return;
        syncing = true;
        try
        {
            (preview.Bordered ? Bordered : Borderless).IsChecked = true;
            (preview.Free ? Free : Locked).IsChecked = true;
            SetSize(preview.Actual);
            Status.Text = $"当前输出 {preview.Actual} px，{(preview.Free ? "可自由拉伸" : "固定分辨率")}。";
        }
        finally { syncing = false; }
        UpdateForm();
    }

    void ModeChanged(object sender, RoutedEventArgs e)
    {
        if (!ready || syncing) return;
        preview?.SetModes(Bordered.IsChecked == true, Free.IsChecked == true);
        UpdateForm();
    }

    void ApplyClick(object sender, RoutedEventArgs e)
    {
        if (Pixels.Parse(WidthInput.Text, HeightInput.Text, out var size)) StartOutput(size);
    }

    void UnlimitedClick(object sender, RoutedEventArgs e)
    {
        Free.IsChecked = true;
        if (preview == null) ApplyClick(sender, e);
        else preview.BringForward();
    }

    void StopClick(object sender, RoutedEventArgs e) => preview?.Close();

    void SetSize(Pixels p)
    {
        WidthInput.Text = p.Width.ToString();
        HeightInput.Text = p.Height.ToString();
    }
    void SizeEdited(object sender, TextChangedEventArgs e)
    {
        if (!syncing) UpdateForm();
    }
    void ResetClick(object sender, RoutedEventArgs e) => SetSize(new(1280, 720));
    void FitClick(object sender, RoutedEventArgs e)
    {
        if (!HasSource || !Pixels.Parse(WidthInput.Text, HeightInput.Text, out var size)) return;
        var fit = size.FitWithin(Available);
        if (!fit.Valid || fit == size) return;
        SetSize(fit);
        Record($"已填写 {fit}。点击「{Apply.Content}」后生效。");
    }
    void RefreshClick(object sender, RoutedEventArgs e)
    {
        if (game != null) manual = null;
        RefreshWindow();
        Record(current == null ? "暂无可读取的候选窗口。" : "已读取最新窗口状态。");
    }

    async void LaunchClick(object sender, RoutedEventArgs e)
    {
        if (game != null) return;
        try
        {
            preview?.Close();
            manual = null;
            child = desktop.LaunchFixture(layered: true);
            Launch.IsEnabled = false;
            Record("正在打开独立测试窗…");
            for (int i = 0; i < 30; i++)
            {
                await Task.Delay(120);
                if (closing || game != null || manual != null) return;
                RefreshWindow();
                if (current != null || child.HasExited) break;
            }
            Record(current == null ? "暂未找到测试窗。请确认已完整解压，稍后刷新。" :
                "测试窗已连接。可先试 1280 × 720，再核对网格和九个点击点。");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            Record("无法打开测试窗。请检查程序文件与运行时是否完整。", ex.HResult);
        }
    }

    void PickClick(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = Pick, MaxHeight = 410,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        if (game != null)
        {
            var automatic = new MenuItem { Header = "返回自动识别" };
            automatic.Click += RefreshClick;
            menu.Items.Add(automatic);
            menu.Items.Add(new Separator());
        }
        foreach (var w in desktop.Find(manual: true).Where(x => !desktop.Owns(x.Key)))
        {
            var item = new MenuItem { Header = w.Label.Replace("_", "__"), IsEnabled = game != null || !w.Minimized };
            item.Click += (_, _) =>
            {
                if (trial.Original != null && !RestoreNow()) return;
                preview?.Close();
                manual = w.Key;
                RefreshWindow();
                if (current != null) Record(game == null ? "已选源窗口。点击分辨率即可拉伸，输入请在源窗口操作。"
                    : "仅查看手动选择的窗口。其身份及兼容性未经确认。");
            };
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = "没有可选窗口，请打开测试窗", IsEnabled = false });
        menu.IsOpen = true;
    }

    async void NativeClick(object sender, RoutedEventArgs e)
    {
        if (game != null || current is not { Ordinary: true } target || !Native.IsEnabled ||
            !Pixels.Parse(WidthInput.Text, HeightInput.Text, out var size)) return;
        var position = (Position)Placement.SelectedIndex;
        bool overflow = !target.Plan(size, position).Fits(target.Work);
        if (overflow && MessageBox.Show(this, "目标外框超出工作区，边缘可能不可见。按 Alt+Tab 回到本工具，点“恢复原状”。继续本次调整吗？",
            "检查显示范围", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        preview?.Close();
        int ticket = ++sequence;
        var result = trial.Apply(target, size, position, overflow);
        RefreshWindow();
        Record($"请求 {size}。{result.Message}", result.Code);
        if (!result.Success) return;
        foreach (int delay in new[] { 250, 1250 })
        {
            await Task.Delay(delay);
            if (closing || sequence != ticket || trial.Original == null) return;
            var check = trial.Observe();
            RefreshWindow();
            Record(check.Message, check.Code);
        }
    }

    void RestoreClick(object sender, RoutedEventArgs e) => RestoreNow();
    bool RestoreNow()
    {
        preview?.Close();
        sequence++;
        var result = trial.Restore();
        RefreshWindow();
        Record(result.Message, result.Code);
        return result.Success;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (trial.Original != null && !RestoreNow() && trial.Original != null &&
            MessageBox.Show(this, Status.Text + "\n仍退出并放弃本次快照吗？", "未确认恢复",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        closing = true;
        timer.Stop();
        preview?.Close();
        // The test window stays open so the restored layout can be inspected.
        base.OnClosing(e);
    }

    void Record(string message, int code = 0)
    {
        Status.Text = message + (code == 0 ? "" : $"  系统码 {code}");
        if (events.Count == 100) events.Dequeue();
        events.Enqueue($"{DateTimeOffset.Now:O}  {Scope}  输出 {preview?.Actual}  {current?.Mode ?? "未知"}  客户区 {current?.Client}  外框 {current?.Frame.Size}  DPI {current?.Dpi}  {Status.Text}");
    }

    void Export(object sender, RoutedEventArgs e)
    {
        var save = new SaveFileDialog { FileName = "window-probe.txt", Filter = "诊断文本|*.txt", AddExtension = true };
        if (save.ShowDialog(this) != true) return;
        try
        {
            Record("已记录当前状态。");
            File.WriteAllLines(save.FileName, events);
            Status.Text = $"已导出 {events.Count} 条本地记录，不包含窗口标题、进程标识或图像。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Record("无法写入，请选择有写入权限的本地文件夹。", ex.HResult);
        }
    }

    static SolidColorBrush Brush(string hex) => new((Color)ColorConverter.ConvertFromString(hex));
    void SwitchTheme(object sender, RoutedEventArgs e)
    {
        dark = !dark;
        Theme.Content = dark ? "切换浅色" : "切换深色";
        string[] names = ["Canvas", "Sheet", "Ink", "Muted", "Line", "Tint", "Green"];
        string[] colors = dark ? ["#101B2D","#1C2D44","#F2F6FF","#B9CBE4","#38516F","#143D3D","#9CEBCC"]
                               : ["#F2F5FA","#FFFFFF","#18243A","#576982","#DAE2EC","#E6F3EE","#09664E"];
        for (int i = 0; i < names.Length; i++) Resources[names[i]] = Brush(colors[i]);
    }
}
