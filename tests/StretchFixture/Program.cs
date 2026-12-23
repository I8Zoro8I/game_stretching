using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace StretchFixture;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        string title = "Game Stretching · 自有测试窗";
        bool borderlessChart = args is ["--borderless-2k-chart"];
        bool scaleSource = borderlessChart || args is ["--scale-source"] or ["--scale-layered"];
        if (scaleSource)
            title = "Game Stretching · 缩放标定源";
        else if (args.Length != 0 && args is not ["--layered-display"] and not ["--borderless-2k"])
        {
            if (args is not ["--automation", var nonce] || nonce.Length == 0 || !nonce.All(char.IsAsciiDigit))
                return 2;
            title = $"StretchFixture-{nonce}";
        }

        ApplicationConfiguration.Initialize();
        using var form = new TestWindow(title, scaleSource);
        if (borderlessChart || args is ["--borderless-2k"])
        {
            form.FormBorderStyle = FormBorderStyle.None;
            form.StartPosition = FormStartPosition.CenterScreen;
            form.ClientSize = new Size(2560, 1440);
        }
        // Optional comparison: ask WinForms for a redirected layered source surface.
        // Only this child opts in. The probe never changes another window's style.
        if (args is ["--scale-layered"] or ["--layered-display"]) form.Opacity = 254.0 / 255;
        using var request = args.Length != 2 ? null :
            new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\StretchFixture.Recreate." + args[1]);
        using var poll = new System.Windows.Forms.Timer { Interval = 80 };
        if (request != null)
        {
            poll.Tick += (_, _) => { if (request.WaitOne(0)) form.Rebuild(); };
            poll.Start();
        }
        Application.Run(form);
        return 0;
    }
}

// Only ordinary events delivered to this form are observed. Nothing is saved.
internal sealed class TestWindow : Form
{
    private static readonly Color Accent = Color.FromArgb(97, 232, 196);
    private static readonly Color Muted = Color.FromArgb(172, 198, 222);
    private readonly bool[] hits = new bool[9];
    private Point? dragStart;
    private Point dragEnd;
    private Size displacement;
    private int keyCount;
    private int wheelCount;
    private int generation = 1;
    private uint paintSerial;
    private readonly bool scaleSource;
    protected override bool ShowWithoutActivation => scaleSource;
    private int sourceClicks;
    private readonly System.Windows.Forms.Timer? pulse;
    private bool bright;
    private Rectangle PulseArea => new(ClientSize.Width/2 - 630,ClientSize.Height/2 - 135,60,30);
    private bool active;
    public void Rebuild() => RecreateHandle();

    // A recreated HWND must never receive an older layout, even after numeric handle reuse.
    private const string Property = "GameStretching.Fixture.Generation";
    private const string PaintProperty = "GameStretching.Fixture.Paint";
    private const string ClicksProperty = "GameStretching.Fixture.SourceClicks";
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetProp(nint window, string key, nint value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint RemoveProp(nint window, string key);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SetProp(Handle, Property, generation++);
        if (scaleSource) SetProp(Handle, ClicksProperty, 1 + sourceClicks);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (scaleSource) RemoveProp(Handle, ClicksProperty);
        RemoveProp(Handle, PaintProperty);
        RemoveProp(Handle, Property);
        base.OnHandleDestroyed(e);
    }

    public TestWindow(string title, bool scaleSource)
    {
        this.scaleSource = scaleSource;
        Text = title;
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(14, 25, 41);
        DoubleBuffered = true;
        ResizeRedraw = true;

        // Default Win32 tracking limits are based on the virtual desktop. Reserve
        // room for a 3840 x 2160 client plus high-DPI chrome on this form only.
        var tracking = SystemInformation.MaxWindowTrackSize;
        MaximumSize = new Size(Math.Max(tracking.Width, 4352), Math.Max(tracking.Height, 2560));

        var work = Screen.PrimaryScreen?.WorkingArea ?? SystemInformation.VirtualScreen;
        Location = new Point(work.Left + 24, work.Top + 24);
        ClientSize = new Size(Math.Clamp(work.Width - 100, 1, scaleSource ? 1600 : 800),
                              Math.Clamp(work.Height - 140, 1, scaleSource ? 1000 : 500));
        if (scaleSource)
        {
            // A small, slow-changing patch distinguishes a live thumbnail from a stale frame.
            pulse = new System.Windows.Forms.Timer { Interval = 325 };
            pulse.Tick += (_, _) => { bright = !bright; Invalidate(PulseArea); };
            pulse.Start();
        }
        Activated += (_, _) => { active = true; Invalidate(); };
        Deactivate += (_, _) => { active = false; Invalidate(); };
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) pulse?.Dispose();
        base.Dispose(disposing);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        keyCount++;
        if (e.KeyCode == Keys.F5)
        {
            e.SuppressKeyPress = true;
            RecreateHandle();
        }
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        wheelCount++;
        Invalidate();
    }

    // The nine hit rectangles reach the first and last physical pixels of the client area.
    private Rectangle Target(int index)
    {
        var (w, h) = (ClientSize.Width, ClientSize.Height);
        int side = Math.Min(LogicalToDeviceUnits(42), Math.Min(w / 4, h / 8));
        return new Rectangle((index % 3) * (w - side) / 2, (index / 3) * (h - side) / 2, side, side);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        if (scaleSource)
        {
            sourceClicks++;
            SetProp(Handle, ClicksProperty, 1 + sourceClicks);
            Invalidate();
            return;
        }

        for (int i = 0; i < hits.Length; i++)
            if (Target(i).Contains(e.Location)) hits[i] = true;

        dragStart = dragEnd = e.Location;
        displacement = Size.Empty;
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (dragStart is not Point start) return;
        dragEnd = e.Location;
        displacement = new Size(e.X - start.X, e.Y - start.Y);
        Invalidate();
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (Capture) return;
        dragStart = null;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var (w, h) = (ClientSize.Width, ClientSize.Height);
        if (w < 10 || h < 10) return;

        if (scaleSource)
        {
            CalibrationChart.Draw(e.Graphics, w, h, sourceClicks);
            e.Graphics.FillRectangle(bright ? Brushes.Gold : Brushes.RoyalBlue, PulseArea);
        }
        else DrawFixture(e.Graphics, w, h);

        // Publish the dimensions we actually drew against, never the controller's request.
        // One x64 value lets the checks distinguish a new paint from stale geometry.
        long stamp = ((long)++paintSerial << 32) | ((long)(ushort)w << 16) | (ushort)h;
        SetProp(Handle, PaintProperty, (nint)stamp);
    }

    private void DrawFixture(Graphics g, int w, int h)
    {
        using var grid = new Pen(Color.FromArgb(28, 47, 68));
        for (int x = w / 2 % 50; x < w; x += 50) g.DrawLine(grid, x, 0, x, h);
        for (int y = h / 2 % 50; y < h; y += 50) g.DrawLine(grid, 0, y, w, y);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var guide = new Pen(Color.FromArgb(60, 93, 120));
        g.DrawLine(guide, 0, 0, w, h);
        g.DrawLine(guide, w, 0, 0, h);
        float d = Math.Min(w, h) * 0.23f;
        g.DrawEllipse(guide, (w - d) / 2, (h - d) / 2, d, d);

        float scale = Math.Min(DeviceDpi / 96f, Math.Min(w / 530f, h / 350f));
        using var body = new Font("Microsoft YaHei UI", Math.Max(10, 16 * scale), GraphicsUnit.Pixel);
        using var heading = new Font(body.FontFamily, Math.Max(12, 29 * scale), FontStyle.Bold, GraphicsUnit.Pixel);
        const TextFormatFlags align = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter
            | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding;

        void Row(string value, float at, Font font, Color color)
        {
            var rect = new Rectangle(0, (int)(h * at) - font.Height / 2, w, font.Height);
            TextRenderer.DrawText(g, value, font, rect, color, align);
        }

        if (h >= 210)
        {
            Row("自有测试窗  ·  仅验证工具逻辑", 0.18f, body, Accent);
            Row($"{w} × {h} px    {DeviceDpi} DPI", 0.29f, heading, Color.White);
            Row($"{(active ? "已聚焦" : "未聚焦")}    按键 {keyCount} 次    滚轮 {wheelCount} 次", 0.68f, body, Accent);
            Row($"点击 {hits.Count(v => v)} / 9    拖动位移 ({displacement.Width}, {displacement.Height}) px", 0.755f, body, Color.White);
            Row($"F5 重建窗口    当前第 {generation - 1} 代", 0.83f, body, Muted);
        }
        else
        {
            Row($"{w} × {h}", 0.28f, body, Color.White);
        }

        using var unvisited = new SolidBrush(Color.FromArgb(36, 61, 84));
        using var visited = new SolidBrush(Accent);
        for (int i = 0; i < hits.Length; i++)
        {
            var rect = Target(i);
            g.FillRectangle(hits[i] ? visited : unvisited, rect);
            TextRenderer.DrawText(g, (i + 1).ToString(), body, rect, hits[i] ? BackColor : Color.White, align);
        }

        if (dragStart is Point origin)
        {
            using var vector = new Pen(Color.FromArgb(255, 193, 94), 3) { EndCap = LineCap.ArrowAnchor };
            g.DrawLine(vector, origin, dragEnd);
        }

    }
}
