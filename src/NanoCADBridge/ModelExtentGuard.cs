using System.Globalization;
using System.Text.Json.Nodes;

namespace NanoCADBridge;

internal static class ModelExtentGuard
{
    // No automatic-name flag in SDK 26. This is an exclusion check after
    // binding by exact feature and variable IDs, never a lookup by name.
    internal static bool OrdinaryDistance(string? name, string? description) =>
        string.IsNullOrEmpty(description) && name is { Length: > 4 } &&
        name.StartsWith("dist", StringComparison.Ordinal) && name[4] is >= '1' and <= '9' &&
        name.Skip(4).All(c => c is >= '0' and <= '9');

    internal static bool Literal(string? expression, double scalar, double distance) =>
        double.TryParse(expression, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
        double.IsFinite(value) && Math.Abs(value - scalar) <= 1e-8 && Math.Abs(scalar - distance) <= 1e-8;

    internal static bool Independent(int? variables, int? constraints, bool? localObjects) =>
        variables == 0 && constraints == 0 && localObjects == true;

    // Only called for a member of the actual change closure. These two
    // observations report recomputed reach, not a stored length setting.
    internal static void NormalizeThroughReach(JsonObject p)
    {
        if (p["kind"]?.GetValue<string>() != "extrusion" || p["extent"]?.GetValue<string>() != "All" ||
            p["part_operation"]?.GetValue<string>() != "Cut" ||
            !p.TryGetPropertyValue("distance_variable_id", out var driver) || driver != null ||
            p["terminal"] is not JsonObject terminal || terminal["extent"]?.GetValue<string>() != "All" ||
            p["distance"] is not JsonValue outer || terminal["distance"] is not JsonValue inner ||
            !outer.TryGetValue<double>(out var distance) || !double.IsFinite(distance) ||
            !inner.TryGetValue<double>(out var observed) || distance != observed) return;
        p.Remove("distance");
        terminal.Remove("distance");
    }
}
