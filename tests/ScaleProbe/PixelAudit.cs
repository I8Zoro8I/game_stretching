using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ScaleProbe;

// Missing measurements are -1. A partial target set never passes.
internal sealed record AuditResult(bool Passed, int Targets, double HorizontalDiameter,
    double VerticalDiameter, double MaxInverseError, string Note);

internal static class PixelAudit
{
    public static AuditResult Analyze(Bitmap image, Size source)
    {
        if (source.Width <= 0 || source.Height <= 0)
            return new(false, 0, -1, -1, -1, "源图尺寸无效");

        double sx = (double)image.Width / source.Width, sy = (double)image.Height / source.Height;
        int cx = source.Width / 2, cy = source.Height / 2;
        var errors = new List<string>();
        int targets = 0;
        double maxError = -1;
        string worst = "";

        // Predictions only locate search regions. Measure the centroid of the actual
        // coloured pixels in each region, including both coordinates independently.
        var data = image.LockBits(new Rectangle(Point.Empty, image.Size),
            ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int[] row = new int[image.Width];
            foreach (int x in new[] { 64, cx, source.Width - 65 })
                foreach (int y in new[] { 64, cy, source.Height - 65 })
                {
                    int left = Math.Max(0, (int)Math.Floor((x - 44) * sx));
                    int right = Math.Min(image.Width, (int)Math.Ceiling((x + 45) * sx));
                    int top = Math.Max(0, (int)Math.Floor((y - 44) * sy));
                    int bottom = Math.Min(image.Height, (int)Math.Ceiling((y + 45) * sy));
                    long sumX = 0, sumY = 0;
                    int count = 0;
                    for (int v = top; v < bottom && right > left; v++)
                    {
                        Marshal.Copy(data.Scan0 + v * data.Stride + left * 4, row, 0, right - left);
                        for (int u = left; u < right; u++)
                        {
                            Color c = Color.FromArgb(row[u - left]);
                            if (c.R < 205 || Math.Abs(c.G - 69) > 50 || Math.Abs(c.B - 139) > 50) continue;
                            sumX += u;
                            sumY += v;
                            count++;
                        }
                    }

                    // Reject isolated pink noise, truncated blocks and solid colour frames.
                    double coverage = count / (41 * 41 * sx * sy);
                    if (coverage is < 0.75 or > 1.25) continue;
                    targets++;
                    double dx = ((double)sumX / count + 0.5) / sx - 0.5 - x;
                    double dy = ((double)sumY / count + 0.5) / sy - 0.5 - y;
                    double error = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    if (error > maxError)
                    {
                        maxError = error;
                        worst = $"靶心 ({x},{y}) 反算偏差 ({dx:F2},{dy:F2}) 源像素";
                    }
                }
        }
        finally
        {
            image.UnlockBits(data);
        }

        if (targets != 9) errors.Add($"有效洋红色块 {targets}/9，存在缺失、遮挡或面积异常");
        if (maxError > 1.5) errors.Add($"{worst}，单轴超过 1.5");

        // Each scan crosses one side of the cyan stroke. Measure its midline,
        // not the outer edge (which would add the pen width to the diameter).
        double Diameter(bool horizontal)
        {
            string axis = horizontal ? "水平" : "垂直";
            double scale = horizontal ? sx : sy;
            int center = horizontal ? cx : cy;
            int length = horizontal ? image.Width : image.Height;
            int cross = horizontal ? (int)((cy + 0.5) * sy) : (int)((cx + 0.5) * sx);
            double Midline(int position)
            {
                int start = Math.Max(0, (int)Math.Floor((position - 40) * scale));
                int end = Math.Min(length, (int)Math.Ceiling((position + 41) * scale));
                int first = -1, last = -1;
                for (int i = start; i < end; i++)
                {
                    Color c = horizontal ? image.GetPixel(i, cross) : image.GetPixel(cross, i);
                    if (Math.Abs(c.R - 54) > 50 || c.G < 179 || Math.Abs(c.B - 192) > 50) continue;
                    if (first == -1) first = i;
                    else if (i != last + 1) return -1;
                    last = i;
                }
                if (first < 0 || Math.Abs(last - first + 1 - 12 * scale) > 3) return -1;
                return (first + last) / 2.0;
            }

            double a = Midline(center - 400), b = Midline(center + 400);
            if (a < 0 || b < 0)
            {
                errors.Add($"{axis}轴青色圆环缺失、断裂或线宽异常");
                return -1;
            }
            double diameter = b - a;
            if (Math.Abs(diameter - 800 * scale) > 3)
                errors.Add($"{axis}直径 {diameter:F2}，预期 {800 * scale:F2} ± 3 输出像素");
            return diameter;
        }

        double width = Diameter(true), height = Diameter(false);
        return new(errors.Count == 0, targets, width, height, maxError,
            errors.Count == 0 ? "九靶反算与圆环直径均在容差内" : string.Join("。", errors));
    }
}
