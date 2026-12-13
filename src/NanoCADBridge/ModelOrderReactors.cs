using System.Text.Json;
using System.Text.Json.Nodes;
using NanoCAD.Contracts;

namespace NanoCADBridge;

// Order links may be reflected in three places: a raw persistent reactor,
// the selected native object's reverse inventory and the part's copy of
// that same resident record. A feature ID alone is not a DWG handle.
internal static class ModelOrderReactors
{
    internal sealed record Result(JsonElement OldBody, JsonElement Body, JsonElement OldDesign, JsonElement Design, bool Changed);
    sealed record Resident(string Native, string Raw, string Owner, string Type);
    static string? Text(JsonNode? value) => value?.GetValue<string>();
    static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;

    internal static Result Compare(JsonElement oldBody, JsonElement body, JsonElement oldDesign, JsonElement design,
        IReadOnlyDictionary<string, string?> previous, IReadOnlyDictionary<string, string?> current,
        IReadOnlySet<string> forming, Action cancel)
    {
        var leftBody = JsonNode.Parse(oldBody.GetRawText())!.AsObject();
        var rightBody = JsonNode.Parse(body.GetRawText())!.AsObject();
        var left = JsonNode.Parse(oldDesign.GetRawText())!.AsObject();
        var right = JsonNode.Parse(design.GetRawText())!.AsObject();
        var unchanged = new Result(oldBody, body, oldDesign, design, false);
        string? part = Text(left["body"]);
        if (part == null || !Ids.Equals(part, Text(right["body"])) || !Ids.Equals(Text(left["variables_owner"]), Text(right["variables_owner"])) ||
            left["construction"] is not JsonArray prior || right["construction"] is not JsonArray actual ||
            prior.Count != actual.Count || previous.Count != current.Count) return unchanged;
        var residents = new Dictionary<string, Resident>(Ids);
        var byHandle = new Dictionary<string, Resident>(Ids);
        var stored = new List<(Resident Record, JsonObject Old, JsonObject New)>();
        for (int i = 0; i < prior.Count; i++)
        {
            cancel();
            if (prior[i] is not JsonObject a || actual[i] is not JsonObject b || Text(a["id"]) is not string id ||
                !Ids.Equals(id, Text(b["id"]))) return unchanged;
            if (a["metadata"] is not JsonObject x || b["metadata"] is not JsonObject y ||
                Text(x["scope"]) != "exact_resident_DWG_owned_metadata" || Text(y["scope"]) != Text(x["scope"]) ||
                x["resident_identity"] is not JsonObject proof || proof.ToJsonString() != y["resident_identity"]?.ToJsonString() ||
                !Ids.Equals(Text(proof["native_id"]), id) || !Ids.Equals(Text(proof["native_owner_document_id"]), Text(left["variables_owner"])) ||
                Text(proof["raw_handle"]) is not string handle || Text(proof["raw_owner_handle"]) is not string owner ||
                Text(proof["runtime_type"]) is not string type) continue;
            var record = new Resident(id, handle, owner, type);
            if (!residents.TryAdd(id, record) || !byHandle.TryAdd(handle, record)) return unchanged;
            stored.Add((record, x, y));
        }
        // Only the changed native order pairs enter these sets. The caller
        // separately requires the full requested feature order and terminal.
        var removed = new HashSet<(string, string)>();
        var added = new HashSet<(string, string)>();
        var reassigned = new HashSet<string>(Ids);
        void Change(string target, string? before, string? after)
        {
            if (before == null || after == null || Ids.Equals(before, after) || !forming.Contains(before) ||
                !forming.Contains(after) || !residents.ContainsKey(target)) return;
            if (residents.ContainsKey(before)) removed.Add((before, target));
            if (residents.ContainsKey(after)) added.Add((after, target));
        }
        foreach (var pair in previous)
            if (forming.Contains(pair.Key) && current.TryGetValue(pair.Key, out var target))
            {
                Change(pair.Key, pair.Value, target);
                if (!Ids.Equals(pair.Value, target)) reassigned.Add(pair.Key);
            }
        Change(part, Text(left["last"]), Text(right["last"]));
        if (removed.Count == 0 && added.Count == 0 && reassigned.Count == 0) return unchanged;
        bool changed = false;
        void Links(Resident source, JsonNode? before, JsonNode? after, string kind)
        {
            if (before is not JsonArray a || after is not JsonArray b) return;
            Resident? Target(JsonNode? entry)
            {
                if (kind == "drawing")
                {
                    if (entry is not JsonObject row || row.Count != 4 || Text(row["native_target_id"]) is not string native ||
                        !residents.TryGetValue(native, out var bound) || !Ids.Equals(bound.Raw, Text(row["handle"])) ||
                        !Ids.Equals(bound.Owner, Text(row["owner_handle"])) || bound.Type != Text(row["runtime_type"])) return null;
                    return bound;
                }
                return Text(entry) is string id && (kind == "native" ? residents : byHandle).TryGetValue(id, out var value) ? value : null;
            }
            void Drop(JsonArray own, JsonArray other, HashSet<(string, string)> allowed)
            {
                for (int i = own.Count - 1; i >= 0; i--)
                {
                    cancel();
                    var target = Target(own[i]);
                    if (target == null || !allowed.Contains((source.Native, target.Native)) ||
                        own.Count(entry => Target(entry) == target) != 1 || other.Any(entry => Target(entry) == target)) continue;
                    own.RemoveAt(i);
                    changed = true;
                }
            }
            Drop(a, b, removed);
            Drop(b, a, added);
        }
        // A terminal swap can exchange the enumeration positions of two
        // existing entries in the part extension dictionary. Require a full
        // bijection of the original descriptors. Only resident records of
        // features with a changed predecessor may move between slots.
        void FeatureEntries(string dictionary, JsonArray a, JsonArray b)
        {
            if (a.Count != b.Count || a.ToJsonString() == b.ToJsonString()) return;
            var original = new Dictionary<string, string>(Ids);
            var seen = new HashSet<string>(Ids);
            bool Reassigned(JsonNode? entry)
            {
                return entry is JsonObject row && row["owned"]?.GetValue<bool>() == true &&
                    Text(row["handle"]) is string handle && byHandle.TryGetValue(handle, out var binding) &&
                    reassigned.Contains(binding.Native) && Ids.Equals(dictionary, binding.Owner) &&
                    Ids.Equals(Text(row["owner_handle"]), dictionary) && Text(row["runtime_type"]) == binding.Type;
            }
            for (int i = 0; i < a.Count; i++)
            {
                cancel();
                if (a[i] is not JsonObject x || b[i] is not JsonObject y ||
                    Text(x["handle"]) is not string before || Text(y["handle"]) is not string after ||
                    !original.TryAdd(before, x.ToJsonString()) || !seen.Add(after)) return;
                if (x.ToJsonString() != y.ToJsonString() && (!Reassigned(x) || !Reassigned(y))) return;
            }
            foreach (var entry in b)
            {
                cancel();
                if (original.GetValueOrDefault(Text(entry!["handle"])!) != entry.ToJsonString()) return;
            }
            b.Clear();
            foreach (var entry in a) b.Add(JsonNode.Parse(entry!.ToJsonString()));
            changed = true;
        }
        void Owned(JsonNode? before, JsonNode? after)
        {
            if (before is not JsonArray a || after is not JsonArray b || a.Count != b.Count) return;
            for (int i = 0; i < a.Count; i++)
            {
                cancel();
                if (a[i]?["common"] is not JsonObject x || b[i]?["common"] is not JsonObject y ||
                    Text(x["handle"]) is not string handle || !Ids.Equals(handle, Text(y["handle"]))) continue;
                if (Text(x["runtime_type"]) == "Teigha.DatabaseServices.DBDictionary" &&
                    Text(y["runtime_type"]) == Text(x["runtime_type"]) && a[i]?["entries"] is JsonArray entries && b[i]?["entries"] is JsonArray currentEntries)
                    FeatureEntries(handle, entries, currentEntries);
                if (!byHandle.TryGetValue(handle, out var record) || record.Type != Text(x["runtime_type"]) || record.Type != Text(y["runtime_type"])) continue;
                Links(record, x["reactors"], y["reactors"], "raw");
            }
        }
        Owned(leftBody["owned"], rightBody["owned"]);
        foreach (var item in stored)
        {
            cancel();
            Links(item.Record, item.Old["metadata"]?["root"]?["reactors"], item.New["metadata"]?["root"]?["reactors"], "raw");
            Links(item.Record, item.Old["reactor_observation"]?["native_reactor_ids"], item.New["reactor_observation"]?["native_reactor_ids"], "native");
            Links(item.Record, item.Old["reactor_observation"]?["drawing_reactors"], item.New["reactor_observation"]?["drawing_reactors"], "drawing");
            Owned(item.Old["metadata"]?["owned"], item.New["metadata"]?["owned"]);
        }
        return changed ? new(Wire.Element(leftBody), Wire.Element(rightBody), Wire.Element(left), Wire.Element(right), true) : unchanged;
    }
}
