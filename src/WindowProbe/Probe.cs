using System.Globalization;

namespace WindowProbe;

public sealed record Profile(string Id, string Name, string[] Executables, string[] Titles, string Restriction)
{
    public static readonly Profile[] Games =
    [
        new("wuwa", "鸣潮", ["Client-Win64-Shipping", "WutheringWaves", "Wuthering Waves"],
            ["鸣潮", "Wuthering Waves"], "库洛协议限制未经授权的第三方软件。当前渠道与书面许可待核实。"),
        new("promilia", "蓝色星原：旅谣", ["AzurPromilia", "Azur Promilia", "AzurPromilia-Win64-Shipping"],
            ["蓝色星原", "Azur Promilia"], "官方公平运营声明限制在游戏中使用第三方工具。未确认例外，暂停实测。"),
        new("starrail", "崩坏：星穹铁道", ["StarRail"],
            ["星穹铁道", "Honkai: Star Rail", "Honkai：Star Rail"], "当前渠道、构建号与官方规则对窗口调整的适用范围待核实。")
    ];

    public bool CandidateProcess(string name) => Executables.Contains(name, StringComparer.OrdinalIgnoreCase);

    public bool Matches(string name, string title)
    {
        string[] excludes = ["Launcher", "Updater", "Crash", "启动器", "更新器", "崩溃", "错误", "Error", "登录"];
        return CandidateProcess(name)
            && Titles.Any(t => title.Contains(t, StringComparison.OrdinalIgnoreCase))
            && !excludes.Any(t => title.Contains(t, StringComparison.OrdinalIgnoreCase));
    }
}

public readonly record struct Pixels(int Width, int Height)
{
    public static readonly Pixels[] Presets = [new(2560,1440), new(2880,1600), new(2880,1800),
        new(3200,1800), new(3440,1440), new(3840,2160)];

    public bool Valid => Width is > 0 and <= 32767 && Height is > 0 and <= 32767;

    int Divisor
    {
        get
        {
            int a = Width, b = Height;
            while (b != 0) (a, b) = (b, a % b);
            return a;
        }
    }

    public string Ratio => Valid ? $"{Width / Divisor}:{Height / Divisor}" : "—";

    // Preserve the exact rational aspect ratio, including 43:18. Never upscale.
    public Pixels FitWithin(Pixels available)
    {
        if (!Valid || available.Width <= 0 || available.Height <= 0) return default;
        int gcd = Divisor, x = Width / gcd, y = Height / gcd;
        int scale = Math.Min(gcd, Math.Min(available.Width / x, available.Height / y));
        return new Pixels(x * scale, y * scale);
    }

    public override string ToString() => $"{Width} × {Height}";

    public static bool Parse(string width, string height, out Pixels pixels)
    {
        pixels = default;
        if (!int.TryParse(width.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int w)
            || !int.TryParse(height.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int h))
            return false;
        pixels = new(w, h);
        return pixels.Valid;
    }
}

public readonly record struct Bounds(int X, int Y, int Width, int Height)
{
    public Pixels Size => new(Width, Height);
    public bool Fits(Bounds work) => Width <= work.Width && Height <= work.Height;
}

public enum Position { Keep, Center, Left, Right }
public readonly record struct Identity(nint Handle, int ProcessId, long Started, uint ThreadId, string ClassName, nint Generation);
public sealed record WindowInfo(Identity Key, string ProcessName, Bounds Frame, Pixels Client,
    uint Style, uint ExStyle, Bounds Work, string Monitor, uint Dpi, bool Minimized, bool Maximized)
{
    public bool Caption => (Style & 0x00C00000) == 0x00C00000;
    public bool Resizable => (Style & 0x00040000) != 0;
    public bool Ordinary => Caption && !Minimized && !Maximized && Client.Valid;
    public string Mode => Minimized ? "已最小化" : Maximized ? "已最大化" :
        Caption ? "窗口化" : (Style & 0x80000000) != 0 ? "无边框候选" : "未知";
    public string Label => $"{ProcessName}.exe   ·   PID {Key.ProcessId}   ·   {Client}";
    public Pixels WorkClient => new(Work.Width - (Frame.Width - Client.Width),
                                    Work.Height - (Frame.Height - Client.Height));

    // Measure the real non-client area, including custom chrome, on the current monitor.
    public Bounds Plan(Pixels request, Position position)
    {
        if (!Ordinary) throw new InvalidOperationException("请先切换为普通窗口，取消最大化或最小化。");
        var size = new Pixels(request.Width + Frame.Width - Client.Width,
                              request.Height + Frame.Height - Client.Height);
        if (!request.Valid || !size.Valid) throw new ArgumentException("客户区或外框尺寸超出范围。");
        int dx = Math.Max(0, Work.Width - size.Width), dy = Math.Max(0, Work.Height - size.Height);
        int x = position switch
        {
            Position.Left => Work.X,
            Position.Right => Work.X + dx,
            Position.Center => Work.X + dx / 2,
            _ => Math.Clamp(Frame.X, Work.X, Work.X + dx)
        };
        int y = position == Position.Keep ? Math.Clamp(Frame.Y, Work.Y, Work.Y + dy) : Work.Y + dy / 2;
        return new(x, y, size.Width, size.Height);
    }
}

public interface IDesktop
{
    WindowInfo? Read(nint handle);
    int Place(Identity expected, Bounds frame);
}

public sealed record Outcome(bool Success, string Message, WindowInfo? Observed = null, int Code = 0);

/// <summary>One captured layout per manual trial. No polling loop ever writes a window.</summary>
public sealed class Trial(IDesktop desktop, Func<Identity, bool> authorized)
{
    public WindowInfo? Original { get; private set; }
    public Pixels? Requested { get; private set; }

    public Outcome Apply(WindowInfo selected, Pixels request, Position position, bool allowOverflow)
    {
        if (Original != null) return new(false, "已有待恢复的窗口。请先恢复。");
        if (!authorized(selected.Key)) return new(false, "只读目标，未获调整授权。");
        var live = desktop.Read(selected.Key.Handle);
        if (live?.Key != selected.Key || !live.Ordinary || live.Style != selected.Style ||
            live.ExStyle != selected.ExStyle || live.Work != selected.Work || live.Dpi != selected.Dpi)
            return new(false, "窗口身份、模式或显示环境已改变。请刷新后重新检查。");
        Bounds next;
        try { next = live.Plan(request, position); }
        catch (ArgumentException e) { return new(false, e.Message); }
        if (!allowOverflow && !next.Fits(live.Work)) return new(false, "超出工作区，需先确认可见性。");
        if (next == live.Frame) return new(false, "当前尺寸和位置已经一致，未发送请求。", live);

        Original = live;
        Requested = request;
        int error = desktop.Place(live.Key, next);
        if (error != 0)
        {
            Forget();
            return new(false, "系统拒绝调整。请核对窗口状态与权限，勿提升权限重试。", live, error);
        }
        return new(true, "已请求一次调整，等待复核。", live);
    }

    public Outcome Observe()
    {
        var before = Original;
        if (before == null) return new(false, "当前没有调整记录。");
        var now = desktop.Read(before.Key.Handle);
        if (now?.Key != before.Key) return new(false, "原窗口已消失、重建或暂时不可读。");
        if (now.Client != Requested || !now.Ordinary)
            return new(false, $"当前客户区 {now.Client}，尺寸未匹配或模式有变。已停止发送请求。", now);
        return new(true, $"客户区已匹配 {now.Client}。请独立检查画面和输入。", now);
    }

    public Outcome Restore()
    {
        var saved = Original;
        if (saved is null) return new(false, "无待恢复窗口。");
        var now = desktop.Read(saved.Key.Handle);
        if (now is null) return new(false, "原窗口已关闭或暂时不可读，未写入。");
        if (now.Key != saved.Key || !authorized(saved.Key))
        {
            Forget();
            return new(false, "身份已变化，已丢弃旧快照。");
        }
        if (!now.Ordinary || now.Style != saved.Style || now.ExStyle != saved.ExStyle)
            return new(false, "窗口模式或样式有变。请切回原普通窗口，再点恢复。", now);
        if (now.Monitor != saved.Monitor || now.Work != saved.Work || now.Dpi != saved.Dpi)
            return new(false, "请先将测试窗移回原显示器，并还原工作区及缩放后再恢复。", now);

        if (now.Frame != saved.Frame)
        {
            int error = desktop.Place(saved.Key, saved.Frame);
            if (error != 0) return new(false, "恢复请求被拒绝。请在系统中手动还原。", now, error);
        }
        var after = desktop.Read(saved.Key.Handle);
        if (after?.Key != saved.Key || after.Frame != saved.Frame || after.Client != saved.Client ||
            after.Style != saved.Style || after.ExStyle != saved.ExStyle)
            return new(false, "未确认原位置与尺寸。请检查显示器、缩放和窗口状态。", after);
        Forget();
        return new(true, $"已恢复原位置和客户区 {after.Client}，样式一致。", after);
    }

    public void Forget() { Original = null; Requested = null; }
}
