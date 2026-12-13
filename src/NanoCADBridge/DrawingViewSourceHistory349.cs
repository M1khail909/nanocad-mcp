using System.Text.Json;
using System.Text.Json.Nodes;
using Multicad;
using NanoCAD.Contracts;
using static NanoCADBridge.CadDrawingViewEditState;

namespace NanoCADBridge;

// Completed snapshots only. A multi-source projection can cease to be an
// item of one part, but that transition must be proved across both inventories.
// This adapter never assigns a host/order or removes a native relationship.
internal static class DrawingViewSourceHistory349
{
    internal sealed record BodyState(McObjectId[] Contents, McObjectId Last, JsonElement Nodes);
    internal sealed record Plan(HashSet<McObjectId> Detached, Dictionary<McObjectId, BodyState> Bodies)
    {
        internal Dictionary<McObjectId, (string Host, string Previous)> Attached { get; } = new();
    }
    static string? Field(View view, string name) => view.Metadata.GetProperty(name).ValueKind == JsonValueKind.Null ?
        null : view.Metadata.GetProperty(name).GetString();
    static bool Equal(string? first, string? second) => string.Equals(first, second, StringComparison.Ordinal);
    static void Check(bool ok, string message) => Need(ok, message, "DRAWING_VIEW_UPDATE_MISMATCH");

    internal static Plan Observe(Snapshot before, Snapshot after, View[] selected, McObjectId[] sources, Action cancel)
    {
        if (sources.Length != 1 || !selected.Any(view => view.Metadata.GetProperty("sources").GetArrayLength() > 1))
            return Release(before, after, selected, sources.Select(id => id.ToString()).ToHashSet(StringComparer.Ordinal), cancel);

        // Joining a single source is the inverse of releasing the same view
        // group. Remove *only* the newly attached views from the observed tree
        // in memory, then compare every retained node with the original tree.
        var host = sources[0];
        var key = host.ToString();
        var group = selected.Select(v => v.Id).ToHashSet();
        var current = after.Views.Where(v => group.Contains(v.Id)).ToArray();
        Check(current.Length == selected.Length, "A retained source projection is missing.");
        var attaching = current.Where(v => Equal(Field(v, "host_solid"), key) &&
            Field(selected.Single(old => old.Id == v.Id), "host_solid") == null).ToArray();
        if (attaching.Length == 0) return Release(before, after, selected, new(StringComparer.Ordinal) { key }, cancel);
        Check(attaching.Length == selected.Length, "Only a complete ordinary projection group may rejoin its retained source.");
        foreach (var old in selected)
        {
            cancel();
            var prior = old.Metadata.GetProperty("sources").EnumerateArray().Select(v => v.GetString()).ToArray();
            Check(prior.Length > 1 && prior.Any(value => Equal(value, key)) && Field(old, "host_solid") == null && Field(old, "previous") == null,
                "A view cannot acquire an unrelated history host.");
        }
        var reverse = Release(after, before, current, new(StringComparer.Ordinal) { key }, cancel);
        Check(reverse.Detached.SetEquals(group) && reverse.Bodies.Count == 1 && reverse.Bodies.ContainsKey(host),
            "The rejoined group did not reproduce the complete prior history.");
        var body = after.Bodies.Single(b => b.Id == host);
        var result = new Plan(new(), new() { [host] = new(body.Contents, body.Last, body.Nodes) });
        foreach (var view in attaching)
        {
            Check(body.Previous.TryGetValue(view.Id, out var previous) &&
                Equal(Field(view, "previous"), previous.ToString()), "Rejoined view predecessor and body history disagree.");
            Check(Skip(view.Id, group, body.Previous) == host, "Rejoined view history does not terminate at the selected source.");
            result.Attached.Add(view.Id, (key, previous.ToString()));
        }
        Check(!after.Bodies.Where(b => b.Id != host).Any(b => group.Overlaps(b.Contents)),
            "A rejoined projection belongs to multiple histories.");
        return result;
    }
    private static Plan Release(Snapshot before, Snapshot after, View[] selected, HashSet<string> sourceKeys, Action cancel)
    {
        var selectedIds = selected.Select(view => view.Id).ToHashSet();
        var selectedByKey = before.Views.Where(view => selectedIds.Contains(view.Id)).ToDictionary(view => view.Id.ToString(), StringComparer.Ordinal);
        var detached = new HashSet<McObjectId>();
        foreach (var old in before.Views.Where(view => selectedIds.Contains(view.Id)))
        {
            cancel(); var current = after.Views.SingleOrDefault(view => view.Id == old.Id);
            Check(current != null, "A selected projection has no unique retained representation.");
            string? host = Field(old, "host_solid"), previous = Field(old, "previous");
            if (Equal(host, Field(current!, "host_solid")) && Equal(previous, Field(current!, "previous"))) continue;
            var oldSources = old.Metadata.GetProperty("sources").EnumerateArray().Select(id => id.GetString()).ToArray();
            var nextSources = current!.Metadata.GetProperty("sources").EnumerateArray().Select(id => id.GetString()).ToArray();
            Check(host != null && nextSources.Length > 1 && nextSources.Any(value => Equal(value, host)) && sourceKeys.Contains(host) && oldSources.Length == 1 && Equal(oldSources[0], host) &&
                Field(current!, "host_solid") == null && Field(current!, "previous") == null,
                "Only a verified single-host to retained-host multi-source projection may release its host and assigned predecessor together.");
            var formerHost = before.Bodies.SingleOrDefault(body => body.Model && Equal(body.Id.ToString(), host));
            Check(formerHost != null && formerHost.Contents.Contains(old.Id), "The former host does not contain the selected projection in its captured native history.");
            bool parentInGroup = previous != null && selectedByKey.TryGetValue(previous, out var parent) && Equal(Field(parent, "host_solid"), host);
            Check(Equal(previous, host) || parentInGroup, "The released view predecessor is outside its explicitly selected ordinary host group.");
            detached.Add(old.Id);
        }
        // A partially detached selected host group is not a verified native
        // transition. Unselected groups remain protected by the writer.
        foreach (var old in before.Views.Where(view => detached.Contains(view.Id)))
        {
            cancel(); string? host = Field(old, "host_solid");
            Check(before.Views.Where(view => selectedIds.Contains(view.Id) && Equal(Field(view, "host_solid"), host)).All(view => detached.Contains(view.Id)),
                "Selected projections on one former host did not complete the same multi-source history transition.");
        }
        var bodies = new Dictionary<McObjectId, BodyState>();
        foreach (var old in before.Bodies)
        {
            cancel(); var removed = old.Contents.Where(detached.Contains).ToHashSet(); if (removed.Count == 0) continue;
            var current = after.Bodies.SingleOrDefault(body => body.Entity == old.Entity && body.Id == old.Id);
            Check(current != null, "The former source host lost its unique retained body identity.");
            var wanted = old.Contents.Where(id => !removed.Contains(id)).ToArray();
            var last = Skip(old.Last, removed, old.Previous);
            var nativeByKey = old.Contents.ToDictionary(id => id.ToString(), StringComparer.Ordinal);
            var removedKeys = removed.Select(id => id.ToString()).ToHashSet(StringComparer.Ordinal);
            var nodes = new List<JsonElement>();
            foreach (var item in old.Nodes.EnumerateArray())
            {
                cancel(); string id = item.GetProperty("id").GetString()!;
                if (removedKeys.Contains(id)) continue;
                var value = JsonNode.Parse(item.GetRawText())!.AsObject();
                var native = nativeByKey[id];
                if (old.Previous.TryGetValue(native, out var predecessor) && removed.Contains(predecessor))
                {
                    var retained = Skip(predecessor, removed, old.Previous);
                    value["previous"] = retained.IsNull ? null : retained.ToString();
                }
                nodes.Add(JsonSerializer.SerializeToElement(value, Wire.Json));
            }
            var expected = Wire.Element(nodes);
            Check(wanted.ToHashSet().SetEquals(current!.Contents) && current.Last == last && ModelParameterSnapshot.Equivalent(expected, current.Nodes),
                "Multi-source view release changed body history beyond the exact selected views and their predecessor bypass.");
            bodies.Add(old.Id, new(wanted, last, expected));
        }
        var afterMembership = after.Bodies.SelectMany(body => body.Contents).ToHashSet();
        Check(!detached.Overlaps(afterMembership),
            "A released multi-source view still occupies a body history or acquired another host.");
        return new(detached, bodies);
    }
    internal static void ExpectedView(JsonObject expected, McObjectId id, Plan plan)
    {
        if (plan.Attached.TryGetValue(id, out var attached))
        {
            expected["host_solid"] = attached.Host; expected["previous"] = attached.Previous; return;
        }
        if (!plan.Detached.Contains(id)) return;
        expected["host_solid"] = null; expected["previous"] = null;
    }
}
