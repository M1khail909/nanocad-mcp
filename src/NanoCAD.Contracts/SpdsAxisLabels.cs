using System.Security.Cryptography;
using System.Text.Json;

namespace NanoCAD.Contracts;

public sealed record SpdsAxisLabelEdit(string Handle, string ExpectedAxisToken, string Direction, int AxisIndex,
    int MarkerIndex, string ExpectedLabel, string Label, bool AllowManualNumbering = false) : EditSpec("set_spds_axis_label", [Handle]);

public sealed record SpdsAxisMarker(int index, string label, double[] center_ocs, double radius);
public sealed record SpdsAxisItem(string direction, int index, string axis_type, double[] geometry,
    bool visible, bool markers_hidden, SpdsAxisMarker[] markers, string? naming_mode = null)
{
    public bool back_markers_hidden { get; init; }
    public double? spacing_from_previous { get; init; }
    public string[] editable_parameters { get; init; } = [];
}
public sealed record SpdsAxisLabelChange(EntityRef @ref, string direction, int axis_index, int marker_index,
    string previous_label, string label, string expected_axis_token);

public static class SpdsAxisLabels
{
    public const string Operation = "set_spds_axis_label";
    public const string InspectSection = "spds";

    internal static SpdsAxisLabelEdit Parse(JsonElement input, string path, string[] handles)
    {
        string[] fields = ["operation", "handles", "expected_axis_token", "direction", "axis_index", "marker_index", "expected_label", "label", "allow_manual_numbering"];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in input.EnumerateObject())
            if (!seen.Add(field.Name) || !fields.Contains(field.Name, StringComparer.Ordinal))
                throw InputError.Create(path + "." + field.Name, "Unknown or duplicate field.");
        if (handles.Length != 1) throw InputError.Create(path + ".handles", "Select one native axis or axis grid.");

        string Text(string name, bool emptyAllowed = false)
        {
            if (input.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String &&
                item.GetString() is { Length: <= 128 } text && !text.Any(char.IsControl) &&
                (emptyAllowed || !string.IsNullOrWhiteSpace(text))) return text;
            throw InputError.Create(path + "." + name, "Expected a bounded single-line string.");
        }
        int Index(string name) => input.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number &&
            item.TryGetInt32(out int index) && index >= 0 ? index :
            throw InputError.Create(path + "." + name, "Expected a nonnegative zero-based index from the current observation.");

        string direction = Text("direction"), token = Text("expected_axis_token");
        if (direction is not ("standalone" or "x" or "y" or "radial" or "angular"))
            throw InputError.Create(path + ".direction", "Use the observed native axis direction.");
        if (token.Length != 64 || !token.All(Uri.IsHexDigit))
            throw InputError.Create(path + ".expected_axis_token", "Use the current SHA-256 axis token from inspection.");
        int axisIndex = Index("axis_index");
        if (direction == "standalone" && axisIndex != 0)
            throw InputError.Create(path + ".axis_index", "A standalone axis has index 0.");
        bool allowManualNumbering = false;
        if (input.TryGetProperty("allow_manual_numbering", out var allow))
        {
            if (allow.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw InputError.Create(path + ".allow_manual_numbering", "Expected a boolean.");
            allowManualNumbering = allow.GetBoolean();
        }
        return new(handles[0], token.ToUpperInvariant(), direction, axisIndex, Index("marker_index"), Text("expected_label", true), Text("label"), allowManualNumbering);
    }

    public static string Token(object state) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(state, Wire.Json)));

    public static SpdsAxisItem[] ExpectedAxes(SpdsAxisItem[] before, SpdsAxisLabelEdit edit)
    {
        int axis = Array.FindIndex(before, item => item.direction == edit.Direction && item.index == edit.AxisIndex);
        if (axis < 0 || edit.MarkerIndex < 0 || edit.MarkerIndex >= before[axis].markers.Length ||
            before[axis].markers[edit.MarkerIndex].index != edit.MarkerIndex)
            throw new DomainException("SPDS_AXIS_MARKER_NOT_FOUND", "The observed axis or marker is unavailable.");
        var marker = before[axis].markers[edit.MarkerIndex];
        if (!string.Equals(marker.label, edit.ExpectedLabel, StringComparison.Ordinal))
            throw new DomainException("PRECONDITION_FAILED", "The selected SPDS marker label changed. Inspect it again.");
        if (marker.label == edit.Label) return before;
        var after = (SpdsAxisItem[])before.Clone();
        if (before[axis].naming_mode is "automatic_from_start" or "automatic_from_end")
        {
            if (!edit.AllowManualNumbering)
                throw new DomainException("SPDS_AUTOMATIC_NUMBERING", "Changing this marker requires switching the selected grid direction to manual numbering. Inspect its naming_mode and supply allow_manual_numbering=true to authorize the change.");
            for (int i = 0; i < after.Length; i++)
                if (after[i].direction == edit.Direction) after[i] = after[i] with { naming_mode = "manual" };
        }
        var markers = (SpdsAxisMarker[])after[axis].markers.Clone();
        markers[edit.MarkerIndex] = marker with { label = edit.Label };
        after[axis] = after[axis] with { markers = markers };
        return after;
    }
}
