using Multicad;
using Multicad.Mc3D;
using NanoCAD.Contracts;

namespace NanoCADBridge;

// Default part history omits consumed bodies (3DCore.h, getPartContents).
// Trace a real projection to its input body and retain its Boolean chain.
internal static class ModelBooleanConsumers
{
    internal sealed record Link(McObjectId Feature, McObjectId Result, McObjectId Operand, Link? Parent);
    internal sealed record Binding(Mc3dSolid Body, McObjectId[] Contents, Link Path);
    internal sealed record Snapshot(McObjectId Result, McObjectId Feature, BoolOperType Mode, McObjectId[] Inputs,
        McObjectId[] Terminals, HashSet<McObjectId>[] Histories);

    private static void Need([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool ok, string message)
    {
        if (!ok) throw new DomainException("MODEL_DEPENDENCY_CHANGED", message);
    }

    internal static IEnumerable<Binding> Find(Mc3dSolid result, IEnumerable<McObjectId> contents,
        McObjectId source, Action cancel)
    {
        var pending = new Stack<(Mc3dSolid Result, IEnumerable<McObjectId> Contents, Link? Path)>();
        pending.Push((result, contents, null));
        var visited = new HashSet<McObjectId> { result.ID };
        while (pending.TryPop(out var next))
        {
            foreach (var id in next.Contents)
            {
                cancel();
                var feature = id.GetObjectOfType<BooleanFeature>();
                if (feature == null || feature.IsSuppressed) continue;
                var tools = feature.GetOtherItems();
                if (tools == null) continue;
                foreach (var input in tools.Prepend(feature.FirstItem))
                {
                    cancel();
                    var body = input.GetObjectOfType<Mc3dSolid>();
                    if (body == null || !visited.Add(input)) continue;
                    var items = ModelInventoryBudget.History(body, cancel).ToArray();
                    var path = new Link(id, next.Result.ID, input, next.Path);
                    if (items.Contains(source)) yield return new(body, items, path);
                    pending.Push((body, items, path));
                }
            }
        }
    }

    internal static Snapshot[] Observe(Link path, Action cancel)
    {
        var result = new List<Snapshot>();
        for (Link? link = path; link != null; link = link.Parent)
        {
            cancel();
            var host = link.Result.GetObjectOfType<Mc3dSolid>();
            var feature = link.Feature.GetObjectOfType<BooleanFeature>();
            Need(host != null && host.ID == link.Result && host.Status.ToString() == "Ok" && !host.IsSuppressed &&
                (link.Parent == null ? host.HostBooleanFeatureID.IsNull : host.HostBooleanFeatureID == link.Parent.Feature) &&
                ModelInventoryBudget.History(host, cancel).Contains(link.Feature) &&
                feature != null && feature.ID == link.Feature && feature.HostSolidID == host.ID &&
                feature.Status.ToString() == "Ok" && !feature.IsSuppressed && !feature.IsBeyondEndOfPart,
                "The Boolean result lacks its exact active native feature.");
            var tools = feature.GetOtherItems();
            Need(tools != null, "The current Boolean tool inventory is unavailable.");
            var operands = tools.Prepend(feature.FirstItem).ToArray();
            Need(link.Operand != link.Result && operands.Contains(link.Operand) && operands.Distinct().Count() == operands.Length,
                "The projected operand is absent or ambiguous in the Boolean feature.");
            var histories = new List<HashSet<McObjectId>>();
            var terminals = new List<McObjectId>();
            foreach (var input in operands)
            {
                cancel();
                var body = input.GetObjectOfType<Mc3dSolid>();
                // The first body can own the result feature itself. Only a
                // separate operand points back to this feature as its host.
                Need(body != null && body.ID == input && (input == host.ID
                    ? input == feature.FirstItem && body.HostBooleanFeatureID == host.HostBooleanFeatureID
                    : body.HostBooleanFeatureID == feature.ID) &&
                    body.Status.ToString() == "Ok" && !body.IsSuppressed,
                    "A Boolean input no longer belongs to its original active feature.");
                var history = ModelInventoryBudget.History(body, cancel).ToHashSet();
                Need(history.Contains(body.LastPartItemID), "A Boolean input lost its terminal construction item.");
                histories.Add(history);
                terminals.Add(body.LastPartItemID);
            }
            result.Add(new(host.ID, feature.ID, feature.Operation, operands, terminals.ToArray(), histories.ToArray()));
        }
        return result.ToArray();
    }

    internal static void Verify(Snapshot[] prior, Snapshot[] current)
    {
        Need(prior.Length == current.Length && prior.Zip(current).All(pair =>
            pair.First.Result == pair.Second.Result && pair.First.Feature == pair.Second.Feature &&
            pair.First.Mode == pair.Second.Mode && pair.First.Inputs.SequenceEqual(pair.Second.Inputs) &&
            pair.First.Terminals.SequenceEqual(pair.Second.Terminals) &&
            pair.First.Histories.Zip(pair.Second.Histories).All(items => items.First.SetEquals(items.Second))),
            "A source edit changed the retained Boolean operation, operand identities or original history.");
    }
}
