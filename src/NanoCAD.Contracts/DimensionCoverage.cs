using System.Globalization;
using System.Text.Json;

namespace NanoCAD.Contracts;

public sealed record CoverageDepth(string Circle, string? ViewHandle, string Line);

public sealed record DimensionCoverageRequest(string Axes, string XDatum, string YDatum, string[] Circles,
    bool RequireDepth, CoverageDepth[] Depths, string[]? DimensionHandles, int StartIndex, int PageSize)
{
    public bool IncludeReview { get; init; }
    public static DimensionCoverageRequest Parse(JsonElement input, string[]? handles = null)
    {
        bool projected = handles == null;
        string x = projected ? "x_datum_line_index" : "x_datum_handle";
        string y = projected ? "y_datum_line_index" : "y_datum_handle";
        string circles = projected ? "circle_markers" : "circle_handles";
        string circle = projected ? "circle_marker" : "circle_handle";
        string line = projected ? "line_index" : "line_handle";
        static DomainException Invalid(string reason) => InputError.Create("$.dimension_coverage", reason);
        static void Check(JsonElement value, params string[] keys)
        {
            if (value.ValueKind != JsonValueKind.Object) throw Invalid("Expected a dimension coverage object.");
            var seen = new HashSet<string>();
            foreach (var p in value.EnumerateObject())
                if (!seen.Add(p.Name) || !keys.Contains(p.Name)) throw Invalid("Unknown or duplicate field " + p.Name);
        }
        static JsonElement Required(JsonElement value, string name) => value.TryGetProperty(name, out var child) ? child :
            throw Invalid("Missing " + name);
        static int Index(JsonElement value, int min = 0) =>
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int n) && n >= min ? n :
                throw Invalid($"Expected an integer of at least {min}.");
        static string Id(JsonElement value, bool numeric) => numeric ? Index(value).ToString(CultureInfo.InvariantCulture) :
            value.ValueKind == JsonValueKind.String ? Validation.NormalizeHandle(value.GetString()!) :
            throw Invalid("Use current entity handles.");
        static string[] Keys(JsonElement values, bool numeric)
        {
            if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() == 0)
                throw Invalid("Use a nonempty array.");
            var ids = values.EnumerateArray().Select(v => Id(v, numeric)).ToArray();
            if (ids.Distinct().Count() != ids.Length) throw Invalid("Use distinct selections.");
            return ids;
        }
        Check(input, x, y, circles, "axes", "require_depth", "depths", "dimension_handles", "start_index", "page_size", "include_review");
        var axes = input.TryGetProperty("axes", out var basis) ?
            basis.ValueKind == JsonValueKind.String ? basis.GetString()! : "" : "wcs";
        if (projected ? axes is not ("view" or "sheet") : axes != "wcs")
            throw Invalid(projected ? "Select view or sheet axes." : "Ordinary 2D geometry uses WCS axes.");
        var datumX = Id(Required(input, x), projected);
        var datumY = Id(Required(input, y), projected);
        if (datumX == datumY) throw Invalid("Select a distinct datum edge for each axis.");
        var selected = Keys(Required(input, circles), projected);
        bool require = input.TryGetProperty("require_depth", out var depthFlag) && depthFlag.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw Invalid("require_depth must be boolean.")
        };
        var depths = new List<CoverageDepth>();
        if (input.TryGetProperty("depths", out var rows))
        {
            if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() == 0) throw Invalid("Supply explicit depth line selections.");
            var remaining = selected.ToHashSet();
            foreach (var row in rows.EnumerateArray())
            {
                Check(row, projected ? [circle, "view_handle", line] : [circle, line]);
                var key = Id(Required(row, circle), projected);
                if (!remaining.Remove(key)) throw Invalid("Specify a depth line once per selected circle.");
                depths.Add(new(key, projected ? Id(Required(row, "view_handle"), false) : null, Id(Required(row, line), projected)));
            }
        }
        if (!projected)
        {
            var lines = depths.Select(d => d.Line).Append(datumX).Append(datumY).ToHashSet();
            if (selected.Any(lines.Contains)) throw Invalid("Circle and line handles must be different.");
            if (selected.Concat(lines).Except(handles!).Any())
                throw Invalid("Include every selected circle, datum and depth line in handles.");
        }
        return new(axes, datumX, datumY, selected, require, depths.ToArray(),
            input.TryGetProperty("dimension_handles", out var candidates) ? Keys(candidates, false) : null,
            input.TryGetProperty("start_index", out var start) ? Index(start) : 0,
            input.TryGetProperty("page_size", out var count) ? Index(count, 1) : 100)
        {
            IncludeReview = input.TryGetProperty("include_review", out var review) && review.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw Invalid("include_review must be boolean.")
            }
        };
    }
}

public sealed record DimensionPath(string status, string? from, string? dimension_handle, int steps);

public static class DimensionCoverageDisplay
{
    // Some native projected dimensions materialize their current numeric text in
    // the DWG override slot. A match is a current-value check only. It does not
    // prove that an arbitrary override will track a later model edit.
    public static string Check(string mode, string text, string? nativeText, double? nominal)
    {
        if (mode is "automatic_measurement" or "measurement_with_affixes") return "measurement_template";
        if (mode != "literal_override" || nominal is not > 0 || text != nativeText ||
            !double.TryParse(text.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double displayed) ||
            !double.IsFinite(displayed) || Math.Abs(displayed - nominal.Value) > Math.Max(1e-7, nominal.Value * 1e-9))
            return "requires_review";
        return "current_literal_matches_native_value";
    }
}

// The caller supplies verified native associations. A coordinate coincidence must
// never introduce an edge. Retain a shortest predecessor per node so even a long
// chain has linear storage and can be read across bounded response pages.
public sealed class DimensionNetwork
{
    private readonly Dictionary<string, List<(string Other, string Dimension)>> edges = new();
    public bool HasLinks(string source) => edges.ContainsKey(source);

    public void Connect(string a, string b, string dimension)
    {
        void Add(string start, string end)
        {
            if (!edges.TryGetValue(start, out var values)) edges.Add(start, values = []);
            values.Add((end, dimension));
        }
        Add(a, b);
        Add(b, a);
    }

    public Dictionary<string, DimensionPath> Paths(string datum, Action cancel)
    {
        var reached = new Dictionary<string, DimensionPath> { [datum] = new("datum", null, null, 0) };
        var queue = new Queue<string>();
        queue.Enqueue(datum);
        while (queue.TryDequeue(out var key))
        {
            cancel();
            if (!edges.TryGetValue(key, out var adjacent)) continue;
            foreach (var (other, dimension) in adjacent)
                if (reached.TryAdd(other, new(key == datum ? "direct" : "chain", key, dimension, reached[key].steps + 1)))
                    queue.Enqueue(other);
        }
        return reached;
    }
}
