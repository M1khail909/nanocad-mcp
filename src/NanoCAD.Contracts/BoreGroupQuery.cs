using System.Globalization;
using System.Text.Json;

namespace NanoCAD.Contracts;

public sealed record BoreMaterialCheck(double MinimumMaterial, Point3[] SectionPoints);

public sealed record BoreGroupQuery(string[] FaceIds, string SnapshotToken, BoreMaterialCheck? MaterialCheck)
{
    private static DomainException Invalid(string message) => new("INVALID_ARGUMENT", "bore_group_query: " + message);

    private static void Fields(JsonElement item, params string[] allowed)
    {
        if (item.ValueKind != JsonValueKind.Object) throw Invalid("Expected an object.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in item.EnumerateObject())
            if (!allowed.Contains(field.Name) || !seen.Add(field.Name))
                throw Invalid("Unknown or duplicate field " + field.Name + ".");
    }

    private static double Number(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Number || !item.TryGetDouble(out var n) || !double.IsFinite(n))
            throw Invalid("Supply finite drawing values.");
        return n;
    }

    public static BoreGroupQuery Parse(JsonElement value)
    {
        Fields(value, "face_ids", "snapshot_token", "material_check");
        if (!value.TryGetProperty("snapshot_token", out var token) || token.ValueKind != JsonValueKind.String ||
            token.GetString() is not { Length: 64 } snapshot || !snapshot.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F'))
            throw Invalid("Supply the current B-rep snapshot_token of the selected body.");
        if (!value.TryGetProperty("face_ids", out var walls) || walls.ValueKind != JsonValueKind.Array || walls.GetArrayLength() == 0)
            throw Invalid("Select at least one cylindrical B-rep wall.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ids = new List<string>();
        foreach (var wall in walls.EnumerateArray())
        {
            if (wall.ValueKind != JsonValueKind.String || wall.GetString() is not { } id ||
                !long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n <= 0 ||
                id != n.ToString(CultureInfo.InvariantCulture) || !seen.Add(id))
                throw Invalid("Use distinct canonical B-rep face_ids from this body.");
            ids.Add(id);
        }
        BoreMaterialCheck? material = null;
        if (value.TryGetProperty("material_check", out var check))
        {
            Fields(check, "minimum_material", "section_points");
            if (!check.TryGetProperty("minimum_material", out var limit) || Number(limit) < 0)
                throw Invalid("Specify the required nonnegative minimum_material in drawing units.");
            var points = new List<Point3>();
            if (check.TryGetProperty("section_points", out var extra))
            {
                if (extra.ValueKind != JsonValueKind.Array || extra.GetArrayLength() == 0)
                    throw Invalid("Supply one or more WCS section_points or omit the field.");
                foreach (var point in extra.EnumerateArray())
                {
                    if (point.ValueKind != JsonValueKind.Array || point.GetArrayLength() != 3)
                        throw Invalid("Each section point must be a WCS XYZ triple.");
                    points.Add(new(Number(point[0]), Number(point[1]), Number(point[2])));
                }
            }
            material = new(Number(limit), points.ToArray());
        }
        return new(ids.ToArray(), snapshot, material);
    }
}
