namespace NanoCAD.Contracts;

// Sheet coordinates and projection coordinates can have different orientations.
public sealed record DimensionAxes(Point2 X, Point2 Y)
{
    public static DimensionAxes Sheet { get; } = new(new(1, 0), new(0, 1));
    public Point2 Direction(string direction) => direction switch
    {
        "horizontal" => X,
        "vertical" => Y,
        _ => throw new DomainException("INVALID_ARGUMENT", "Choose horizontal or vertical.")
    };
    public static double Distance(Point2 a, Point2 b, Point2 axis) => (b.X - a.X) * axis.X + (b.Y - a.Y) * axis.Y;
    public static bool Perpendicular(Point2 a, Point2 b, Point2 axis)
    {
        double span = AngularDimensionGeometry.Length(a, b);
        return span > 1e-7 && Math.Abs(Distance(a, b, axis)) <= span * 1e-8;
    }
    public static void CheckPlacement(Point2 first, Point2 second, Point2 axis, Point2 placement)
    {
        var normal = new Point2(-axis.Y, axis.X);
        if (Math.Abs(Distance(first, second, axis)) <= 1e-7 ||
            Math.Abs(Distance(first, placement, normal)) < .001 || Math.Abs(Distance(second, placement, normal)) < .001)
            throw new DomainException("INVALID_GEOMETRY", "Select two distinct coordinates and offset the dimension line from both picks.");
    }

    // A nonzero native vector before/after the actual view transformation resolves rotation.
    public static DimensionAxes FromRotation(Point2 local, Point2 sheet, int handedness)
    {
        double square = local.X * local.X + local.Y * local.Y;
        double cos = (local.X * sheet.X + handedness * local.Y * sheet.Y) / square;
        double sin = (local.X * sheet.Y - handedness * local.Y * sheet.X) / square;
        double norm = Math.Sqrt(cos * cos + sin * sin);
        if (handedness is not (1 or -1) || square <= 1e-14 || !double.IsFinite(norm) || Math.Abs(norm - 1) > 1e-7)
            throw new DomainException("VIEW_GEOMETRY_UNAVAILABLE", "The selected view does not provide an unambiguous planar orientation.");
        return new(new(cos / norm, sin / norm), new(-handedness * sin / norm, handedness * cos / norm));
    }
}
