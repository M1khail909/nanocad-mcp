using System.Text.Json;

namespace NanoCAD.Contracts;

public sealed record SpdsWallLayerAddition(string Material, double Thickness);

public sealed record SpdsWallPropertyEdit(string Handle, string ExpectedSpdsToken, string Parameter, object? ExpectedValue, object? Value)
    : EditSpec(SpdsWallProperties.Operation, [Handle])
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? LayerIndex { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool AllowTemplateDetach { get; init; }
}

public sealed record SpdsWallPropertyChange(EntityRef @ref, string parameter,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)] object? previous_value,
    object value, string expected_spds_token)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? layer_index { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool template_detached { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public double? previous_thickness { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public double? thickness { get; init; }
}

public static class SpdsWallProperties
{
    public const string Operation = "set_spds_wall_properties";
    public const int MaximumMaterialNameLength = 1024;
    public static bool ChangesLayerCount(string parameter) => parameter is "layer_insert" or "layer_remove";
    public static bool UsesLayerIndex(string parameter) => parameter is "layer_material" or "layer_position" or "layer_priority" or "layer_hatch" ||
        ChangesLayerCount(parameter);
    public static bool IsLayerProperty(string parameter) => UsesLayerIndex(parameter) || parameter == "components_are_reversed";

    internal static SpdsWallPropertyEdit Parse(JsonElement input, string path, string[] handles)
    {
        string[] fields = ["operation", "handles", "expected_spds_token", "parameter", "expected_value", "value", "layer_index", "allow_template_detach"];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in input.EnumerateObject())
            if (!seen.Add(field.Name) || !fields.Contains(field.Name, StringComparer.Ordinal))
                throw InputError.Create(path + "." + field.Name, "Unknown or duplicate field.");
        if (handles.Length != 1) throw InputError.Create(path + ".handles", "Select one native SPDS wall.");

        string? Text(string name) => input.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String
            ? item.GetString() : null;
        if (Text("expected_spds_token") is not { Length: 64 } token || !token.All(Uri.IsHexDigit))
            throw InputError.Create(path + ".expected_spds_token", "Use the current SHA-256 token from the SPDS inspection.");
        string parameter = Text("parameter") ?? "";
        bool indexed = UsesLayerIndex(parameter);
        int? layerIndex = null;
        if (input.TryGetProperty("layer_index", out var layer))
        {
            if (!indexed || layer.ValueKind != JsonValueKind.Number || !layer.TryGetInt32(out int index) || index < 0)
                throw InputError.Create(path + ".layer_index", "Use the zero-based index of the selected wall layer.");
            layerIndex = index;
        }
        else if (indexed)
            throw InputError.Create(path + ".layer_index", "A wall layer index is required for this property.");

        bool detach = false;
        if (input.TryGetProperty("allow_template_detach", out var allow))
        {
            if (!IsLayerProperty(parameter) || allow.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw InputError.Create(path + ".allow_template_detach", "Use a boolean when explicitly authorizing native detachment during a layer edit.");
            detach = allow.GetBoolean();
        }

        object? Read(string name)
        {
            if (!input.TryGetProperty(name, out var item))
                throw InputError.Create(path + "." + name, "The current and proposed wall property values are required.");
            bool expected = name == "expected_value";
            if (parameter == "layer_hatch") return SpdsWallHatchSpec.Parse(item, path + "." + name);
            if (ChangesLayerCount(parameter))
            {
                if (expected && item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out int count) && count >= 1)
                    return count;
                if (!expected && parameter == "layer_insert")
                    return ParseLayerAddition(item, path + "." + name);
                if (!expected && parameter == "layer_remove" && item.ValueKind == JsonValueKind.Null)
                    return null;
                throw InputError.Create(path + "." + name, expected ? "Use the current materials array length." : "Use null to remove the selected layer.");
            }
            if (parameter == "baseline_offset" &&
                item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out double offset) &&
                double.IsFinite(offset) && Math.Abs(offset) <= SpdsDimensions.Maximum)
                return offset;
            if (indexed && item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out int integer) &&
                (parameter == "layer_position" && integer >= 0 || parameter == "layer_priority" && (expected || integer >= 0)))
                return integer;
            if (parameter == "components_are_reversed" && item.ValueKind is JsonValueKind.True or JsonValueKind.False)
                return item.GetBoolean();
            if (parameter == "layer_material" && expected && item.ValueKind == JsonValueKind.Null)
                return null;
            string? text = Text(name);
            return parameter switch
            {
                "justification" when text is "Left" or "Center" or "Right" or "FromBaseLine" => text,
                "representation" when text is "Full" or "Contour" or "Simple" => text,
                "wall_type" when text is "Main" or "Internal" => text,
                "layer_material" when text is { Length: <= MaximumMaterialNameLength } && !text.Any(char.IsControl) &&
                    (expected || !string.IsNullOrWhiteSpace(text)) => text,
                _ => throw InputError.Create(path + "." + name, "Use a wall property value listed in the exact operation schema.")
            };
        }
        return new(handles[0], token.ToUpperInvariant(), parameter, Read("expected_value"), Read("value"))
        { LayerIndex = layerIndex, AllowTemplateDetach = detach };
    }

    private static SpdsWallLayerAddition ParseLayerAddition(JsonElement item, string path)
    {
        if (item.ValueKind != JsonValueKind.Object)
            throw InputError.Create(path, "Specify a catalog material and a thickness in millimeters.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in item.EnumerateObject())
            if (!seen.Add(field.Name) || field.Name is not ("material" or "thickness"))
                throw InputError.Create(path + "." + field.Name, "Unknown or duplicate field.");
        if (!item.TryGetProperty("material", out var material) || material.ValueKind != JsonValueKind.String ||
            material.GetString() is not { Length: <= MaximumMaterialNameLength } text ||
            string.IsNullOrWhiteSpace(text) || text.Any(char.IsControl))
            throw InputError.Create(path + ".material", "Choose an exact name from the current native wall material catalog.");
        if (!item.TryGetProperty("thickness", out var thickness) || thickness.ValueKind != JsonValueKind.Number ||
            !thickness.TryGetDouble(out double width) || !double.IsFinite(width) || width <= 0 || width > SpdsDimensions.Maximum)
            throw InputError.Create(path + ".thickness", "Use a bounded positive layer thickness in millimeters.");
        return new(text, width);
    }
}
