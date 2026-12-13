using Multicad;
using Multicad.Mc3D;
using NanoCAD.Contracts;

namespace NanoCADBridge;

internal sealed class ModelVariableImpact
{
    internal sealed record Links(List<McObjectId>? Variables, List<McObjectId>? Objects);
    internal Dictionary<McObjectId, Links> Reached { get; } = new();
    internal object Result { get; }

    internal ModelVariableImpact(string variableId, IEnumerable<McObjectId> inventory, Mc3dSolid body,
        Func<McObjectId, List<McObjectId>?> variables, Func<McObjectId, List<McObjectId>?> objects,
        Func<McObjectId, List<McObjectId>?> constraints, Action cancel)
    {
        var known = inventory.ToHashSet();
        var start = new McObjectId(Guid.Parse(variableId));
        if (!known.Contains(start))
            throw new DomainException("OBJECT_NOT_FOUND", "The selected variable is absent from the body's current MCS network.");

        string? historyProblem = null;
        List<McObjectId>? members = null;
        try
        {
            members = ModelInventoryBudget.History(body, cancel);
            if (members.Any(m => m.IsNull)) historyProblem = "DEPENDENCY_INVENTORY_UNAVAILABLE";
        }
        catch (DomainException e) when (e.Error.code == "HISTORY_UNAVAILABLE") { historyProblem = e.Error.code; }
        catch (Exception e) when (MissingNativeRead(e)) { historyProblem = "HISTORY_UNAVAILABLE"; }
        var part = members?.ToHashSet();
        var seeds = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var outside = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var gaps = new List<object>();
        var queue = new Queue<McObjectId>();
        var visited = new HashSet<McObjectId> { start };
        queue.Enqueue(start);
        while (queue.TryDequeue(out var id))
        {
            cancel();
            List<McObjectId>? Read(Func<McObjectId, List<McObjectId>?> getter)
            {
                try { return getter(id); }
                catch (Exception e) when (MissingNativeRead(e)) { return null; }
            }
            var links = new Links(Read(variables), Read(objects));
            Reached.Add(id, links);
            if (links.Variables == null || links.Variables.Any(child => child.IsNull || !known.Contains(child)))
                gaps.Add(new { variable_id = id.ToString(), inventory = "downstream_variables" });
            if (links.Objects == null || links.Objects.Any(child => child.IsNull))
                gaps.Add(new { variable_id = id.ToString(), inventory = "downstream_objects" });
            foreach (var child in links.Variables ?? [])
            {
                cancel();
                if (!child.IsNull && known.Contains(child) && visited.Add(child)) queue.Enqueue(child);
            }
            foreach (var child in links.Objects ?? [])
            {
                cancel();
                if (!child.IsNull) (part?.Contains(child) == true ? seeds : outside).Add(child.ToString());
            }
        }

        var fixedHoles = new ModelFixedHoleImpact(body.ID, part, cancel);
        IEnumerable<string>? descendants = historyProblem == null ? Array.Empty<string>() : null;
        if (historyProblem == null && seeds.Count > 0)
        {
            try
            {
                var history = new ModelHistoryFocus(members!, body.ID.ToString(), variableId, true, cancel, seeds, fixedHoles.Supports);
                descendants = history.DownstreamIds;
                outside.UnionWith(history.ExternalDownstreamIds);
            }
            catch (DomainException e) when (e.Error.code is "DEPENDENCY_INVENTORY_UNAVAILABLE" or "DEPENDENCY_OWNERSHIP_MISMATCH" or "HISTORY_UNAVAILABLE")
            {
                historyProblem = e.Error.code;
                descendants = null;
            }
            catch (Exception e) when (MissingNativeRead(e))
            {
                historyProblem = "HISTORY_UNAVAILABLE";
                descendants = null;
            }
        }
        var driverNodes = new List<ModelChangeReview.DriverNode>();
        var bytes = new ModelInventoryBudget(cancel);
        foreach (var (id, links) in Reached)
        {
            cancel();
            static string[]? Ids(List<McObjectId>? values) =>
                values?.Where(value => !value.IsNull).Select(value => value.ToString()).ToArray();
            List<McObjectId>? related;
            try { related = constraints(id); }
            catch (Exception e) when (MissingNativeRead(e)) { related = null; }
            var item = new ModelChangeReview.DriverNode(id.ToString(), Ids(links.Variables), Ids(links.Objects),
                related?.Any(x => x.IsNull) == true ? null : Ids(related));
            bytes.Add(item);
            driverNodes.Add(item);
        }
        var review = ModelChangeReview.DriverImpact(variableId, driverNodes, descendants?.Count(), gaps.Count == 0, cancel);
        bytes.Add(review);
        Result = new
        {
            variable_id = variableId,
            driver_review = review,
            part_mc_id = body.ID.ToString(),
            variable_consumer_feature_ids = seeds,
            downstream_history_ids = descendants,
            other_consumer_ids = outside,
            unavailable_inventories = gaps,
            history_unavailable_reason = historyProblem,
            fixed_hole_supports = fixedHoles.Describe(seeds, descendants, historyProblem == null && gaps.Count == 0)
        };
    }

    internal static bool MissingNativeRead(Exception e) => e is NotSupportedException or NotImplementedException
        or System.Runtime.InteropServices.COMException or Teigha.Runtime.Exception;
}
