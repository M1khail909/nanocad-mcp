using System.Text.Json;

namespace NanoCAD.Contracts;

// Inherit the sole-operation and recovery contract of native history placements.
// Omitting center retains the binding. A bounds-center factor edit resolves
// a new pivot from the current part bounds, even after an earlier rebind.
public sealed record ModelScaleEdit(string Mode, string[] Targets, string ExpectedLastItemId,
    ModelPlacement Placement, ModelPlacement? ExpectedPlacement, string? ExpectedAnchorId, bool ReplaceCenter)
    : ModelPlacementEdit(Mode, Targets, ExpectedLastItemId, Placement, ExpectedPlacement)
{
    public const double Minimum = 1e-5;

    // The editable factor is absolute. The current solid already includes the old factor.
    public bool CanRepresentVolume(double currentVolume)
    {
        double ratio = Placement.Vector.X / (ExpectedPlacement?.Vector.X ?? 1);
        double result = currentVolume * ratio * ratio * ratio;
        return double.IsFinite(result) && result > 0;
    }

    // Resolve the pivot before undoing the old factor for the range check.
    // A retained bounds-center mode can produce a different WCS point.
    public Point3 CheckedCenter(Point3 minimum, Point3 maximum, Point3? previousCenter)
    {
        if ((ExpectedPlacement == null) != (previousCenter == null))
            throw new DomainException("MODEL_STATE_UNAVAILABLE", "Read the resolved center of the current scale.");
        bool keepFixed = ExpectedAnchorId != null && !ReplaceCenter;
        bool unchangedBounds = ExpectedAnchorId == null && ExpectedPlacement?.Vector.X == Placement.Vector.X;
        var center = Placement.Center ?? (keepFixed || unchangedBounds ? previousCenter : null);
        double Axis(double low, double high, double? previous, double? requested)
        {
            double pivot = requested ?? (low * 0.5 + high * 0.5);
            bool Fits(double value)
            {
                var incoming = previous is { } prior ? prior + (value - prior) / ExpectedPlacement!.Vector.X : value;
                return double.IsFinite(pivot + (incoming - pivot) * Placement.Vector.X);
            }
            if (!double.IsFinite(pivot) || low > high || !Fits(low) || !Fits(high))
                throw new DomainException("INVALID_GEOMETRY", "The requested scale would exceed the numeric range of the native solid.");
            return pivot;
        }
        return new(Axis(minimum.X, maximum.X, previousCenter?.X, center?.X),
            Axis(minimum.Y, maximum.Y, previousCenter?.Y, center?.Y),
            Axis(minimum.Z, maximum.Z, previousCenter?.Z, center?.Z));
    }
}

public sealed record ModelScaleChange(EntityRef body_ref, string feature_id, double factor, string variable_id,
    string center_mode, double[] center, string? anchor_object_id, EntityRef? anchor_ref, EntityRef? former_anchor_ref);

public static partial class ModifyValidation
{
    private static ModelScaleEdit ParseModelScale(JsonElement item, string path, string[] handles, string operation)
    {
        bool edit = operation == "set_model_scale";
        Shape(item, path, edit
            ? ["operation", "handles", "expected_last_item_id", "factor", "center", "expected_factor", "expected_anchor_id"]
            : ["operation", "handles", "expected_last_item_id", "factor", "center"]);
        if (handles.Length != 1) throw Invalid(path + ".handles", "Select one native part body.");
        string Id(string name)
        {
            if (!Guid.TryParseExact(Text(item, name, path, 38), "B", out var id) || id == Guid.Empty)
                throw Invalid(path + "." + name, "Use the current nonempty native ID in braces from inspect_model_history.");
            return id.ToString("B").ToUpperInvariant();
        }
        double Factor(string name) => Number(Required(item, name, path), path + "." + name, ModelScaleEdit.Minimum, double.MaxValue);
        var last = Id("expected_last_item_id");
        var factor = Factor("factor");
        Point3? center = null;
        bool supplied = item.TryGetProperty("center", out var point);
        if (!edit || supplied)
        {
            if (point.ValueKind == JsonValueKind.Array && point.GetArrayLength() == 3)
            {
                double Axis(int i) => Number(point[i], $"{path}.center[{i}]", -double.MaxValue, double.MaxValue);
                center = new(Axis(0), Axis(1), Axis(2));
            }
            else if (point.ValueKind != JsonValueKind.String || point.GetString() != "bounds_center")
                throw Invalid(path + ".center", "Use bounds_center or an explicit WCS XYZ point.");
        }
        var expected = edit ? ModelPlacement.UniformScale(Factor("expected_factor"), null) : null;
        string? anchor = edit && Required(item, "expected_anchor_id", path).ValueKind != JsonValueKind.Null ? Id("expected_anchor_id") : null;
        return new(operation, handles, last, ModelPlacement.UniformScale(factor, center), expected, anchor, edit && supplied);
    }
}
