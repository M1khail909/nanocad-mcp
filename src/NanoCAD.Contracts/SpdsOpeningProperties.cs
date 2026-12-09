using System.Text.Json;

namespace NanoCAD.Contracts;

public sealed record SpdsOpeningPropertyEdit(string Handle, string ExpectedSpdsToken, string Parameter, object ExpectedValue, object Value)
    : EditSpec(SpdsOpeningProperties.Operation, [Handle]);

public sealed record SpdsOpeningPropertyChange(EntityRef @ref, string kind, string parameter, object previous_value,
    object value, string expected_spds_token);

public static class SpdsOpeningProperties
{
    public const string Operation = "set_spds_opening_properties";

    internal static SpdsOpeningPropertyEdit Parse(JsonElement input, string path, string[] handles)
    {
        string[] fields = ["operation", "handles", "expected_spds_token", "parameter", "expected_value", "value"];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in input.EnumerateObject())
            if (!seen.Add(field.Name) || !fields.Contains(field.Name, StringComparer.Ordinal))
                throw InputError.Create(path + "." + field.Name, "Unknown or duplicate field.");
        if (handles.Length != 1) throw InputError.Create(path + ".handles", "Select one native SPDS door or window.");

        string? Text(string name) => input.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String
            ? item.GetString() : null;
        string? token = Text("expected_spds_token"), parameter = Text("parameter");
        if (token is not { Length: 64 } || !token.All(Uri.IsHexDigit))
            throw InputError.Create(path + ".expected_spds_token", "Use the current SHA-256 token from the SPDS inspection.");

        object Read(string name) => parameter switch
        {
            "mirror_x" or "mirror_y" => input.TryGetProperty(name, out var flag) && flag.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? flag.GetBoolean() : throw InputError.Create(path + "." + name, "Expected a boolean."),
            "representation" => Text(name) switch
            {
                string mode when mode is "Full" or "Simple" => mode,
                _ => throw InputError.Create(path + "." + name, "Expected Full or Simple.")
            },
            "panel_position" or "station_from_wall_start" => input.TryGetProperty(name, out var number) && number.ValueKind == JsonValueKind.Number &&
                number.TryGetDouble(out double offset) && double.IsFinite(offset) && Math.Abs(offset) <= SpdsDimensions.Maximum &&
                (parameter != "station_from_wall_start" || offset >= 0)
                ? offset : throw InputError.Create(path + "." + name, "Expected a bounded finite offset in millimeters."),
            _ => throw InputError.Create(path + ".parameter", "Use a property listed in editable_parameters for this native object.")
        };
        return new(handles[0], token.ToUpperInvariant(), parameter ?? "", Read("expected_value"), Read("value"));
    }
}
