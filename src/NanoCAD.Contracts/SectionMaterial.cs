using System.Text.Json;

namespace NanoCAD.Contracts;

public sealed record SectionMaterialRequest(string View, string[] PaperHatches)
{
    internal static SectionMaterialRequest Parse(JsonElement value)
    {
        DomainException Invalid() => new("INVALID_ARGUMENT", "Supply one section view_handle and optionally distinct paper_hatch_handles.");
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        var names = new HashSet<string>();
        var hatches = new List<string>();
        string? view = null;
        foreach (var field in value.EnumerateObject())
        {
            if (!names.Add(field.Name)) throw Invalid();
            if (field.Name == "view_handle" && field.Value.ValueKind == JsonValueKind.String)
                view = Validation.NormalizeHandle(field.Value.GetString()!);
            else if (field.Name == "paper_hatch_handles" && field.Value.ValueKind == JsonValueKind.Array && field.Value.GetArrayLength() > 0)
            {
                foreach (var item in field.Value.EnumerateArray())
                    hatches.Add(item.ValueKind == JsonValueKind.String ? Validation.NormalizeHandle(item.GetString()!) : throw Invalid());
            }
            else throw Invalid();
        }
        if (view == null || hatches.Contains(view) || hatches.Distinct().Count() != hatches.Count) throw Invalid();
        return new(view, hatches.ToArray());
    }
}

// The cut and each individual hatch have even/odd loops. Distinct hatches form a union.
// Within a slab bounded by endpoints and proper intersections the vertical ordering
// is fixed and all strip areas are exact trapezoids for straight edges.
public static class SectionCoverage
{
    public sealed record Edge(Point2 A, Point2 B, int Group = -1)
    {
        public double Left => Math.Min(A.X, B.X);
        public double Right => Math.Max(A.X, B.X);
        public double At(double x) => A.Y + (B.Y - A.Y) * ((x - A.X) / (B.X - A.X));
    }
    public sealed record Area(string kind, double area, double[][] paper_polygon);
    public sealed record Band(double Low, double High);
    public sealed record Report(double Material, double Missing, double Excess, List<Area> Regions, List<Band> Left, List<Band> Right);

    public static Report Measure(IEnumerable<Edge> edges, double left, double right, double tolerance, Action check,
        SerializedCapacity357 budget)
    {
        if (!(left < right) || !double.IsFinite(left) || !double.IsFinite(right))
            throw new DomainException("SECTION_UNAVAILABLE", "Expected a finite section leg.");
        if (right - left <= tolerance)
            throw new DomainException("SECTION_UNAVAILABLE", "The section leg is shorter than the native point resolution.");
        var cuts = new SortedSet<double> { left, right };
        // Adjacent native edges can expose different floating-point values for
        // one vertex. A sliver between those values has no reliable ordering.
        // Anchor clusters at the first value so a chain cannot drift by more
        // than the native point tolerance. Keep the two leg limits exact.
        var raw = new List<Edge>();
        var coordinates = new SortedSet<double>();
        foreach (var edge in edges)
        {
            check();
            if (!double.IsFinite(edge.A.X) || !double.IsFinite(edge.A.Y) || !double.IsFinite(edge.B.X) || !double.IsFinite(edge.B.Y))
                throw new DomainException("SECTION_UNAVAILABLE", "Nonfinite section or hatch vertex.");
            raw.Add(edge);
            coordinates.Add(edge.A.X);
            coordinates.Add(edge.B.X);
        }
        var map = new Dictionary<double, double>();
        double anchor = double.NegativeInfinity;
        foreach (var x in coordinates)
        {
            check();
            if (Math.Abs(x - left) <= tolerance) anchor = left;
            else if (Math.Abs(x - right) <= tolerance) anchor = right;
            else if (x - anchor > tolerance) anchor = x;
            map[x] = anchor;
        }
        var spans = new List<Edge>();
        foreach (var input in raw)
        {
            check();
            var edge = new Edge(new(map[input.A.X], input.A.Y), new(map[input.B.X], input.B.Y), input.Group);
            if (edge.Right <= left || edge.Left >= right || edge.Right == edge.Left) continue;
            double start = Math.Max(left, edge.Left), end = Math.Min(right, edge.Right);
            cuts.Add(start);
            cuts.Add(end);
            spans.Add(edge);
        }
        // Generate additional cuts only inside the current vertex slab. Its active
        // edges are shared by all sub-slabs, including overlaps of separate hatches.
        double material = 0, missing = 0, excess = 0;
        var regions = new List<Area>();
        var leftBands = new List<Band>();
        var rightBands = new List<Band>();
        var sorted = spans.OrderBy(e => e.Left).ToArray();
        int next = 0;
        var active = new List<Edge>();
        double low = left;
        foreach (var high in cuts)
        {
            check();
            if (high == low) continue;
            active.RemoveAll(e => e.Right <= low);
            while (next < sorted.Length && sorted[next].Left <= low) active.Add(sorted[next++]);
            var intersections = new SortedSet<double> { high };
            for (int i = 0; i < active.Count; i++)
            {
                check();
                for (int j = i + 1; j < active.Count; j++)
                {
                    var a = active[i];
                    var b = active[j];
                    double l = a.At(low) - b.At(low), r = a.At(high) - b.At(high);
                    if ((l > 0 && r < 0) || (l < 0 && r > 0))
                    {
                        double at = low + (high - low) * (l / (l - r));
                        if (at > low && at < high) intersections.Add(at);
                    }
                }
            }
            foreach (var stop in intersections)
            {
                check();
                var levels = active.OrderBy(e => e.At((low + stop) / 2)).ToArray();
                var inside = new HashSet<int>();
                for (int i = 0; i < levels.Length; i++)
                {
                    var lower = levels[i];
                    if (!inside.Add(lower.Group)) inside.Remove(lower.Group);
                    if (i + 1 == levels.Length || inside.Count == 0) continue;
                    var upper = levels[i + 1];
                    double a = lower.At(low), b = upper.At(low), c = lower.At(stop), d = upper.At(stop);
                    double area = (stop - low) * ((b - a) + (d - c)) / 2;
                    if (!double.IsFinite(area) || b < a - tolerance || d < c - tolerance)
                        throw new DomainException("SECTION_UNAVAILABLE", "Section boundary ordering is unresolved.");
                    if (area <= 0) continue;
                    bool solid = inside.Contains(-1);
                    bool filled = inside.Count > (solid ? 1 : 0);
                    if (solid)
                    {
                        material += area;
                        if (low == left && b - a > tolerance) leftBands.Add(new(a, b));
                        if (stop == right && d - c > tolerance) rightBands.Add(new(c, d));
                    }
                    if (solid == filled || stop - low <= tolerance || Math.Max(b - a, d - c) <= tolerance) continue;
                    var region = new Area(solid ? "missing" : "in_void", area, [[low, a], [stop, c], [stop, d], [low, b]]);
                    budget.Add(region);
                    regions.Add(region);
                    if (solid) missing += area; else excess += area;
                }
                if (inside.Count != 0) throw new DomainException("SECTION_UNAVAILABLE",
                    $"Open {(inside.Contains(-1) ? "cut" : "hatch")} contour in paper X interval [{low:R}, {stop:R}].");
                low = stop;
            }
        }
        return new(material, missing, excess, regions, leftBands, rightBands);
    }

    public static IEnumerable<Band> ThroughMaterial(IEnumerable<Band> left, IEnumerable<Band> right, Edge line, double tolerance)
    {
        foreach (var a in left)
            foreach (var b in right)
            {
                double low = Math.Max(Math.Max(a.Low, b.Low), Math.Min(line.A.Y, line.B.Y));
                double high = Math.Min(Math.Min(a.High, b.High), Math.Max(line.A.Y, line.B.Y));
                if (high - low > tolerance) yield return new(low, high);
            }
    }
}
