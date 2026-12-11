using System.Text.Json;
using System.Text.Json.Serialization;

namespace NanoCAD.Contracts;

public sealed record SpdsWallHatchSpec(
    string type,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? pattern = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? scale = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? angle = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? spacing = null)
{
    public const int MaximumPatternNameLength = 255;

    internal static SpdsWallHatchSpec Parse(JsonElement input, string path)
    {
        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty("type", out var typeValue) ||
            typeValue.ValueKind != JsonValueKind.String)
            throw InputError.Create(path, "Specify hatch settings with a native type.");

        string type = typeValue.GetString()!;
        string[] fields = type switch
        {
            "predefined" or "custom" => ["type", "pattern", "scale", "angle"],
            "lines" => ["type", "spacing", "angle"],
            "solid" or "none" => ["type"],
            _ => throw InputError.Create(path + ".type", "Use predefined, custom, lines, solid, or none.")
        };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in input.EnumerateObject())
            if (!seen.Add(field.Name) || !fields.Contains(field.Name, StringComparer.Ordinal))
                throw InputError.Create(path + "." + field.Name, "Unknown, duplicate or inapplicable hatch field.");

        double ReadNumber(string name, bool positive)
        {
            if (input.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number &&
                item.TryGetDouble(out double number) && double.IsFinite(number) &&
                (!positive || number > 0 && number <= SpdsDimensions.Maximum))
                return number;
            throw InputError.Create(path + "." + name, positive ? "Use a bounded positive hatch value." : "Use a finite angle in radians.");
        }

        if (type is "solid" or "none") return new(type);
        if (type == "lines") return new(type, angle: ReadNumber("angle", false), spacing: ReadNumber("spacing", true));
        if (!input.TryGetProperty("pattern", out var name) || name.ValueKind != JsonValueKind.String ||
            name.GetString() is not { Length: <= MaximumPatternNameLength } pattern || !ValidPatternName(pattern))
            throw InputError.Create(path + ".pattern", "Use an installed hatch pattern name. Use solid as the type for solid fill.");
        return new(type, pattern, ReadNumber("scale", true), ReadNumber("angle", false));
    }

    public static bool ValidPatternName(string pattern) => !string.IsNullOrWhiteSpace(pattern) &&
        pattern.Length <= MaximumPatternNameLength && !pattern.Any(char.IsControl) &&
        pattern.IndexOfAny(['\\', '/', ':']) < 0 && !pattern.Equals("SOLID", StringComparison.OrdinalIgnoreCase);
}
