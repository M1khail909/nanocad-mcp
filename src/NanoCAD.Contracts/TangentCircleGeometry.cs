namespace NanoCAD.Contracts;

// A tangent circle has a signed distance r to each supporting line and
// distance |r +/- R| to each supporting circle. Enumerating the signs gives
// all isolated branches. Native finite-curve contacts select among them.
public static class TangentCircleGeometry
{
    public abstract record Support(Point2 Origin);
    public sealed record Line(Point2 Start, Point2 End) : Support(Start);
    public sealed record Round(Point2 Center, double Radius) : Support(Center);
    public sealed record Solution(Point2 Center, double Radius);

    private readonly record struct Vector(double X, double Y, double Z)
    {
        public double Dot(Vector b) => X * b.X + Y * b.Y + Z * b.Z;
        public Vector Cross(Vector b) => new(Y * b.Z - Z * b.Y, Z * b.X - X * b.Z, X * b.Y - Y * b.X);
        public static Vector operator *(Vector a, double s) => new(a.X * s, a.Y * s, a.Z * s);
        public static Vector operator +(Vector a, Vector b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    }

    private readonly record struct Equation(Vector Normal, double Value)
    {
        public Equation Unit()
        {
            double length = Math.Sqrt(Normal.Dot(Normal));
            return length == 0 ? this : new(Normal * (1 / length), Value / length);
        }
    }

    public static IEnumerable<Solution> Solve(IReadOnlyList<Support> sources, double? fixedRadius)
    {
        if (sources.Count != (fixedRadius.HasValue ? 2 : 3))
            throw new ArgumentException("Expected two supports and a radius, or three supports.");
        var reference = sources.OfType<Round>().FirstOrDefault();
        var origin = reference?.Origin ?? sources[0].Origin;
        double Span(Point2 p) => Math.Max(Math.Abs(p.X - origin.X), Math.Abs(p.Y - origin.Y));
        double scale = Math.Max(fixedRadius ?? 0, sources.Max(s => Math.Max(Span(s.Origin),
            s is Line line ? Span(line.End) : ((Round)s).Radius)));
        if (!(scale > 0) || !double.IsFinite(scale)) yield break;
        Point2 Local(Point2 p) => new((p.X - origin.X) / scale, (p.Y - origin.Y) / scale);
        var supports = sources.Select(s => s is Line line
            ? (Support)new Line(Local(line.Start), Local(line.End))
            : new Round(Local(s.Origin), ((Round)s).Radius / scale)).ToArray();
        int circleIndex = Array.FindIndex(supports, s => s is Round);
        // Subtract the first circular equation from each other circular
        // equation. The shared x² + y² - r² terms cancel exactly.
        for (int mask = 0; mask < (1 << supports.Length); mask++)
        {
            double Sign(int i) => (mask & (1 << i)) == 0 ? 1 : -1;
            var rows = new List<Equation>(3);
            if (fixedRadius is double r) rows.Add(new(new(0, 0, 1), r / scale));
            double signedReferenceRadius = circleIndex >= 0 ? Sign(circleIndex) * ((Round)supports[circleIndex]).Radius : 0;
            for (int i = 0; i < supports.Length; i++)
            {
                if (supports[i] is Line line)
                {
                    double dx = line.End.X - line.Start.X, dy = line.End.Y - line.Start.Y;
                    double length = Math.Sqrt(dx * dx + dy * dy);
                    if (!(length > 0)) yield break;
                    double x = -dy / length, y = dx / length;
                    rows.Add(new(new(x, y, -Sign(i)), x * line.Start.X + y * line.Start.Y));
                }
                else if (i != circleIndex)
                {
                    var circle = (Round)supports[i];
                    var p = circle.Center;
                    double signedRadius = Sign(i) * circle.Radius;
                    rows.Add(new(new(2 * p.X, 2 * p.Y, 2 * (signedRadius - signedReferenceRadius)),
                        p.X * p.X + p.Y * p.Y - (signedRadius - signedReferenceRadius) * (signedRadius + signedReferenceRadius)));
                }
            }
            foreach (var v in Intersect(rows, signedReferenceRadius))
            {
                double radius = v.Z * scale;
                var center = new Point2(origin.X + v.X * scale, origin.Y + v.Y * scale);
                if (double.IsFinite(center.X) && double.IsFinite(center.Y) &&
                    radius >= CreateValidation.Minimum && radius <= CreateValidation.Maximum)
                    yield return new(center, radius);
            }
        }
    }

    private static IEnumerable<Vector> Intersect(List<Equation> rows, double signedRadius)
    {
        var a = rows[0].Unit();
        var b = rows[1].Unit();
        var direction = a.Normal.Cross(b.Normal);
        double lengthSquared = direction.Dot(direction);
        if (lengthSquared <= 1e-26) yield break;
        var point = (b.Normal.Cross(direction) * a.Value + direction.Cross(a.Normal) * b.Value) * (1 / lengthSquared);
        direction *= 1 / Math.Sqrt(lengthSquared);
        if (rows.Count == 3)
        {
            var c = rows[2].Unit();
            double determinant = c.Normal.Dot(direction);
            if (Math.Abs(determinant) > 1e-13)
                yield return point + direction * ((c.Value - c.Normal.Dot(point)) / determinant);
            yield break;
        }
        // Intersect the remaining line of center/radius values with the
        // first tangency cone, x² + y² = (r + signedRadius)².
        double q = point.Z + signedRadius;
        double aa = direction.X * direction.X + direction.Y * direction.Y - direction.Z * direction.Z;
        double bb = 2 * (point.X * direction.X + point.Y * direction.Y - q * direction.Z);
        double distanceSquared = point.X * point.X + point.Y * point.Y;
        double cc = distanceSquared - q * q;
        if (Math.Abs(aa) <= 1e-14)
        {
            if (Math.Abs(bb) > 1e-14) yield return point + direction * (-cc / bb);
            yield break;
        }
        double discriminant = bb * bb - 4 * aa * cc;
        // Bound cancellation using the terms before the subtraction in cc.
        // At tangency both bb and cc can vanish. Either sign of round-off
        // should then give one repeated root, never two competing contacts.
        const double roundoff = 32 * 2.2204460492503131e-16;
        double error = roundoff * (bb * bb + 4 * Math.Abs(aa) * (distanceSquared + q * q));
        if (discriminant < -error) yield break;
        double root = discriminant <= error ? 0 : Math.Sqrt(discriminant);
        if (root == 0)
        {
            yield return point + direction * (-bb / (2 * aa));
            yield break;
        }
        double numerator = -.5 * (bb + Math.CopySign(root, bb));
        yield return point + direction * (numerator / aa);
        yield return point + direction * (cc / numerator);
    }
}
