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
    string Scope => game?.Id ?? "fixture";

    public MainWindow(string id, WindowsDesktop? driver = null)
    {
        desktop = driver ?? new();
        InitializeComponent();
        trial = new(desktop, desktop.Owns);
        foreach (var pixels in Pixels.Presets)
        {
            var button = new Button { Content = $"{pixels}    ·    {pixels.Ratio}", FontSize = 13,
                Margin = new Thickness(4, 3, 4, 3), Padding = new Thickness(3, 8, 3, 8) };
            button.Click += (_, _) => SetSize(pixels);
            Presets.Children.Add(button);
        }
        ready = true;
        ShowPage(id);
        timer.Tick += (_, _) => RefreshWindow();
        Loaded += (_, _) => timer.Start();
    }

    void ShowPage(string id)
    {
        preview?.Close();
        game = Profile.Games.SingleOrDefault(x => x.Id == id);
        PreviewPanel.Visibility = game == null ? Visibility.Visible : Visibility.Collapsed;
        manual = null;
        foreach (var nav in new[] { FixtureNav, WuwaNav, PromiliaNav, StarrailNav })
        {
            bool selected = (string)nav.Tag == id;
            nav.Background = nav.BorderBrush = Brush(selected ? "#284B78" : "#12213B");
            nav.Foreground = Brush(selected ? "#FFFFFF" : "#C3D1E8");
            nav.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
        }
        PageTitle.Text = game?.Name ?? "自有测试窗";
        Badge.Text = game == null ? "本地验证" : "待验证  ·  只读";
        Hint.Text = game?.Restriction ?? "用独立窗口验证尺寸、拖动和恢复。测试结果只适用于本工具。";
        Launch.Visibility = game == null ? Visibility.Visible : Visibility.Collapsed;
        Pick.Visibility = game == null ? Visibility.Collapsed : Visibility.Visible;
        Advice.Text = game == null
            ? "可直接拖动测试窗的四边和四角。应用后可手动恢复，正常退出时也会尝试恢复。"
            : "候选只供核对。手动选择不会授予改窗权限，也不会改变兼容性结论。";
        Status.Text = game == null ? "先打开测试窗，再输入尺寸或选择预设。" : "只读检测。此页不会调整窗口或改变游戏设置。";
        RefreshWindow();
    }

    void SwitchPage(object sender, RoutedEventArgs e)
    {
        string id = (string)((Button)sender).Tag;
        if (id == Scope) return;
        if (trial.Original != null && !RestoreNow()) return;
        ShowPage(id);
    }

    void RefreshWindow()
    {
        if (closing) return;
        if (game == null)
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
                manual = null;
                current = null;
                Record("手动选择的窗口已变化，请重新选择。");
            }
        }
        else current = desktop.Find(game).FirstOrDefault();

        WindowName.Text = current == null
            ? game == null ? "测试窗尚未就绪" : "未发现匹配的主窗口"
            : $"{(manual == null ? game == null ? "自有窗口" : "候选" : "手动选择")}   ·   {current.ProcessName}.exe   /   PID {current.Key.ProcessId}";
        Actual.Text = current?.Client.ToString() ?? "—";
        Frame.Text = current?.Frame.Size.ToString() ?? "—";
        Display.Text = current == null ? "—" : $"{current.Monitor} / {current.Dpi}";
        Mode.Text = current?.Mode ?? "未知";
        string info = current == null ? "每 3 秒刷新" : $"工作区 {current.Work.Size}   ·   {(current.Resizable ? "有可调边框" : "未见可调边框")}";
        Details.Text = $"{info}    /    内部渲染未知    /    画面与输入需人工核对";
        if (game == null && current is { Ordinary: true })
        {
            var paint = desktop.LastPaint(current.Key);
            string size = paint.Sequence == 0 ? "等待重绘" : $"最近绘制 {paint.Size}";
            string visible = current.Frame.Fits(current.Work) ? "工作区可容纳" : "超出工作区，边缘可能不可见";
            Details.Text = $"工作区 {current.Work.Size}    /    {size}    /    {visible}";
        }
        UpdateForm();
        UpdatePreview();
    }

    bool CanPreview => game == null && current is { Minimized: false } window &&
        Thumbnail.Supports(window.Client) && desktop.Owns(window.Key);

    void UpdatePreview()
    {
        PreviewToggle.IsEnabled = preview != null || CanPreview;
        PreviewToggle.Content = preview == null ? "打开预览" : "关闭预览";
        PreviewDetails.Text = CanPreview && current is { } source
            ? $"{source.Client} → {Thumbnail.Output} px  ·  {(source.Client.Width == 2560 ? "112.5%" : "75%")}"
            : $"2560 × 1440 / 3840 × 2160 → {Thumbnail.Output} px";
    }

    void PreviewClick(object sender, RoutedEventArgs e)
    {
        if (preview != null)
        {
            preview.Close();
            return;
        }
        RefreshWindow();
        if (!CanPreview || current is not { } source) return;
        var window = new PreviewWindow(desktop, source, "自有测试窗");
        preview = window;
        window.Closed += (_, _) =>
        {
            preview = null;
            if (closing) return;
            Record(window.EndReason ?? "已关闭缩放预览。");
            UpdatePreview();
        };
        if (window.Start())
        {
            Record("缩放预览已打开。输入仍由源窗口接收。");
            UpdatePreview();
        }
    }

    void UpdateForm()
    {
        if (!ready) return;
        bool valid = Pixels.Parse(WidthInput.Text, HeightInput.Text, out var size);
        Ratio.Text = valid ? size.Ratio : "无效";
        bool overflow = false;
        if (valid && current is { Ordinary: true })
        {
            try { overflow = !current.Plan(size, Position.Center).Fits(current.Work); }
            catch (ArgumentException) { valid = false; }
        }
        var fit = overflow && game == null && trial.Original == null ? size.FitWithin(current!.WorkClient) : default;
        Fit.Visibility = fit.Valid ? Visibility.Visible : Visibility.Collapsed;
        if (fit.Valid) Fit.Content = $"等比缩小至 {fit}";
        SizeNote.Text = !valid ? "请输入 1 到 32767 的正整数，含边框的总尺寸同样不能超过上限。"
            : trial.Requested is { } requested ? $"已请求 {requested} px。恢复后可再试其他尺寸。"
            : overflow ? "原尺寸超出工作区，部分画面和边缘可能不可见。"
            : "按物理像素计算。预设仅填写尺寸，比例已约分。";
        Restore.IsEnabled = trial.Original != null;
        Apply.IsEnabled = game == null && valid && trial.Original == null && current is { Ordinary: true } &&
            desktop.Owns(current.Key);
        if (game == null && current is { Ordinary: false }) SizeNote.Text = "请先还原测试窗，使用普通窗口模式。";
    }

    void SetSize(Pixels p)
    {
        WidthInput.Text = p.Width.ToString();
        HeightInput.Text = p.Height.ToString();
    }
    void SizeEdited(object sender, TextChangedEventArgs e)
    {
        UpdateForm();
        if (ready && game == null && trial.Original == null && current is { Ordinary: true })
            Status.Text = Pixels.Parse(WidthInput.Text, HeightInput.Text, out var input)
                ? $"已填写 {input} px。点击「应用一次」才会调整测试窗。"
                : "请检查宽度和高度，测试窗尚未调整。";
    }
    void ResetClick(object sender, RoutedEventArgs e) => SetSize(new(1280, 720));
    void FitClick(object sender, RoutedEventArgs e)
    {
        if (game != null || trial.Original != null || current is not { Ordinary: true } window ||
            !Pixels.Parse(WidthInput.Text, HeightInput.Text, out var size)) return;
        var fit = size.FitWithin(window.WorkClient);
        if (!fit.Valid || fit == size) return;
        SetSize(fit);
        Record($"已将输入从 {size} 等比缩小为 {fit}。点击「应用一次」才会调整测试窗。");
    }
    void RefreshClick(object sender, RoutedEventArgs e)
    {
        manual = null;
        RefreshWindow();
        Record(current == null ? "暂无可读取的候选窗口。" : "已读取最新窗口状态。");
    }

    async void LaunchClick(object sender, RoutedEventArgs e)
    {
        if (game != null) return;
        try
        {
            child = desktop.LaunchFixture(layered: true);
            Launch.IsEnabled = false;
            Record("正在打开独立测试窗…");
            for (int i = 0; i < 30; i++)
            {
                await Task.Delay(120);
                if (closing || game != null) return;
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
        if (game == null) return;
        var menu = new ContextMenu { PlacementTarget = Pick, MaxHeight = 410 };
        var automatic = new MenuItem { Header = "返回自动识别" };
        automatic.Click += RefreshClick;
        menu.Items.Add(automatic);
        menu.Items.Add(new Separator());
        foreach (var w in desktop.Find(manual: true).Where(x => x.ProcessName != "StretchFixture"))
        {
            var item = new MenuItem { Header = w.Label.Replace("_", "__") };
            item.Click += (_, _) =>
            {
                manual = w.Key;
                RefreshWindow();
                if (current != null) Record("仅查看手动选择的窗口。其身份及兼容性未经确认。");
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    async void ApplyClick(object sender, RoutedEventArgs e)
    {
        if (game != null || current is not { Ordinary: true } target || !Apply.IsEnabled ||
            !Pixels.Parse(WidthInput.Text, HeightInput.Text, out var size)) return;
        var position = (Position)Placement.SelectedIndex;
        bool overflow = !target.Plan(size, position).Fits(target.Work);
        if (overflow && MessageBox.Show(this, "目标外框超出工作区，边缘可能不可见。按 Alt+Tab 回到本工具，点“恢复原状”。继续本次调整吗？",
            "检查显示范围", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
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
        events.Enqueue($"{DateTimeOffset.Now:O}  {Scope}  原生  {current?.Mode ?? "未知"}  客户区 {current?.Client}  外框 {current?.Frame.Size}  DPI {current?.Dpi}  {Status.Text}");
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
