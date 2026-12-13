using System.Text.Json;

namespace NanoCAD.Contracts;

public sealed record WallSection(SketchPlaneSpec Plane, Point2[][] Segments);
public sealed record WallInspection(WallSection[] Sections, double? MinimumMaterial) : InspectionPlan;
public sealed record PassageInspection(string Path, double[] Distances, Point3? RadialDirection,
    double[] Angles, double? MinimumRadius, double? MaxStationSpacing = null) : InspectionPlan;
public sealed record HelixInspection(Point3 AxisOrigin, Point3 Axis, Point3 Radial, double Radius, double Pitch,
    double Turns, bool RightHanded, double? RadiusTolerance) : InspectionPlan;

public abstract record InspectionPlan
{
    public const string Wall = "minimum_wall", Passage = "passage_sections", Helix = "helix_deviation";

    internal static GeometryAnalysisArguments Parse(JsonElement input, string mode)
    {
        string[] common = ["bridge_instance_id", "document_id", "expected_revision", "handles"];
        string[] fields = mode switch
        {
            Wall => ["sections", "minimum_material"],
            Passage => ["path_handle", "distances", "radial_direction", "angles_degrees", "minimum_radius", "max_station_spacing"],
            SectionScan.Mode => ["workplane", "window", "scan_step", "required_minimum", "start_index", "page_size"],
            _ => ["axis_origin", "axis_direction", "radial_direction", "radius", "pitch", "turns", "right_handed", "radius_tolerance"]
        };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var read = new Dictionary<string, JsonElement>();
        foreach (var field in input.EnumerateObject())
        {
            if (!seen.Add(field.Name)) throw Invalid("Duplicate argument: " + field.Name);
            if (common.Contains(field.Name)) read.Add(field.Name, field.Value);
            else if (field.Name != "mode" && !fields.Contains(field.Name)) throw Invalid("Unknown " + mode + " argument: " + field.Name);
        }
        var args = Validation.Parse("inspect_objects", Wire.Element(read));
        if (args.BridgeId == null || args.DocumentId == null || args.ExpectedRevision == null ||
            (args.Handles is not { Length: 1 } && !(mode == SectionScan.Mode && args.Handles is { Length: 2 } h && h[0] != h[1])))
            throw Invalid("Specify current bridge, document, revision and one source, or two distinct solids for a section gap scan.");
        JsonElement Get(string name) => input.TryGetProperty(name, out var v) ? v : throw Invalid("Missing " + name + ".");
        double Positive(string name)
        {
            double v = Number(Get(name));
            return v > 0 ? v : throw Invalid(name + " must be positive.");
        }
        double? Optional(string name) => seen.Contains(name) ? Positive(name) : null;
        Point3 Vector(string name, bool direction = true)
        {
            var p = Get(name);
            if (p.ValueKind != JsonValueKind.Array || p.GetArrayLength() != 3) throw Invalid(name + " must be a WCS triple.");
            var value = new Point3(Number(p[0]), Number(p[1]), Number(p[2]));
            if (!direction) return value;
            double max = Math.Max(Math.Abs(value.X), Math.Max(Math.Abs(value.Y), Math.Abs(value.Z)));
            if (!(max > 0)) throw Invalid(name + " must be nonzero.");
            var scaled = new Point3(value.X / max, value.Y / max, value.Z / max);
            double len = Math.Sqrt(DrawingWorkplane.Dot(scaled, scaled));
            return new(scaled.X / len, scaled.Y / len, scaled.Z / len);
        }
        InspectionPlan plan;
        if (mode == SectionScan.Mode) plan = SectionScan.Read(input, Positive("scan_step"), Optional("required_minimum"));
        else if (mode == Wall)
        {
            var sections = Get("sections");
            if (sections.ValueKind != JsonValueKind.Array || sections.GetArrayLength() == 0)
                throw Invalid("Supply one or more wall sections.");
            plan = new WallInspection(sections.EnumerateArray().Select(s =>
            {
                if (s.ValueKind != JsonValueKind.Object || s.EnumerateObject().Count() != 2 ||
                    !s.TryGetProperty("workplane", out var plane) || !s.TryGetProperty("segments", out var probes) ||
                    probes.ValueKind != JsonValueKind.Array || probes.GetArrayLength() == 0)
                    throw Invalid("Each section needs a workplane and one or more local segments.");
                return new WallSection(DrawingWorkplane.Parse(plane), probes.EnumerateArray().Select(SolidSectionAnalysis.Segment).ToArray());
            }).ToArray(), Optional("minimum_material"));
        }
        else if (mode == Passage)
        {
            var path = Get("path_handle");
            if (path.ValueKind != JsonValueKind.String) throw Invalid("Supply the native centerline path_handle.");
            string handle = Validation.NormalizeHandle(path.GetString()!);
            if (handle == args.Handles[0]) throw Invalid("The centerline and solid must be distinct.");
            var stations = Values(Get("distances"));
            if (stations.Length < 2 || stations[0] < 0 || stations.Skip(1).Where((v, i) => v <= stations[i]).Any())
                throw Invalid("Use at least two increasing nonnegative distances from the path start.");
            double[] angles = seen.Contains("angles_degrees") ? Values(Get("angles_degrees")) : [0, 90];
            if (angles.Length == 0 || angles.Distinct().Count() != angles.Length || angles.Any(v => v < 0 || v >= 180))
                throw Invalid("Use distinct diameter angles in [0,180) degrees.");
            plan = new PassageInspection(handle, stations, seen.Contains("radial_direction") ? Vector("radial_direction") : null,
                angles, Optional("minimum_radius"), Optional("max_station_spacing"));
        }
        else
        {
            var axis = Vector("axis_direction");
            var radial = Vector("radial_direction");
            if (Math.Abs(DrawingWorkplane.Dot(axis, radial)) > 1e-10)
                throw Invalid("The radial direction at the start must be perpendicular to the helix axis.");
            var hand = Get("right_handed");
            if (hand.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Invalid("right_handed must be boolean.");
            double? tolerance = input.TryGetProperty("radius_tolerance", out var tol) ? Number(tol) : null;
            if (tolerance < 0) throw Invalid("radius_tolerance must be nonnegative.");
            plan = new HelixInspection(Vector("axis_origin", false), axis, radial, Positive("radius"), Positive("pitch"),
                Positive("turns"), hand.GetBoolean(), tolerance);
        }
        return new(args, mode, null) { Inspection = plan };
    }

    private static double[] Values(JsonElement v) => v.ValueKind == JsonValueKind.Array
        ? v.EnumerateArray().Select(Number).ToArray() : throw Invalid("Expected an array of finite numbers.");
    private static double Number(JsonElement v) => v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double n) && double.IsFinite(n)
        ? n : throw Invalid("Expected a finite number.");
    private static DomainException Invalid(string message) => new("INVALID_ARGUMENT", message);
}
