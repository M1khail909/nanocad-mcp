using System.Text.Json;

namespace NanoCAD.Contracts;

public sealed record SpdsFormatEdit(string Handle, string ExpectedFormatToken, string Parameter, object ExpectedValue, object Value)
    : EditSpec("set_spds_format_properties", [Handle]);

public sealed record SpdsFormatChange(EntityRef @ref, string parameter, object previous_value, object value, string expected_format_token);

public static class SpdsFormat
{
    public const string Operation = "set_spds_format_properties";

    public static bool IsStandardSize(string? size) => size is "A0" or "A1" or "A2" or "A3" or "A4";

    internal static SpdsFormatEdit Parse(JsonElement input, string path, string[] handles)
    {
        string[] fields = ["operation", "handles", "expected_format_token", "parameter", "expected_value", "value"];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in input.EnumerateObject())
            if (!seen.Add(field.Name) || !fields.Contains(field.Name, StringComparer.Ordinal))
                throw InputError.Create(path + "." + field.Name, "Unknown or duplicate field.");
        if (handles.Length != 1) throw InputError.Create(path + ".handles", "Select one native SPDS format.");

        string Text(string name) => input.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String &&
            item.GetString() is { Length: <= 256 } text && !text.Any(char.IsControl)
            ? text : throw InputError.Create(path + "." + name, "Expected a bounded single-line string.");
        bool Flag(string name) => input.TryGetProperty(name, out var item) && item.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? item.GetBoolean() : throw InputError.Create(path + "." + name, "Expected a boolean.");
        int Sheet(string name) => input.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number &&
            item.TryGetInt32(out int number) && number >= 0 ? number : throw InputError.Create(path + "." + name, "Expected a nonnegative sheet number.");
        double Scale(string name) => input.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number &&
            item.TryGetDouble(out double number) && double.IsFinite(number) && number > 0 && number <= SpdsDimensions.Maximum
            ? number : throw InputError.Create(path + "." + name, "Expected a bounded positive scale.");
        int Zone(string name) => Sheet(name) is > 0 and var zone ? zone :
            throw InputError.Create(path + "." + name, "Expected a positive zone number.");
        string Size(string name) => Text(name) is var size && IsStandardSize(size) ? size :
            throw InputError.Create(path + "." + name, "Expected a supported standard size A0 through A4.");
        string token = Text("expected_format_token"), parameter = Text("parameter");
        if (token.Length != 64 || !token.All(Uri.IsHexDigit))
            throw InputError.Create(path + ".expected_format_token", "Use the current SHA-256 token from the format inspection.");
        return parameter switch
        {
            "sheet" or "sheet_count" => new(handles[0], token.ToUpperInvariant(), parameter, Sheet("expected_value"), Sheet("value")),
            "centring_marks" or "horizontal" or "zones" or "additional_fields"
                => new(handles[0], token.ToUpperInvariant(), parameter, Flag("expected_value"), Flag("value")),
            "dimension_scale" => new(handles[0], token.ToUpperInvariant(), parameter, Scale("expected_value"), Scale("value")),
            "first_zone" => new(handles[0], token.ToUpperInvariant(), parameter, Zone("expected_value"), Zone("value")),
            "size" => new(handles[0], token.ToUpperInvariant(), parameter, Size("expected_value"), Size("value")),
            _ => throw InputError.Create(path + ".parameter", "Use a property listed in editable_parameters in the format inspection.")
        };
    }
}
