using System.Text.Json;

namespace NanoCAD.Contracts;

// The sampling grid is implicit. Page it in the same order at every revision.
public sealed record SectionScan(SketchPlaneSpec Plane, Point2 Min, Point2 Max, int Columns, int Rows,
    int Start, int Count, double? Limit) : InspectionPlan
{
    public const string Mode = "section_scan";
    public int Total => Columns + Rows;
    public static Point2[] Window(JsonElement value)
    {
        var bounds = SolidSectionAnalysis.Segment(value);
        if (bounds[1].X <= bounds[0].X || bounds[1].Y <= bounds[0].Y)
            throw new DomainException("INVALID_ARGUMENT", "Supply strictly ordered lower and upper local XY corners.");
        return bounds;
    }

    internal static SectionScan Read(JsonElement input, double step, double? limit)
    {
        if (!input.TryGetProperty("window", out var box) || !input.TryGetProperty("workplane", out var frame))
            throw new DomainException("INVALID_ARGUMENT", "Specify the section workplane and local window.");
        var corners = Window(box);
        var width = corners[1].X - corners[0].X;
        var height = corners[1].Y - corners[0].Y;
        double nx = Math.Max(1, Math.Ceiling(width / step)), ny = Math.Max(1, Math.Ceiling(height / step));
        if (!double.IsFinite(nx + ny) || nx + ny > int.MaxValue)
            throw new DomainException("INVALID_ARGUMENT", "The scan index cannot represent this spacing. Subdivide the window.");
        int Index(string name, int defaultValue, int min)
        {
            if (!input.TryGetProperty(name, out var v)) return defaultValue;
            if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var i) || i < min)
                throw new DomainException("INVALID_ARGUMENT", $"Invalid {name}.");
            return i;
        }
        int start = Index("start_index", 0, 0);
        if (start >= nx + ny) throw new DomainException("INVALID_ARGUMENT", "start_index lies outside the scan.");
        return new(DrawingWorkplane.Parse(frame), corners[0], corners[1], (int)nx, (int)ny, start,
            Math.Min((int)(nx + ny) - start, Index("page_size", 64, 1)), limit);
    }

    public Point2[] At(int index)
    {
        if (index < 0 || index >= Total) throw new ArgumentOutOfRangeException(nameof(index));
        if (index < Columns)
        {
            double x = Min.X + (Max.X - Min.X) * ((index + 0.5) / Columns);
            return [new(x, Min.Y), new(x, Max.Y)];
        }
        double y = Min.Y + (Max.Y - Min.Y) * ((index - Columns + 0.5) / Rows);
        return [new(Min.X, y), new(Max.X, y)];
    }

    // An overlap is witnessed by material on both sides. A positive gap needs
    // physical transitions to void on both bodies, never cropped endpoints.
    public static ScanMeasure Gap(IReadOnlyList<SectionRun> first, IReadOnlyList<SectionRun> second, double tol)
    {
        bool uncertain = first.Count == 0 || second.Count == 0 ||
            first.Concat(second).Any(r => r.Kind is not ("material" or "void") || r.End - r.Start <= tol);
        ScanMeasure? best = null;
        int a = 0, b = 0;
        while (a < first.Count && b < second.Count)
        {
            var x = first[a]; var y = second[b];
            if (x.Kind != "material") { a++; continue; }
            if (y.Kind != "material") { b++; continue; }
            double lower = Math.Max(x.Start, y.Start), upper = Math.Min(x.End, y.End);
            if (upper - lower > tol)
            {
                var witness = lower + (upper - lower) / 2;
                return new("overlap", 0, witness, witness);
            }
            bool forward = x.End <= y.Start + tol;
            if (Math.Abs(lower - upper) <= tol)
                uncertain = true;
            else if (lower > upper && (forward
                ? a + 1 < first.Count && b > 0 && first[a + 1].Kind == "void" && second[b - 1].Kind == "void"
                : b + 1 < second.Count && a > 0 && second[b + 1].Kind == "void" && first[a - 1].Kind == "void"))
            {
                if (best == null || lower - upper < best.distance)
                    best = new("measured", lower - upper, forward ? upper : lower, forward ? lower : upper);
            }
            else uncertain = true;
            if (x.End <= y.End) a++; else b++;
        }
        if (best == null) return new(uncertain ? "unavailable" : "no_pair", null, null, null);
        return uncertain ? best with { status = "partial" } : best;
    }
}

public sealed record ScanMeasure(string status, double? distance, double? first, double? second);

public static class PassageSampling
{
    public static IEnumerable<double> Stations(double[] requested, double? spacing)
    {
        yield return requested[0];
        for (int i = 1; i < requested.Length; i++)
        {
            double start = requested[i - 1], delta = requested[i] - start;
            if (spacing is double step && delta > step)
            {
                double count = Math.Ceiling(delta / step);
                if (!double.IsFinite(count) || count > int.MaxValue)
                    throw new DomainException("INVALID_ARGUMENT", "Split the station range or increase max_station_spacing.");
                double last = start;
                for (int j = 1; j < count; j++)
                {
                    double distance = start + delta * (j / count);
                    if (!(distance > last && distance < requested[i]))
                        throw new DomainException("INVALID_ARGUMENT", "The station spacing is below numeric resolution.");
                    yield return last = distance;
                }
            }
            yield return requested[i];
        }
    }
}
