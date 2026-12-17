using System.Globalization;
using System.Text.Json;

namespace NanoCAD.Contracts;

public sealed record SpdsOpeningCatalogEdit(string Handle, string ExpectedCatalogToken, string Parameter, object ExpectedValue, object Value)
    : EditSpec(SpdsOpeningCatalog.Operation, [Handle]);

public sealed record SpdsOpeningCatalogField(string parameter, string native_key, string label, string value_type, object value,
    bool editable, string? blocked_reason, string[] choices);

public sealed record SpdsOpeningCatalogChange(EntityRef @ref, string kind, string parameter, object previous_value,
    object value, string expected_catalog_token, string[] changed_parameters);

public static class SpdsOpeningCatalog
{
    public const string Operation = "set_spds_opening_catalog_property";
    public const int MaximumTextLength = 1024;
    public static IReadOnlyList<string> TextFields { get; } = Array.AsReadOnly(
        new[] { "number", "position", "fill_type", "name", "note", "facade", "designation", "opening_angle", "floor", "template_name",
            "manufacturer", "finish", "handles", "lock", "closer", "hinges", "threshold", "fire_rating" });
    public static IReadOnlyList<string> NumberFields { get; } = Array.AsReadOnly(
        new[] { "mass", "height_from_floor", "frame_thickness", "second_frame_thickness", "quarter_length", "quarter_width",
            "first_leaf_width", "second_leaf_width" });
    public static IReadOnlyList<string> BooleanFields { get; } = Array.AsReadOnly(new[] { "show_swing_radius" });

    public static string? ValueType(string parameter) => TextFields.Contains(parameter, StringComparer.Ordinal) ? "string" :
        NumberFields.Contains(parameter, StringComparer.Ordinal) ? "number" :
        BooleanFields.Contains(parameter, StringComparer.Ordinal) ? "boolean" : null;

    internal static SpdsOpeningCatalogEdit Parse(JsonElement input, string path, string[] handles)
    {
        string[] fields = ["operation", "handles", "expected_catalog_token", "parameter", "expected_value", "value"];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in input.EnumerateObject())
            if (!seen.Add(field.Name) || !fields.Contains(field.Name, StringComparer.Ordinal))
                throw InputError.Create(path + "." + field.Name, "Unknown or duplicate field.");
        if (handles.Length != 1) throw InputError.Create(path + ".handles", "Select one native catalog door or window.");

        string? ReadText(string name) => input.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String
            ? item.GetString() : null;
        if (ReadText("expected_catalog_token") is not { Length: 64 } token || !token.All(Uri.IsHexDigit))
            throw InputError.Create(path + ".expected_catalog_token", "Use the current SHA-256 token in the catalog inspection.");
        var parameter = ReadText("parameter");
        var valueType = parameter == null ? null : ValueType(parameter);
        if (valueType == null)
            throw InputError.Create(path + ".parameter", "Use a catalog field marked editable in the inspection.");

        object Read(string name)
        {
            if (!input.TryGetProperty(name, out var item))
                throw InputError.Create(path + "." + name, "The current and proposed catalog values are required.");
            if (valueType == "boolean" && item.ValueKind is JsonValueKind.True or JsonValueKind.False)
                return item.GetBoolean();
            if (valueType == "number" && item.ValueKind == JsonValueKind.Number &&
                item.TryGetDouble(out double number) && double.IsFinite(number) && number >= 0 && number <= SpdsDimensions.Maximum &&
                (name == "expected_value" || parameter is "mass" or "height_from_floor" || number > 0))
                return number;
            if (valueType == "string" && item.ValueKind == JsonValueKind.String &&
                item.GetString() is { Length: <= MaximumTextLength } value && !value.Any(char.IsControl) &&
                (parameter != "opening_angle" || ValidAngle(value)))
                return value;
            throw InputError.Create(path + "." + name, "Use a valid literal value of the type reported in the catalog inspection.");
        }

        return new(handles[0], token.ToUpperInvariant(), parameter!, Read("expected_value"), Read("value"));
    }

    private static bool ValidAngle(string text) => double.TryParse(text, NumberStyles.AllowDecimalPoint,
        CultureInfo.InvariantCulture, out double degrees) && degrees is >= 0 and <= 180;
}
