using System.Text.Json;

namespace NanoCAD.Contracts;

public sealed record SpdsWallPropertyEdit(string Handle, string ExpectedSpdsToken, string Parameter, object ExpectedValue, object Value)
    : EditSpec(SpdsWallProperties.Operation, [Handle]);

public sealed record SpdsWallPropertyChange(EntityRef @ref, string parameter, object previous_value, object value, string expected_spds_token);

public static class SpdsWallProperties
{
    public const string Operation = "set_spds_wall_properties";

    internal static SpdsWallPropertyEdit Parse(JsonElement input, string path, string[] handles)
    {
        string[] fields = ["operation", "handles", "expected_spds_token", "parameter", "expected_value", "value"];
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
        object Read(string name)
        {
            if (parameter == "baseline_offset" && input.TryGetProperty(name, out var item) &&
                item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out double offset) &&
                double.IsFinite(offset) && Math.Abs(offset) <= SpdsDimensions.Maximum)
                return offset;
            string? text = Text(name);
            return parameter switch
            {
                "justification" when text is "Left" or "Center" or "Right" or "FromBaseLine" => text,
                "representation" when text is "Full" or "Contour" or "Simple" => text,
                "wall_type" when text is "Main" or "Internal" => text,
                _ => throw InputError.Create(path + "." + name, "Use a wall property value listed in the exact operation schema.")
            };
        }
        return new(handles[0], token.ToUpperInvariant(), parameter, Read("expected_value"), Read("value"));
    }
}
