namespace NanoCAD.Contracts;

public static class SheetLabelIntersection
{
    public static bool Line(SheetBox box, Point2 start, Point2 end)
    {
        double lo = 0, hi = 1;
        bool Clip(double first, double last, double min, double max)
        {
            if (first == last) return first >= min && first <= max;
            var a = (min - first) / (last - first);
            var b = (max - first) / (last - first);
            lo = Math.Max(lo, Math.Min(a, b));
            hi = Math.Min(hi, Math.Max(a, b));
            return lo <= hi;
        }
        return Clip(start.X, end.X, box.Left, box.Right) && Clip(start.Y, end.Y, box.Bottom, box.Top);
    }

    // The start and sweep describe a counterclockwise arc in paper XY. Test
    // the arc endpoints and its intersections with each closed rectangle edge.
    public static bool Arc(SheetBox box, Point2 center, double radius, double start, double sweep)
    {
        bool Inside(double x, double y) => x >= box.Left && x <= box.Right && y >= box.Bottom && y <= box.Top;
        bool End(double t) => Inside(center.X + radius * Math.Cos(t), center.Y + radius * Math.Sin(t));
        if (End(start) || End(start + sweep)) return true;
        bool OnArc(double x, double y)
        {
            var angle = Math.Atan2(y - center.Y, x - center.X) - start;
            var offset = angle - Math.Floor(angle / Math.Tau) * Math.Tau;
            return offset <= sweep + 1e-12 || Math.Tau - offset <= 1e-12;
        }
        bool Edge(double fixedCoordinate, bool vertical)
        {
            double delta = fixedCoordinate - (vertical ? center.X : center.Y);
            if (Math.Abs(delta) > radius) return false;
            double distance = Math.Sqrt((radius - Math.Abs(delta)) * (radius + Math.Abs(delta)));
            var axisCenter = vertical ? center.Y : center.X;
            bool Hit(double value) => vertical
                ? value >= box.Bottom && value <= box.Top && OnArc(fixedCoordinate, value)
                : value >= box.Left && value <= box.Right && OnArc(value, fixedCoordinate);
            return Hit(axisCenter - distance) || Hit(axisCenter + distance);
        }
        return Edge(box.Left, true) || Edge(box.Right, true) || Edge(box.Bottom, false) || Edge(box.Top, false);
    }
}
