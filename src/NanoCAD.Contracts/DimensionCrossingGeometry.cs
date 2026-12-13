namespace NanoCAD.Contracts;

// The stored text has its own paper-plane axes. Comparing its WCS bounding box
// alone makes a long rotated label appear much larger than its true footprint.
public sealed record DimensionTextRectangle(Point2 Origin, double X, double Y, SheetBox Local)
{
    public static DimensionTextRectangle? Create(IReadOnlyList<Point2> points, Point2 direction)
    {
        if (points.Count < 2 || !double.IsFinite(direction.X) || !double.IsFinite(direction.Y) ||
            points.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y))) return null;
        double norm = Math.Sqrt(direction.X * direction.X + direction.Y * direction.Y);
        if (!(norm > 0) || !double.IsFinite(norm)) return null;
        var basis = new DimensionTextRectangle(points[0], direction.X / norm, direction.Y / norm, default);
        var corners = points.Select(basis.ToLocal).ToArray();
        var box = new SheetBox(corners.Min(c => c.X), corners.Min(c => c.Y), corners.Max(c => c.X), corners.Max(c => c.Y));
        return box.HasArea ? basis with { Local = box } : null;
    }

    private Point2 ToLocal(Point2 p) => new(X * (p.X - Origin.X) + Y * (p.Y - Origin.Y), X * (p.Y - Origin.Y) - Y * (p.X - Origin.X));
    private Point2 Paper(double x, double y) => new(Origin.X + X * x - Y * y, Origin.Y + Y * x + X * y);
    public Point2[] Corners() => [Paper(Local.Left, Local.Bottom), Paper(Local.Right, Local.Bottom),
        Paper(Local.Right, Local.Top), Paper(Local.Left, Local.Top)];

    private static bool Inside(SheetBox box, Point2 p) =>
        p.X >= box.Left && p.X <= box.Right && p.Y >= box.Bottom && p.Y <= box.Top;

    public Point2? Line(Point2 start, Point2 end, double tolerance)
    {
        var a = ToLocal(start);
        var b = ToLocal(end);
        var box = Local.Expand(tolerance);
        double lo = 0, hi = 1;
        bool Clip(double p, double q, double min, double max)
        {
            if (q == p) return p >= min && p <= max;
            double t1 = (min - p) / (q - p), t2 = (max - p) / (q - p);
            lo = Math.Max(lo, Math.Min(t1, t2));
            hi = Math.Min(hi, Math.Max(t1, t2));
            return lo <= hi;
        }
        if (!Clip(a.X, b.X, box.Left, box.Right) || !Clip(a.Y, b.Y, box.Bottom, box.Top)) return null;
        double t = (lo + hi) / 2;
        return new(start.X + (end.X - start.X) * t, start.Y + (end.Y - start.Y) * t);
    }

    public Point2? Text(DimensionTextRectangle other, double tolerance)
    {
        var outer = Local.Expand(tolerance);
        var otherBounds = other.Local.Expand(tolerance);
        var corners = other.Corners();
        foreach (var p in corners) if (Inside(outer, ToLocal(p))) return p;
        foreach (var p in Corners()) if (Inside(otherBounds, other.ToLocal(p))) return p;
        for (int i = 0; i < 4; i++)
            if (Line(corners[i], corners[(i + 1) % 4], tolerance) is { } crossing) return crossing;
        return null;
    }

    // Angles are counterclockwise in paper WCS. A support-circle hit outside
    // the retained sweep is irrelevant, including across the zero-angle seam.
    public Point2? Arc(Point2 center, double radius, double start, double sweep, double tolerance)
    {
        Point2 At(double t) => new(center.X + radius * Math.Cos(t), center.Y + radius * Math.Sin(t));
        var c = ToLocal(center);
        var box = Local.Expand(tolerance);
        var first = At(start);
        var last = At(start + sweep);
        if (Inside(box, ToLocal(first))) return first;
        if (Inside(box, ToLocal(last))) return last;
        double localStart = start - Math.Atan2(Y, X);
        Point2? Edge(double fixedCoordinate, bool vertical)
        {
            double delta = fixedCoordinate - (vertical ? c.X : c.Y);
            if (Math.Abs(delta) > radius) return null;
            double distance = Math.Sqrt(Math.Max(0, (radius - Math.Abs(delta)) * (radius + Math.Abs(delta))));
            foreach (double sign in new[] { -1.0, 1.0 })
            {
                var local = vertical ? new Point2(fixedCoordinate, c.Y + sign * distance) : new Point2(c.X + sign * distance, fixedCoordinate);
                if (!Inside(box, local)) continue;
                double offset = Math.Atan2(local.Y - c.Y, local.X - c.X) - localStart;
                offset -= Math.Floor(offset / Math.Tau) * Math.Tau;
                if (offset <= sweep + 1e-12 || Math.Tau - offset <= 1e-12) return Paper(local.X, local.Y);
            }
            return null;
        }
        // Test the actual edges, including tangencies. A tolerance-expanded edge alone
        // can lie outside the support circle and miss a tangent on the original edge.
        return Edge(Local.Left, true) ?? Edge(Local.Right, true) ?? Edge(Local.Bottom, false) ?? Edge(Local.Top, false)
            ?? Edge(box.Left, true) ?? Edge(box.Right, true) ?? Edge(box.Bottom, false) ?? Edge(box.Top, false);
    }
}
