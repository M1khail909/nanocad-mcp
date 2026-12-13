using System.Text.Json;
using System.Text.Json.Nodes;
using NanoCAD.Contracts;

namespace NanoCADBridge;

// Compare two exclusive native dictionary chains. Membership is proved from
// hard ownership and matching forward and reverse IDs. Neither dictionary
// names nor cell coordinates are used to infer the native correspondence.
internal static class CadTableFieldStorageChain
{
    internal sealed record Link(string Id, string Owner, string Child, JsonElement Record);
    internal static bool Exact(JsonElement left, JsonElement right) => left.GetRawText() == right.GetRawText();
    internal static string Id(JsonElement record) => record.GetProperty("common").GetProperty("handle").GetString()!;
    internal static List<Link>? Chain(string carrier, string? extension, string field, Dictionary<string, JsonElement> records, Action cancel)
    {
        if (extension == null) return null;
        var chain = new List<Link>(); var seen = new HashSet<string>(); string owner = carrier, id = extension;
        while (id != field)
        {
            cancel(); if (!seen.Add(id) || !records.TryGetValue(id, out var record)) return null;
            var common = record.GetProperty("common");
            if (common.GetProperty("runtime_type").GetString() != "Teigha.DatabaseServices.DBDictionary" ||
                common.GetProperty("owner_handle").GetString() != owner || common.GetProperty("extension_handle").ValueKind != JsonValueKind.Null ||
                common.GetProperty("xdata").ValueKind != JsonValueKind.Null || record.GetProperty("dictionary_hard_owned").ValueKind != JsonValueKind.True) return null;
            var reactors = common.GetProperty("reactors");
            if (reactors.GetArrayLength() != 0 && (owner == carrier || reactors.GetArrayLength() != 1 || reactors[0].GetString() != owner)) return null;
            var entries = record.GetProperty("entries"); if (entries.GetArrayLength() != 1) return null;
            var edge = entries[0]; string child = edge.GetProperty("handle").GetString()!;
            if (!edge.GetProperty("owned").GetBoolean() || edge.GetProperty("owner_handle").GetString() != id ||
                !records.TryGetValue(child, out var next) || next.GetProperty("common").GetProperty("owner_handle").GetString() != id ||
                !Exact(edge.GetProperty("runtime_type"), next.GetProperty("common").GetProperty("runtime_type"))) return null;
            chain.Add(new(id, owner, child, record)); owner = id; id = child;
        }
        return chain.Count > 0 && records[field].TryGetProperty("table_formula_field", out _) ? chain : null;
    }

    internal static JsonObject Copy(JsonElement item) => JsonNode.Parse(item.GetRawText())!.AsObject();
    internal static void MoveOwner(JsonObject record, string actual, string prior)
    {
        var common = record["common"]!.AsObject(); common["owner_handle"] = prior;
        var reactors = common["reactors"]!.AsArray();
        // Only the reciprocal link to the proved hard owner may change.
        // Preserve and compare every other persistent reactor as an exact ID.
        if (actual == prior) return;
        for (int i = 0; i < reactors.Count; i++) if (reactors[i]!.GetValue<string>() == actual) reactors[i] = prior;
        var sorted = reactors.Select(value => value!.GetValue<string>()).OrderBy(value => value, StringComparer.Ordinal).ToArray();
        common["reactors"] = JsonSerializer.SerializeToNode(sorted, Wire.Json);
    }

    internal static Dictionary<string, JsonElement>? CompareContainers(List<Link> left, List<Link> right,
        Dictionary<string, JsonElement> old, Dictionary<string, JsonElement> current, Action cancel)
    {
        if (left.Count == 0 || left.Count != right.Count) return null;
        var staged = new Dictionary<string, JsonElement>();
        foreach (var (prior, actual) in left.Zip(right))
        {
            cancel();
            if (prior.Id != actual.Id && (old.ContainsKey(actual.Id) || current.ContainsKey(prior.Id))) return null;
            var record = Copy(actual.Record);
            MoveOwner(record, actual.Owner, prior.Owner);
            record["common"]!["handle"] = prior.Id;
            var edge = record["entries"]![0]!;
            edge["handle"] = prior.Child;
            edge["owner_handle"] = prior.Id;
            if (!Exact(Wire.Element(record), prior.Record)) return null;
            staged.Add(actual.Id, prior.Record);
        }
        return staged;
    }
}
