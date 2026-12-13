using System.Text.Json;

namespace NanoCAD.Contracts;

public sealed record CurveContinuityRequest(bool Closed, HashSet<string> ReverseHandles,
    Dictionary<int, string> Expectations, double? GapTolerance, double? AngleTolerance, double? CurvatureTolerance);

public static class GeometryReview
{
    public const string Continuity = "curve_continuity";
    public const string Difference = "solid_difference";

    internal static GeometryAnalysisArguments Parse(JsonElement input, string mode)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var read = new Dictionary<string, JsonElement>();
        var reverse = new HashSet<string>(StringComparer.Ordinal);
        var expectations = new Dictionary<int, string>();
        bool closed = false;
        bool components = false;
        double? gap = null, angle = null, curvature = null;
        SketchPlaneSpec? frame = null;
        foreach (var p in input.EnumerateObject())
        {
            if (!names.Add(p.Name)) throw Invalid("Duplicate argument: " + p.Name);
            var v = p.Value;
            switch (p.Name)
            {
                case "bridge_instance_id":
                case "document_id":
                case "expected_revision":
                case "handles": read.Add(p.Name, v); break;
                case "mode": break;
                case "workplane" when mode == Difference: frame = DrawingWorkplane.Parse(v); break;
                case "include_components" when mode == Difference:
                    if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Invalid("include_components must be boolean.");
                    components = v.GetBoolean();
                    break;
                case "closed" when mode == Continuity:
                    if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Invalid("closed must be boolean.");
                    closed = v.GetBoolean();
                    break;
                case "reverse_handles" when mode == Continuity:
                    if (v.ValueKind != JsonValueKind.Array) throw Invalid("Expected an array of handles to reverse.");
                    foreach (var h in v.EnumerateArray())
                        if (h.ValueKind != JsonValueKind.String || !reverse.Add(Validation.NormalizeHandle(h.GetString()!)))
                            throw Invalid("Use distinct reverse_handles from this traversal.");
                    break;
                case "gap_tolerance" when mode == Continuity: gap = Tolerance(p); break;
                case "angle_tolerance_degrees" when mode == Continuity:
                    angle = Tolerance(p);
                    if (angle >= 180) throw Invalid("The angular tolerance must be below 180 degrees.");
                    break;
                case "curvature_tolerance" when mode == Continuity: curvature = Tolerance(p); break;
                case "expectations" when mode == Continuity:
                    if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() == 0) throw Invalid("Select one or more joints.");
                    foreach (var item in v.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Count() != 2 ||
                            !item.TryGetProperty("joint_index", out var index) || index.ValueKind != JsonValueKind.Number ||
                            !index.TryGetInt32(out int i) || i < 0 || !item.TryGetProperty("expected", out var kind) ||
                            kind.ValueKind != JsonValueKind.String || kind.GetString() is not ("G0" or "G1" or "G2" or "corner") ||
                            !expectations.TryAdd(i, kind.GetString()!))
                            throw Invalid("Each distinct joint_index needs one expected G0, G1, G2 or corner.");
                    }
                    break;
                default: throw Invalid("Unknown argument for " + mode + ": " + p.Name);
            }
        }
        var args = Validation.Parse("inspect_objects", Wire.Element(read));
        if (args.BridgeId == null || args.DocumentId == null || args.ExpectedRevision == null || args.Handles is not { Length: > 0 } handles)
            throw Invalid("Specify the bridge, document, revision and source handles.");
        if (mode == Difference)
        {
            if (handles.Length != 2 || handles[0] == handles[1]) throw Invalid("Select two distinct solids, reference first.");
            return new(args, mode, null, frame) { IncludeComponents = components };
        }
        if (!reverse.IsSubsetOf(handles)) throw Invalid("Every reversed handle must occur in handles.");
        if (expectations.ContainsValue("G2") && curvature == null)
            throw Invalid("A G2 decision requires curvature_tolerance in inverse drawing units.");
        return new(args, mode, null) { Continuity = new(closed, reverse, expectations, gap, angle, curvature) };
    }

    private static double Tolerance(JsonProperty p)
    {
        if (p.Value.ValueKind != JsonValueKind.Number || !p.Value.TryGetDouble(out var value) || !double.IsFinite(value) || value < 0)
            throw Invalid(p.Name + " must be a nonnegative finite number.");
        return value;
    }

    private static DomainException Invalid(string reason) => new("INVALID_ARGUMENT", reason);
}

// Curvature is the vector dT/ds. Reversing the traversal negates T and leaves dT/ds unchanged.
public static class JointQuality
{
    public sealed record End(double[] Point, double[]? Tangent, double[]? Curvature);
    public sealed record Measurement(double gap, double? angle_degrees, double? curvature_vector_difference,
        bool connected, bool? tangent_continuous, bool? curvature_continuous, string? expected, string status);

    public static Measurement Compare(End incoming, End outgoing, double gapTolerance, double angleTolerance,
        double? curvatureTolerance, string? expected)
    {
        static double Length(double x, double y, double z) => Math.Sqrt(x * x + y * y + z * z);
        static double Delta(double[] a, double[] b) => Length(a[0] - b[0], a[1] - b[1], a[2] - b[2]);
        double gap = Delta(incoming.Point, outgoing.Point);
        double? angle = null;
        if (incoming.Tangent is { } u && outgoing.Tangent is { } v)
        {
            var cross = Length(u[1] * v[2] - u[2] * v[1], u[2] * v[0] - u[0] * v[2], u[0] * v[1] - u[1] * v[0]);
            angle = Math.Atan2(cross, u[0] * v[0] + u[1] * v[1] + u[2] * v[2]) * 180 / Math.PI;
        }
        double? difference = incoming.Curvature is { } a && outgoing.Curvature is { } b ? Delta(a, b) : null;
        if (difference is double d && !double.IsFinite(d)) difference = null;
        bool connected = gap <= gapTolerance;
        bool? tangent = !connected ? false : angle == null ? null : angle <= angleTolerance;
        bool? curvature = tangent != true ? tangent : difference == null || curvatureTolerance == null ? null : difference <= curvatureTolerance;
        bool? meets = expected switch
        {
            "corner" => !connected ? false : angle == null ? null : angle > angleTolerance,
            "G0" => connected,
            "G1" => tangent,
            "G2" => curvature,
            _ => null
        };
        return new(gap, angle, difference, connected, tangent, curvature, expected,
            expected == null ? "observed" : meets == null ? "unavailable" : meets.Value ? "met" : "not_met");
    }
}
