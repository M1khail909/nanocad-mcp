using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using NanoCAD.Contracts;

namespace NanoCADBridge;

// Keep visual sampling entirely separate from dimensional measurements.
internal sealed class InspectionProjection(SolidInspectionView view, int size, Action check)
{
    private readonly List<(List<Point2[]> Paths, bool Context)> bodies = new();
    private readonly HashSet<List<Point2[]>> closed = new();

    internal void Add(List<Point2[]> paths, bool context, double nativeTolerance = 0)
    {
        bodies.Add((paths, context));
        if (!view.Section || paths.Count == 0) return;
        // Match endpoints for pixel fill only. A pair of disjoint vertical lines
        // can have even horizontal parity without bounding any closed region.
        var endpoints = new Dictionary<Point2, (Point2[] Path, int Index)>();
        foreach (var path in paths)
            foreach (int index in new[] { 0, path.Length - 1 })
            {
                var point = path[index];
                if (!endpoints.Remove(point)) endpoints[point] = (path, index);
            }
        while (endpoints.Count > 0)
        {
            check();
            var first = endpoints.First();
            endpoints.Remove(first.Key);
            if (nativeTolerance <= 0) return;
            var partner = endpoints.Where(p => Math.Abs(p.Key.X - first.Key.X) <= nativeTolerance &&
                Math.Abs(p.Key.Y - first.Key.Y) <= nativeTolerance).Take(2).ToArray();
            if (partner.Length != 1) return;
            var target = partner[0].Value;
            target.Path[target.Index] = first.Key;
            endpoints.Remove(partner[0].Key);
        }
        closed.Add(paths);
    }
    private static DomainException Unavailable(string why) => new("DRAWING_RENDER_UNAVAILABLE", why);

    internal Point2[] Trace(Func<double, Point2> project, double start, double end, bool line)
    {
        Point2 At(double t)
        {
            check();
            var p = project(t);
            if (!double.IsFinite(p.X) || !double.IsFinite(p.Y)) throw Unavailable("Boundary projection is not finite.");
            return p;
        }
        if (line) return [At(start), At(end)];
        // A full circle has identical endpoints. Start with multiple spans before
        // adapting each chord to the projected size of this curve or detail area.
        var values = Enumerable.Range(0, 17).Select(i => i == 16 ? end : start + (end - start) * (i / 16d)).ToArray();
        var initial = values.Select(At).ToArray();
        double span = Math.Max(initial.Max(p => p.X) - initial.Min(p => p.X), initial.Max(p => p.Y) - initial.Min(p => p.Y));
        if (view.Window is { } box)
            span = Math.Min(span, Math.Max(box[1].X - box[0].X, box[1].Y - box[0].Y));
        double error = Math.Max(span * 0.2 / size,
            initial.Max(p => Math.Max(Math.Abs(p.X), Math.Abs(p.Y))) * 2e-15);
        var path = new List<Point2> { initial[0] };
        void Sample(double a, double b, Point2 p, Point2 q)
        {
            double t = a + (b - a) / 2;
            if (t <= a || t >= b) { path.Add(q); return; }
            Point2 mid = At(t);
            // Probe off the midpoint to catch oscillations aligned with equal subdivisions.
            Point2 off = At(a + (b - a) * 0.3819660112501051);
            double dx = q.X - p.X, dy = q.Y - p.Y, d2 = dx * dx + dy * dy;
            double Error(Point2 v)
            {
                double u = d2 > 0 ? Math.Clamp(((v.X - p.X) * dx + (v.Y - p.Y) * dy) / d2, 0, 1) : 0;
                return Math.Max(Math.Abs(v.X - (p.X + u * dx)), Math.Abs(v.Y - (p.Y + u * dy)));
            }
            double deviation = Math.Max(Error(mid), Error(off));
            // Do not refine a remote arc to the pixel scale of a small crop.
            double allowance = error;
            if (view.Window is { } crop)
            {
                var gap = Math.Max(Math.Max(crop[0].X - Math.Max(p.X, q.X), Math.Min(p.X, q.X) - crop[1].X),
                    Math.Max(crop[0].Y - Math.Max(p.Y, q.Y), Math.Min(p.Y, q.Y) - crop[1].Y));
                allowance = Math.Max(error, gap / 4);
            }
            if (deviation > allowance)
            {
                Sample(a, t, p, mid);
                Sample(t, b, mid, q);
            }
            else path.Add(q);
        }
        for (int i = 1; i < values.Length; i++) Sample(values[i - 1], values[i], initial[i - 1], initial[i]);
        return path.ToArray();
    }

    internal byte[] Render(out double[][] window, out bool filled)
    {
        var points = bodies.Where(b => !b.Context).SelectMany(b => b.Paths).SelectMany(p => p);
        if (!points.Any()) throw Unavailable("No selected foreground boundary intersects this view.");
        double lowX = points.Min(p => p.X), lowY = points.Min(p => p.Y), highX = points.Max(p => p.X), highY = points.Max(p => p.Y);
        double pad = Math.Max(highX - lowX, highY - lowY) * 0.055;
        lowX -= pad; lowY -= pad; highX += pad; highY += pad;
        if (view.Window is { } rect)
        {
            lowX = rect[0].X; lowY = rect[0].Y; highX = rect[1].X; highY = rect[1].Y;
        }
        var scale = (size - 1) / Math.Max(highX - lowX, highY - lowY);
        if (!double.IsFinite(scale) || scale <= 0) throw Unavailable("The projection has no finite extent.");
        int width = Math.Max(1, (int)Math.Round((highX - lowX) * scale) + 1);
        int height = Math.Max(1, (int)Math.Round((highY - lowY) * scale) + 1);
        window = [[lowX, lowY], [highX, highY]];
        using var canvas = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        bool seen = false;
        filled = view.Section;
        using (var g = Graphics.FromImage(canvas))
        {
            g.Clear(Color.FromArgb(20, 28, 38));
            foreach (var body in bodies.OrderByDescending(b => b.Context))
            {
                check();
                if (body.Paths.Count == 0) continue;
                var cuts = view.Section ? Enumerable.Range(0, height).Select(_ => new List<double>()).ToArray() : null;
                var lines = new List<(PointF A, PointF B)>();
                foreach (var path in body.Paths)
                    for (int k = 1; k < path.Length; k++)
                    {
                        check();
                        double x0 = (path[k - 1].X - lowX) * scale, y0 = (highY - path[k - 1].Y) * scale;
                        double x1 = (path[k].X - lowX) * scale, y1 = (highY - path[k].Y) * scale;
                        if (!double.IsFinite(x0 + x1 + y0 + y1)) throw Unavailable("Cannot project this window at display precision.");
                        if (y1 < y0) { (y0, y1) = (y1, y0); (x0, x1) = (x1, x0); }
                        if (cuts != null && y0 < y1)
                        {
                            int begin = (int)Math.Clamp(Math.Ceiling(y0 - 0.5), 0, height);
                            int end = (int)Math.Clamp(Math.Ceiling(y1 - 0.5), 0, height);
                            for (int y = begin; y < end; y++)
                                cuts[y].Add(x0 + (x1 - x0) * ((y + 0.5 - y0) / (y1 - y0)));
                        }
                        // Clip before narrowing to GDI single precision.
                        double a = 0, b = 1;
                        bool Clip(double p, double d, int limit)
                        {
                            if (d == 0) return p >= 0 && p <= limit;
                            double u = -p / d, v = (limit - p) / d;
                            a = Math.Max(a, Math.Min(u, v)); b = Math.Min(b, Math.Max(u, v));
                            return a <= b;
                        }
                        if (Clip(x0, x1 - x0, width - 1) && Clip(y0, y1 - y0, height - 1))
                        {
                            PointF Map(double t) => new((float)(x0 + t * (x1 - x0)), (float)(y0 + t * (y1 - y0)));
                            lines.Add((Map(a), Map(b)));
                        }
                    }
                if (cuts != null)
                {
                    // Even-odd fill handles holes and islands. An open boundary must
                    // never produce a spurious stripe of material.
                    if (!closed.Contains(body.Paths) || cuts.Any(row => row.Count % 2 != 0)) filled = false;
                    else
                    {
                        using var brush = new SolidBrush(body.Context ? Color.FromArgb(58, 255, 190, 110) : Color.FromArgb(42, 103, 125));
                        g.SmoothingMode = SmoothingMode.None;
                        for (int y = 0; y < height; y++)
                        {
                            check();
                            var row = cuts[y]; row.Sort();
                            for (int k = 1; k < row.Count; k += 2)
                            {
                                double a = Math.Clamp(row[k - 1], 0, width), b = Math.Clamp(row[k], 0, width);
                                if (b <= a) continue;
                                g.FillRectangle(brush, (float)a, y, (float)(b - a), 1);
                                seen |= !body.Context;
                            }
                        }
                    }
                }
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using var pen = new Pen(body.Context ? Color.FromArgb(106, 255, 193, 124) : Color.FromArgb(164, 230, 244),
                    Math.Max(1.25f, size / 800f));
                foreach (var line in lines)
                {
                    g.DrawLine(pen, line.A, line.B);
                    seen |= !body.Context;
                }
            }
        }
        if (!seen) throw Unavailable("No foreground geometry in the chosen projection window.");
        using var data = new MemoryStream();
        canvas.Save(data, ImageFormat.Png);
        return data.ToArray();
    }
}
