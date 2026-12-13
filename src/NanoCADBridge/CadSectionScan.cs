using NanoCAD.Contracts;
using Teigha.DatabaseServices;
using Teigha.Geometry;

namespace NanoCADBridge;

internal static partial class CadInspection
{
    private sealed record ScanLine(int index, string direction, double coordinate, string status, double? distance,
        double[]? start_wcs, double[]? end_wcs, string? reason);

    private static object Scan(Solid3d body, Solid3d? other, EntityRef[] refs, SectionScan plan, object units, Action check)
    {
        var budget = new SerializedCapacity357(Wire.PayloadBudget - 8192, check);
        double tol = Tolerance.Global.EqualPoint;
        using var first = CadPlanarSection.Open(body, plan.Plane, check);
        using var second = other == null ? null : CadPlanarSection.Open(other, plan.Plane, check);
        if (first.Region == null || (second != null && second.Region == null))
            throw new DomainException("SECTION_UNAVAILABLE", "The plane must intersect the interior of each selected solid.",
                false, new { first = first.Status, second = second?.Status });
        first.BoundaryCurves();
        second?.BoundaryCurves();
        ScanLine? minimum = null;
        List<ScanLine> samples = new();
        for (int i = plan.Start; i < plan.Start + plan.Count; i++)
        {
            check();
            Point2[] line = plan.At(i);
            bool vertical = i < plan.Columns;
            string axis = vertical ? "y" : "x";
            double coordinate = vertical ? line[0].X : line[0].Y;
            ScanLine row;
            try
            {
                var runs = Runs(first, line, check);
                var origin = first.World(line[0]);
                var direction = (first.World(line[1]) - origin).GetNormal();
                double[] At(double t) => P(origin + direction * t);
                if (second == null)
                {
                    var wall = InspectionIntervals.Wall(runs, 0, i, At);
                    row = new(i, axis, coordinate, wall.status, wall.minimum?.thickness, wall.minimum?.start_wcs,
                        wall.minimum?.end_wcs, wall.reason);
                }
                else
                {
                    var gap = SectionScan.Gap(runs, Runs(second, line, check), tol);
                    row = new(i, axis, coordinate, gap.status, gap.distance,
                        gap.first is { } a ? At(a) : null, gap.second is { } b ? At(b) : null,
                        gap.status switch
                        {
                            "overlap" => "An interior point lies in both bodies.",
                            "unavailable" or "partial" => "A crossing is unresolved, clipped or within native point tolerance.",
                            "no_pair" => "No incident material pair on this probe.",
                            _ => null
                        });
                }
            }
            catch (Exception e) when (LocalFailure(e)) { row = new(i, axis, coordinate, "unavailable", null, null, null, Reason(e)); }
            budget.Add(row);
            samples.Add(row);
            if (row.distance is double distance && (minimum == null || distance < minimum.distance)) minimum = row;
        }
        int end = plan.Start + plan.Count;
        bool full = plan.Start == 0 && end == plan.Total && samples.All(s => s.status is "measured" or "overlap");
        return new
        {
            mode = SectionScan.Mode,
            coordinate_system = "WCS",
            units,
            sources = refs,
            solver = "native_orthogonal_section_scan",
            measurement = second == null ? "wall_chord" : "directional_clearance",
            point_tolerance = tol,
            columns = plan.Columns,
            rows = plan.Rows,
            start_index = plan.Start,
            next_index = end < plan.Total ? (int?)end : null,
            complete = end == plan.Total,
            samples,
            page_minimum = minimum,
            required_minimum = plan.Limit,
            threshold_status = InspectionIntervals.Threshold(minimum?.distance, plan.Limit, full, tol),
            result_scope = "Only the returned centerlines in this plane. Values are directional upper bounds on a possible smaller gap or thinner wall. " +
                "The page minimum is local. Inspect other pages at the same revision, then refine near small values and unresolved lines. A missed or tangent line gives no clearance guarantee."
        };
    }
}
