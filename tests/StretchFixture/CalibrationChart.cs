using System.Drawing.Drawing2D;

namespace StretchFixture;

internal static class CalibrationChart
{
    // All geometry is in client pixels, independent of the monitor scale factor.
    public static void Draw(Graphics g, int w, int h, int clicks)
    {
        int cx = w / 2, cy = h / 2;
        var ink = Color.FromArgb(197, 216, 245);
        var gold = Color.FromArgb(255, 206, 107);
        g.Clear(Color.FromArgb(9, 23, 46));
        using var faint = new Pen(Color.FromArgb(23, 45, 74));
        using var grid = new Pen(Color.FromArgb(40, 67, 106));
        using var guide = new Pen(Color.FromArgb(76, 105, 151), 2);
        for (int x = cx % 50; x < w; x += 50)
            g.DrawLine((x - cx) % 200 == 0 ? grid : faint, x, 0, x, h);
        for (int y = cy % 50; y < h; y += 50)
            g.DrawLine((y - cy) % 200 == 0 ? grid : faint, 0, y, w, y);
        g.DrawLine(guide, cx, 0, cx, h);
        g.DrawLine(guide, 0, cy, w, cy);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.DrawLine(guide, 0, 0, w, h);
        g.DrawLine(guide, 0, h, w, 0);

        for (int r = 100; r < 400; r += 100)
            g.DrawEllipse(guide, cx - r, cy - r, r * 2, r * 2);
        using var tick = new Pen(ink, 2);
        for (int degree = 0; degree < 360; degree += 5)
        {
            float angle = degree * MathF.PI / 180;
            float dx = MathF.Cos(angle), dy = MathF.Sin(angle);
            int inner = degree % 30 == 0 ? 358 : 374;
            g.DrawLine(tick, cx + dx * inner, cy + dy * inner, cx + dx * 386, cy + dy * 386);
        }

        float scale = Math.Clamp(Math.Min(w / 680f, h / 660f), 0.40f, 1);
        using var caption = new Font("Microsoft YaHei UI", 24 * scale, FontStyle.Bold, GraphicsUnit.Pixel);
        using var dimensions = new Font(caption.FontFamily, 50 * scale, FontStyle.Bold, GraphicsUnit.Pixel);
        using var backing = new SolidBrush(Color.FromArgb(242, 10, 26, 52));
        const TextFormatFlags flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter
            | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;
        void Label(string text, int offset, Font font, Color color)
        {
            int width = (int)(485 * scale);
            int height = font.Height + 8;
            var rect = new Rectangle(cx - width / 2, cy + (int)(offset * scale) - height / 2, width, height);
            g.FillRectangle(backing, rect);
            TextRenderer.DrawText(g, text, font, rect, color, flags);
        }
        Label("缩放标定源   /   客户区物理像素", -218, caption, gold);
        Label($"{w} × {h} px", -147, dimensions, Color.White);
        Label("圆环直径 800 px    ·    网格间距 50 px", 145, caption, ink);
        Label($"源窗口收到左键按下 {clicks} 次", 199, caption, gold);

        int[] xs = [64, cx, w - 65], ys = [64, cy, h - 65];
        using var rim = new Pen(ink, 3);
        foreach (int x in xs)
        foreach (int y in ys)
            g.DrawEllipse(rim, x - 34, y - 34, 68, 68);

        // Reserve these two exact colours for measurements. Draw the reference
        // circle over guides and the nine solid squares over all decorations.
        using var circle = new Pen(Color.FromArgb(0x36, 0xE5, 0xC0), 12);
        g.DrawEllipse(circle, cx - 400, cy - 400, 800, 800);
        g.SmoothingMode = SmoothingMode.None;
        using var marker = new SolidBrush(Color.FromArgb(0xFF, 0x45, 0x8B));
        foreach (int x in xs)
        foreach (int y in ys)
            g.FillRectangle(marker, x - 20, y - 20, 41, 41);
    }
}
