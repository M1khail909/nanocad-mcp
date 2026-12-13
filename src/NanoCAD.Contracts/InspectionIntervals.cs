namespace NanoCAD.Contracts;

public readonly record struct SectionRun(string Kind, double Start, double End);
public sealed record WallChord(double thickness, double[] start_wcs, double[] end_wcs);
public sealed record WallProbe(int section_index, int segment_index, string status, int measured_walls,
    WallChord? minimum, string? reason);
public sealed record PassageDiameter(double angle_degrees, double[] direction, string status, double? width,
    double? negative_radius, double? positive_radius, double[]? negative_wcs, double[]? positive_wcs,
    string? reason)
{
    public double? Clearance() => status == "blocked" ? 0 : negative_radius is double a && positive_radius is double b
        ? Math.Min(a, b) : negative_radius ?? positive_radius;
}
public sealed record PassageStation(double distance, string status, double[]? center_wcs, double[]? tangent,
    PassageDiameter[] diameters, double? minimum_radius, string? reason);

// Only a transition between positively classified material and void supports a wall witness.
// A clipped run, a tangent touch or an unresolved sliver cannot create a new minimum.
public static class InspectionIntervals
{
    public static WallProbe Wall(IReadOnlyList<SectionRun> runs, int section, int segment, Func<double, double[]> point)
    {
        WallChord? minimum = null;
        int measured = 0;
        bool incomplete = runs.Count == 0;
        for (int i = 0; i < runs.Count; i++)
        {
            var run = runs[i];
            if (run.Kind == "void") continue;
            if (run.Kind != "material" || i == 0 || i == runs.Count - 1 ||
                runs[i - 1].Kind != "void" || runs[i + 1].Kind != "void" || !(run.End > run.Start))
            {
                incomplete = true;
                continue;
            }
            measured++;
            if (minimum == null || run.End - run.Start < minimum.thickness)
                minimum = new(run.End - run.Start, point(run.Start), point(run.End));
        }
        string status = incomplete ? (measured > 0 ? "partial" : "unavailable") : measured == 0 ? "no_material" : "measured";
        return new(section, segment, status, measured, minimum,
            incomplete ? "A run was clipped, touched a boundary, or could not be classified." :
            measured == 0 ? "This segment found no material." : null);
    }

    // Both endpoints of this probe must lie beyond the body extents. Only the void containing
    // the requested path point belongs to this passage, even if another bore lies on the line.
    public static PassageDiameter Diameter(IReadOnlyList<SectionRun> runs, double angle, double[] direction,
        double center, double tolerance, Func<double, double[]> point)
    {
        PassageDiameter Unknown() => new(angle, direction, "unavailable", null, null, null, null, null,
            "The center or an incident crossing is unresolved.");
        int index = -1;
        for (int i = 0; i < runs.Count; i++)
            if (center - runs[i].Start > tolerance && runs[i].End - center > tolerance) { index = i; break; }
        if (index == -1) return Unknown();
        var run = runs[index];
        if (run.Kind == "material")
            return new(angle, direction, "blocked", 0, 0, 0, point(center), point(center), null);
        if (run.Kind != "void" || (index > 0 && runs[index - 1].Kind != "material") ||
            (index + 1 < runs.Count && runs[index + 1].Kind != "material")) return Unknown();
        double? negative = index == 0 ? null : center - run.Start;
        double? positive = index == runs.Count - 1 ? null : run.End - center;
        string status = negative != null && positive != null ? "enclosed" : "open_side";
        return new(angle, direction, status, negative + positive, negative, positive,
            negative == null ? null : point(run.Start), positive == null ? null : point(run.End),
            status == "open_side" ? "A ray reaches outside the body bounds without meeting material." : null);
    }

    public static string Threshold(double? value, double? limit, bool complete, double tolerance)
    {
        if (limit == null) return "not_requested";
        if (value == null) return "undetermined";
        if (value < limit - tolerance) return "below_minimum";
        if (!complete || value < limit) return "undetermined";
        return "meets_sampled_minimum";
    }
}
