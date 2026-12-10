using System.Text.Json;

namespace NanoCAD.Contracts;

public sealed record SpdsDimensionEdit(string OperationName, string Handle, string ExpectedSpdsToken,
    string Parameter, double ExpectedValue, double Value, bool AllowTemplateDetach = false) : EditSpec(OperationName, [Handle])
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? LayerIndex { get; init; }
}

public sealed record SpdsDimensionChange(EntityRef @ref, string kind, string parameter, double previous_value,
    double value, string expected_spds_token, string? previous_template_id, string? template_id)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? previous_step_count { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? step_count { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public double? previous_step_depth { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public double? step_depth { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? layer_index { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public double? previous_thickness { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public double? thickness { get; init; }
}

public static class SpdsDimensions
{
    public const string WallOperation = "set_spds_wall_dimensions";
    public const string StairOperation = "set_spds_stair_dimensions";
    public const string OpeningOperation = "set_spds_opening_dimensions";
    public const double Maximum = 1e9;

    internal static SpdsDimensionEdit Parse(JsonElement input, string path, string[] handles, string operation)
    {
        string[] fields = ["operation", "handles", "expected_spds_token", "parameter", "expected_value", "value", "allow_template_detach", "layer_index"];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in input.EnumerateObject())
            if (!seen.Add(field.Name) || !fields.Contains(field.Name, StringComparer.Ordinal))
                throw InputError.Create(path + "." + field.Name, "Unknown or duplicate field.");
        if (handles.Length != 1) throw InputError.Create(path + ".handles", "Select one native SPDS object.");

        string? ReadText(string name) => input.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;
        string? parameter = ReadText("parameter");
        double ReadNumber(string name, bool allowZero)
        {
            if (input.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out double value) &&
                double.IsFinite(value) && (allowZero ? value >= 0 : value > 0) && value <= Maximum &&
                (parameter != "step_count" || value == Math.Truncate(value))) return value;
            throw InputError.Create(path + "." + name, "Expected a bounded finite dimension in millimeters.");
        }

        string? token = ReadText("expected_spds_token");
        if (token is not { Length: 64 } || !token.All(Uri.IsHexDigit))
            throw InputError.Create(path + ".expected_spds_token", "Use the current SHA-256 token from the SPDS inspection.");
        string secondaryParameter = operation switch
        {
            WallOperation => "thickness",
            StairOperation => "width",
            _ => "sill_height"
        };
        bool extra = operation switch
        {
            WallOperation => parameter is "length" or "layer_thickness",
            StairOperation => parameter is "step_depth" or "step_count" or "run" or "first_step_offset" or "last_step_offset"
                or "start_left" or "start_right" or "end_left" or "end_right",
            _ => parameter is "width" or "length"
        };
        if (parameter == null || (parameter != "height" && parameter != secondaryParameter && !extra))
            throw InputError.Create(path + ".parameter", "Use a dimension listed in editable_parameters for this native object.");
        int? layerIndex = null;
        if (input.TryGetProperty("layer_index", out var layer))
        {
            if (parameter != "layer_thickness" || layer.ValueKind != JsonValueKind.Number || !layer.TryGetInt32(out int index) || index < 0)
                throw InputError.Create(path + ".layer_index", "Use the zero-based index of the selected material layer for layer_thickness.");
            layerIndex = index;
        }
        else if (parameter == "layer_thickness")
            throw InputError.Create(path + ".layer_index", "A wall layer index is required.");
        bool detach = false;
        if (input.TryGetProperty("allow_template_detach", out var allow))
        {
            if (operation == OpeningOperation)
                throw InputError.Create(path + ".allow_template_detach", "Opening edits retain the existing catalog template.");
            if (allow.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw InputError.Create(path + ".allow_template_detach", "Expected a boolean.");
            detach = allow.GetBoolean();
        }
        bool zeroAllowed = operation == StairOperation && parameter is "height" or "first_step_offset" or "last_step_offset" or
            "start_left" or "start_right" or "end_left" or "end_right" || parameter == "sill_height";
        return new(operation, handles[0], token.ToUpperInvariant(), parameter, ReadNumber("expected_value", true), ReadNumber("value", zeroAllowed), detach)
        {
            LayerIndex = layerIndex
        };
    }
}
