using System.Text.Json;
using System.Text.Json.Nodes;
using NanoCAD.Contracts;

namespace NanoCADBridge;

// A dimension token includes the other dimensions' reactors on every shared
// source. Capture the actual association handle before RemoveAssociativity can
// retire its object, then account only for preceding changes to that source.
internal sealed class DimensionAssociationSourcePlan
{
    private sealed record Change(int Index, string Association, bool Add);
    private readonly Dictionary<string, List<Change>> changes = new(StringComparer.Ordinal);

    internal void Track(int index, string action, string association, IEnumerable<string> oldSources, IEnumerable<string> requested)
    {
        var before = oldSources.ToHashSet(StringComparer.Ordinal);
        var after = action == "detach_dimension_association" ? new HashSet<string>(StringComparer.Ordinal) :
            requested.ToHashSet(StringComparer.Ordinal);
        foreach (var source in before.Union(after))
        {
            if (before.Contains(source) == after.Contains(source)) continue;
            if (!changes.TryGetValue(source, out var list)) changes.Add(source, list = []);
            list.Add(new(index, association, after.Contains(source)));
        }
    }

    internal JsonElement Expected(JsonElement baseline, int beforeIndex, string? selected)
    {
        if (changes.Count == 0 || beforeIndex == 0) return baseline;
        JsonArray? adjusted = null;
        int index = -1;
        foreach (var row in baseline.EnumerateArray())
        {
            index++;
            if (!changes.TryGetValue(row.GetProperty("handle").GetString()!, out var links)) continue;
            var planned = links.Where(link => link.Index < beforeIndex && link.Association != selected).ToArray();
            if (planned.Length == 0) continue;
            adjusted ??= JsonNode.Parse(baseline.GetRawText())!.AsArray();
            var root = adjusted[index]!["metadata"]!["root"]!;
            var reactors = root["reactors"]!.AsArray().Select(link => link!.GetValue<string>()).ToList();
            foreach (var link in planned)
            {
                if (reactors.Count(value => value == link.Association) != (link.Add ? 0 : 1))
                    throw new DomainException("DIMENSION_ASSOCIATION_CHANGED", "The prior source notification set differs from the declared association changes.");
                if (link.Add) reactors.Add(link.Association); else reactors.Remove(link.Association);
            }
            root["reactors"] = new JsonArray(reactors.OrderBy(link => link, StringComparer.Ordinal).Select(link => (JsonNode?)JsonValue.Create(link)).ToArray());
        }
        return adjusted == null ? baseline : Wire.Element(adjusted);
    }
}
