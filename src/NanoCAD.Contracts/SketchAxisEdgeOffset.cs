namespace NanoCAD.Contracts;

public static class SketchAxisEdgeOffset
{
    public const string Role = "axis_edge";

    public static void CheckDirection(string dimension, double dx, double dy)
    {
        double length = Math.Sqrt(dx * dx + dy * dy);
        double span = dimension == "distance_x" ? dx : dy;
        if (!double.IsFinite(length) || length <= 1e-7 || Math.Abs(span) > Math.Min(1e-7, length * 1e-8))
            throw new DomainException("SKETCH_EDGE_AXIS_MISMATCH",
                "For distance_x select a straight edge parallel to sketch Y. For distance_y select a straight edge parallel to sketch X.");
    }
}
