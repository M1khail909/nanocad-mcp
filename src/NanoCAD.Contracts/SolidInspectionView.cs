using System.Text.Json;

namespace NanoCAD.Contracts;

public sealed record SolidInspectionView(string[] Handles, string[] Context, SketchPlaneSpec Frame, bool Section, Point2[]? Window)
{
    public const string Renderer = "projected_solid_boundaries";

    public static SolidInspectionView Parse(JsonElement input)
    {
        static DomainException Invalid(string message) => new("INVALID_ARGUMENT", message);
        if (input.ValueKind != JsonValueKind.Object) throw Invalid("solid_view requires an object.");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in input.EnumerateObject())
            if (!keys.Add(p.Name) || p.Name is not ("handles" or "context_handles" or "workplane" or "mode" or "window" or "normal" or "origin"))
                throw Invalid("Unexpected or duplicate solid_view property: " + p.Name);
        var seen = new HashSet<string>();
        string[] Read(string name)
        {
            if (!input.TryGetProperty(name, out var h) || h.ValueKind != JsonValueKind.Array || h.GetArrayLength() < 1)
                throw Invalid("Select one or more top-level solid handles per supplied group.");
            return h.EnumerateArray().Select(item =>
            {
                if (item.ValueKind != JsonValueKind.String) throw Invalid("A solid handle must be hexadecimal text.");
                var handle = Validation.NormalizeHandle(item.GetString()!);
                if (!seen.Add(handle)) throw Invalid("Select each solid once across foreground and context.");
                return handle;
            }).ToArray();
        }
        if (!input.TryGetProperty("mode", out var mode) || mode.ValueKind != JsonValueKind.String || mode.GetString() is not ("edges" or "section"))
            throw Invalid("Choose edges or section for solid_view.");
        SketchPlaneSpec frame;
        if (input.TryGetProperty("workplane", out var plane))
        {
            if (keys.Contains("normal") || keys.Contains("origin")) throw Invalid("Use either workplane or origin and normal.");
            frame = DrawingWorkplane.Parse(plane);
        }
        else
        {
            Point3 Triple(string name)
            {
                if (!input.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array || v.GetArrayLength() != 3 ||
                    v.EnumerateArray().Any(i => i.ValueKind != JsonValueKind.Number || !i.TryGetDouble(out double d) || !double.IsFinite(d) || Math.Abs(d) > 1e6))
                    throw Invalid("Supply origin and normal as finite WCS triples within the workplane coordinate range.");
                return new(v[0].GetDouble(), v[1].GetDouble(), v[2].GetDouble());
            }
            var origin = Triple("origin"); var n = Triple("normal");
            static Point3 Unit(Point3 p)
            {
                var length = Math.Sqrt(DrawingWorkplane.Dot(p, p));
                if (!(length > 0)) throw Invalid("A viewing normal must be nonzero.");
                return new(p.X / length, p.Y / length, p.Z / length);
            }
            n = Unit(n);
            var up = Math.Abs(n.Z) < 0.95 ? new Point3(0, 0, 1) : new Point3(0, 1, 0);
            var x = Unit(DrawingWorkplane.Normal(new(origin, up, n)));
            frame = new(origin, x, Unit(DrawingWorkplane.Normal(new(origin, n, x))));
        }
        return new(Read("handles"), keys.Contains("context_handles") ? Read("context_handles") : [],
            frame, mode.GetString() == "section", input.TryGetProperty("window", out var window) ? SectionScan.Window(window) : null);
    }
}
