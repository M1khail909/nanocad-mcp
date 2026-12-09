using System.Text.Json;

namespace NanoCAD.Contracts;

public sealed record SpdsAxisPropertyEdit(string Handle, string ExpectedAxisToken, string Direction, int AxisIndex,
    string Parameter, object ExpectedValue, object Value) : EditSpec(SpdsAxisProperties.Operation, [Handle]);

public sealed record SpdsAxisPropertyChange(EntityRef @ref, string direction, int axis_index, string parameter,
    object previous_value, object value, string expected_axis_token);

public static class SpdsAxisProperties
{
    public const string Operation = "set_spds_axis_properties";

    internal static SpdsAxisPropertyEdit Parse(JsonElement input, string path, string[] handles)
    {
        string[] fields = ["operation", "handles", "expected_axis_token", "direction", "axis_index", "parameter", "expected_value", "value"];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in input.EnumerateObject())
            if (!seen.Add(field.Name) || !fields.Contains(field.Name, StringComparer.Ordinal))
                throw InputError.Create(path + "." + field.Name, "Unknown or duplicate field.");
        if (handles.Length != 1) throw InputError.Create(path + ".handles", "Select one native axis or axis grid.");

        string? Text(string name) => input.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String
            ? item.GetString() : null;
        if (Text("expected_axis_token") is not { Length: 64 } token || !token.All(Uri.IsHexDigit))
            throw InputError.Create(path + ".expected_axis_token", "Use the current SHA-256 axis token from inspection.");
        string? direction = Text("direction");
        if (direction is not ("standalone" or "x" or "y" or "radial" or "angular"))
            throw InputError.Create(path + ".direction", "Use the observed native axis direction.");
        if (!input.TryGetProperty("axis_index", out var item) || item.ValueKind != JsonValueKind.Number ||
            !item.TryGetInt32(out int index) || index < 0 || direction == "standalone" && index != 0)
            throw InputError.Create(path + ".axis_index", "Use the observed zero-based axis index. A standalone axis has index 0.");
        string parameter = Text("parameter") ?? "";
        object Read(string name) => parameter switch
        {
            "visible" or "markers_hidden" or "back_markers_hidden" =>
                input.TryGetProperty(name, out var flag) && flag.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? flag.GetBoolean() : throw InputError.Create(path + "." + name, "Expected a boolean."),
            "spacing_from_previous" =>
                input.TryGetProperty(name, out var number) && number.ValueKind == JsonValueKind.Number &&
                number.TryGetDouble(out double distance) && double.IsFinite(distance) && distance > 0 && distance <= SpdsDimensions.Maximum
                ? distance : throw InputError.Create(path + "." + name, "Expected a bounded positive axis spacing in millimeters."),
            _ => throw InputError.Create(path + ".parameter", "Use a property listed in editable_parameters in the axis inspection.")
        };
        if (parameter == "spacing_from_previous" && (direction is not ("x" or "y") || index == 0))
            throw InputError.Create(path + ".parameter", "Spacing requires a rectangular grid axis after the first axis.");
        return new(handles[0], token.ToUpperInvariant(), direction, index, parameter, Read("expected_value"), Read("value"));
    }
}
