using System.Text.Json;

namespace NanoCAD.Contracts;

public sealed record SpdsOpeningCopyEdit(string Source, string Target, string SourceToken, string TargetToken, double Dx, double Dy)
    : EditSpec(SpdsOpeningCopy.Operation, [Source, Target]);

public static class SpdsOpeningCopy
{
    public const string Operation = "copy_spds_opening";

    internal static SpdsOpeningCopyEdit Parse(JsonElement input, string path, string[] handles)
    {
        if (handles.Length != 2) throw InputError.Create(path + ".handles", "Select the source opening followed by the destination wall.");
        var allowed = new HashSet<string>(StringComparer.Ordinal)
            { "operation", "handles", "expected_spds_token", "expected_wall_token", "displacement" };
        foreach (var field in input.EnumerateObject())
            if (!allowed.Remove(field.Name)) throw InputError.Create(path + "." + field.Name, "Unknown or duplicate field.");

        string Token(string key) => input.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String &&
            item.GetString() is { Length: 64 } token && token.All(Uri.IsHexDigit)
            ? token.ToUpperInvariant() : throw InputError.Create(path + "." + key, "Use the current SPDS inspection token.");

        if (!input.TryGetProperty("displacement", out var d) || d.ValueKind != JsonValueKind.Array || d.GetArrayLength() != 2 ||
            d.EnumerateArray().Any(v => v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out double n) ||
                !double.IsFinite(n) || Math.Abs(n) > SpdsDimensions.Maximum) || (d[0].GetDouble() == 0 && d[1].GetDouble() == 0))
            throw InputError.Create(path + ".displacement", "Supply a nonzero WCS XY displacement in millimeters.");
        return new(handles[0], handles[1], Token("expected_spds_token"), Token("expected_wall_token"), d[0].GetDouble(), d[1].GetDouble());
    }
}
