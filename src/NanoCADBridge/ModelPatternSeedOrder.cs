using System.Text.Json;
using System.Text.Json.Nodes;

namespace NanoCADBridge;

// A pattern can materialize the seed's own sketch in its assigned predecessor
// chain. Accept this one transition only if the effective order is preserved.
internal static class ModelPatternSeedOrder
{
    internal static bool Prove(JsonElement before, JsonElement after, JsonElement retainedBefore,
        JsonElement retainedAfter, IEnumerable<string> sources, string[] ordered, string[] current,
        Func<JsonElement, JsonElement, bool> same)
    {
        var ids = ordered.ToHashSet();
        if (ids.Count != ordered.Length || current.Distinct().Count() != current.Length ||
            !current.Where(ids.Contains).SequenceEqual(ordered)) return false;
        string? body = before.GetProperty("body").GetString();
        if (string.IsNullOrEmpty(body) || after.GetProperty("body").GetString() != body ||
            !same(before.GetProperty("owner"), after.GetProperty("owner"))) return false;

        static Dictionary<string, JsonObject> Index(JsonArray array) =>
            array.Select(n => n!.AsObject()).ToDictionary(n => n["mc_id"]!.GetValue<string>());
        static JsonArray Rows(JsonElement value) => JsonNode.Parse(value.GetRawText())!.AsArray();
        var oldNodes = Index(Rows(before.GetProperty("nodes")));
        var nodes = Index(Rows(after.GetProperty("nodes")));
        var kept = Rows(retainedAfter);
        var features = Index(kept);
        static string? Anchor(JsonObject node) => node["native_order_before_id"]?.GetValue<string>();
        bool Owned(JsonObject node, string kind) =>
            node["host_solid_id"]?.GetValue<string>() == body && node["parameters"]?["kind"]?.GetValue<string>() == kind &&
            node["status"]?.GetValue<string>() == "Ok" && node["suppressed"]?.GetValue<bool>() == false;
        bool Pair(string id, string kind) => ids.Contains(id) && oldNodes.TryGetValue(id, out var a) &&
            nodes.TryGetValue(id, out var b) && Owned(a, kind) && Owned(b, kind);
        bool changed = false;
        foreach (var id in sources)
        {
            if (!features.TryGetValue(id, out var seed) || !Pair(id, "extrusion")) continue;
            var old = oldNodes[id];
            var prior = Anchor(old);
            if (Anchor(seed) == prior) continue;
            if (prior == null || !ids.Contains(prior) || prior == id ||
                old["parameters"]?["profile_id"]?.GetValue<string>() is not string profile || !Pair(profile, "profile") ||
                oldNodes[profile]["parameters"]?["parent_sketch_id"]?.GetValue<string>() is not string sketch ||
                !Pair(sketch, "sketch") || prior == sketch || prior == profile || Anchor(seed) != sketch ||
                old["parameters"]?["native_order_before_id"]?.GetValue<string>() != prior ||
                seed["parameters"]?["native_order_before_id"]?.GetValue<string>() != sketch ||
                !oldNodes[sketch].ContainsKey("native_order_before_id") || Anchor(oldNodes[sketch]) != null ||
                Anchor(nodes[sketch]) != prior) return false;
            nodes[sketch]["native_order_before_id"] = null;
            foreach (var p in new[] { oldNodes[profile], nodes[profile] })
                (p["parameters"]?["profile_editing"] as JsonObject)?.Remove("profile_token");
            foreach (var related in new[] { sketch, profile })
                if (!same(JsonSerializer.SerializeToElement(oldNodes[related]), JsonSerializer.SerializeToElement(nodes[related]))) return false;
            seed["native_order_before_id"] = prior;
            seed["parameters"]!["native_order_before_id"] = prior;
            changed = true;
        }
        if (!changed || !same(retainedBefore, JsonSerializer.SerializeToElement(kept))) return false;
        var variables = after.GetProperty("variables").EnumerateArray().ToDictionary(v => v.GetProperty("mc_id").GetString()!);
        return before.GetProperty("variables").EnumerateArray().All(v =>
            variables.TryGetValue(v.GetProperty("mc_id").GetString()!, out var actual) && same(v, actual));
    }
}
