using System.Text.Json;

namespace NanoCAD.Contracts;

public sealed record TangentSource(string Handle, Point2 Near);
public sealed record TangentContact(string source_handle, double[] point_wcs);
public sealed record TangentCircleReport(int entity_index, double[] center_wcs, double radius, TangentContact[] contacts);

public sealed record TangentCircleSpec(TangentSource[] Sources, double? Radius, double? ContactTolerance, string LayerName)
    : EntitySpec("Circle", LayerName);

public static partial class CreateValidation
{
    private static TangentCircleSpec ParseTangentCircle(JsonElement item, string path, string layer)
    {
        Shape(item, path, "type", "layer", "construction", "sources", "radius", "contact_tolerance");
        if (Text(item, "construction", path) != "tangent")
            throw Invalid(path + ".construction", "Expected tangent for a circle constructed from existing curves.");
        var array = Required(item, "sources", path);
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() is not (2 or 3))
            throw Invalid(path + ".sources", "Select two curves and a radius, or three curves.");
        bool fixedRadius = item.TryGetProperty("radius", out var radius);
        if (fixedRadius != (array.GetArrayLength() == 2))
            throw Invalid(path + ".radius", "A radius is required with two curves and is determined by the geometry with three.");
        var sources = new List<TangentSource>();
        var handles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in array.EnumerateArray())
        {
            string at = $"{path}.sources[{sources.Count}]";
            Shape(entry, at, "handle", "near");
            var handle = Validation.NormalizeHandle(Text(entry, "handle", at));
            if (!handles.Add(handle)) throw Invalid(at + ".handle", "Each tangent source must be distinct.");
            sources.Add(new(handle, Point(entry, "near", at)));
        }
        return new(sources.ToArray(), fixedRadius ? Number(radius, path + ".radius", Minimum) : null,
            item.TryGetProperty("contact_tolerance", out var tolerance) ? Number(tolerance, path + ".contact_tolerance", Minimum) : null, layer);
    }
}
