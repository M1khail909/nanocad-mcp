namespace NanoCAD.Contracts;

// A path describes the currently observed dependency graph. It never predicts
// which features will move, or whether a rebuild or a particular edit will succeed.
public static class ModelChangeReview
{
    static readonly StringComparer Id = StringComparer.OrdinalIgnoreCase;
    public sealed record Link(string source_id, string consumer_id, string evidence);
    public sealed record Gap(string? object_id, string inventory, string reason);
    public sealed record Path(string id, string previous_id, int links);
    public sealed record Trace(string start_id, string[] direct_ids, string[] transitive_ids, string[] distance_unknown_ids,
        string[] input_only_ids, string[] external_input_ids, string[] external_consumer_ids,
        Path[] shortest_observed_paths, Link[] links, string[] direct_native_only_ids, string[] direct_forward_only_ids,
        string[] recursive_inventory_only_ids, string[] absent_from_recursive_inventory_ids, bool returns_to_selection);
    public sealed record Profile(string profile_id, string? sketch_id, string? stored_consumer_id, string[] consumer_ids,
        bool observed_shared, string backlink_state);
    public sealed record Mobility(string State, int? Freedom, int? Components, string[]? Reasons, SketchMobilityExistingIssue[]? Findings);
    public static Mobility Summarize(bool complete, SketchMobilityReport? report)
    {
        if (!complete || report == null) return new("unavailable", null, null, null, null);
        var reasons = report.components.SelectMany(component => component.reasons).Distinct().ToArray();
        var findings = report.components.SelectMany(component => component.existing_issues).ToArray();
        string state = report.state != "regular" ? report.state : report.remaining_dof switch
        {
            0 => "no_remaining_freedom_in_equations",
            > 0 => "remaining_freedom_in_equations",
            _ => "unknown"
        };
        return new(state, report.remaining_dof, report.components.Length, reasons, findings);
    }
    public sealed record DriverNode(string id, string[]? variables, string[]? objects, string[]? constraints);
    public sealed record Driver(string[] root_reported_variable_ids, string[] indirect_variable_ids, string[] root_reported_object_ids,
        string[] indirect_object_ids, int observed_variable_count, int observed_object_count, int? downstream_history_count,
        int observed_constraint_count, string[] multiple_consumer_variable_ids, string[] self_reference_ids,
        bool returns_to_driver, bool available_inventories, string[] unavailable_constraint_inventories,
        object[] constraint_bindings, string scope);

    static string[] Sorted(IEnumerable<string> ids) => ids.Distinct(Id).OrderBy(x => x, Id).ToArray();

    public static Trace Analyze(string selected, IEnumerable<string> members, IEnumerable<Link> observed,
        string[]? nativeDirect, string[]? nativeAll, Action check)
    {
        var local = members.ToHashSet(Id);
        if (!local.Contains(selected)) throw new DomainException("OBJECT_NOT_FOUND", "The selected history item is outside the part.");
        var links = observed.Distinct().ToList();
        var forward = links.Where(e => Id.Equals(e.source_id, selected)).Select(e => e.consumer_id).ToHashSet(Id);
        var native = (nativeDirect ?? []).ToHashSet(Id);
        var recursive = (nativeAll ?? []).ToHashSet(Id);
        links.AddRange(native.Select(id => new Link(selected, id, "get_dependent")));
        var inputs = links.ToLookup(e => e.consumer_id, Id);
        var outputs = links.ToLookup(e => e.source_id, Id);
        var paths = new Dictionary<string, Path>(Id);
        var queue = new Queue<string>();
        var outside = recursive.Where(id => !local.Contains(id)).ToHashSet(Id);
        bool returns = false;
        queue.Enqueue(selected);
        void Visit(bool knownDistance, HashSet<string> reached)
        {
            while (queue.TryDequeue(out var current))
            {
                check();
                foreach (var edge in outputs[current])
                {
                    string child = edge.consumer_id;
                    if (!local.Contains(child)) { outside.Add(child); continue; }
                    if (Id.Equals(child, selected)) returns = true;
                    if (!reached.Add(child)) continue;
                    if (knownDistance)
                        paths.Add(child, new(child, current, (paths.TryGetValue(current, out var prior) ? prior.links : 0) + 1));
                    queue.Enqueue(child);
                }
            }
        }
        var affected = new HashSet<string>(Id) { selected };
        Visit(true, affected);
        // GetAllDependent is unordered. A node reachable solely through this
        // list and its subsequent children have no inferred number of steps.
        var recursiveOnly = Sorted(recursive.Where(id => local.Contains(id) && !affected.Contains(id)));
        foreach (string id in recursiveOnly) { affected.Add(id); queue.Enqueue(id); }
        Visit(false, affected);
        var included = new HashSet<string>(affected, Id);
        var external = new HashSet<string>(Id);
        foreach (var id in affected) queue.Enqueue(id);
        while (queue.TryDequeue(out var current))
        {
            check();
            foreach (var edge in inputs[current])
            {
                if (!local.Contains(edge.source_id)) external.Add(edge.source_id);
                else if (included.Add(edge.source_id)) queue.Enqueue(edge.source_id);
            }
        }
        var ordered = paths.Values.OrderBy(p => p.links).ThenBy(p => p.id, Id).ToArray();
        return new(selected, Sorted(ordered.Where(p => p.links == 1).Select(p => p.id)),
            Sorted(ordered.Where(p => p.links > 1).Select(p => p.id)),
            Sorted(affected.Where(id => !Id.Equals(id, selected) && !paths.ContainsKey(id))),
            Sorted(included.Except(affected, Id)), Sorted(external), Sorted(outside), ordered,
            links.Where(e => included.Contains(e.consumer_id) || affected.Contains(e.source_id) && !local.Contains(e.consumer_id))
                .OrderBy(e => e.source_id, Id).ThenBy(e => e.consumer_id, Id).ThenBy(e => e.evidence, Id).ToArray(),
            Sorted(native.Except(forward, Id).Where(local.Contains)),
            nativeDirect == null ? [] : Sorted(forward.Except(native, Id).Where(local.Contains)),
            recursiveOnly, nativeAll == null ? [] : Sorted(paths.Keys.Except(recursive, Id)), returns);
    }

    public static Profile ProfileUse(string profileId, string? sketchId, string? storedConsumer, IEnumerable<string> consumers,
        bool forwardInventoryComplete)
    {
        string[] actual = Sorted(consumers);
        return new(profileId, sketchId, storedConsumer, actual, actual.Length > 1, storedConsumer == null
            ? "not_stored" : actual.Contains(storedConsumer, Id) ? "matches_observed_use"
            : forwardInventoryComplete ? "outside_observed_uses" : "unverified");
    }

    public static Driver DriverImpact(string selected, IReadOnlyCollection<DriverNode> nodes,
        int? downstreamCount, bool inventoriesAvailable, Action check)
    {
        var root = nodes.Single(n => Id.Equals(n.id, selected));
        var objects = new HashSet<string>(Id);
        var variables = new HashSet<string>(Id);
        var constraints = new HashSet<string>(Id);
        var multiple = new List<string>();
        var self = new List<string>();
        var bindings = new List<object>();
        var missing = new List<string>();
        bool returns = false;
        foreach (var node in nodes)
        {
            check();
            variables.Add(node.id);
            objects.UnionWith(node.objects ?? []);
            if (node.variables == null || node.objects == null) inventoriesAvailable = false;
            if (node.constraints == null) missing.Add(node.id);
            else foreach (var constraint in node.constraints.Distinct(Id))
            {
                constraints.Add(constraint);
                bindings.Add(new { variable_id = node.id, constraint_id = constraint });
            }
            if ((node.variables ?? []).Contains(node.id, Id)) self.Add(node.id);
            if ((node.variables ?? []).Contains(selected, Id)) returns = true;
            if ((node.variables ?? []).Concat(node.objects ?? []).Concat(node.constraints ?? []).Distinct(Id).Skip(1).Any())
                multiple.Add(node.id);
        }
        return new(Sorted(root.variables ?? []), root.variables == null ? [] : Sorted(variables.Except(root.variables, Id).Where(id => !Id.Equals(selected, id))),
            Sorted(root.objects ?? []), root.objects == null ? [] : Sorted(objects.Except(root.objects, Id)),
            variables.Count, objects.Count, downstreamCount, constraints.Count, Sorted(multiple), Sorted(self), returns,
            inventoriesAvailable && missing.Count == 0 && downstreamCount.HasValue, Sorted(missing), bindings.ToArray(),
            "MCS inventories. Indirect IDs appear only through another reached variable. Object counts include external IDs. History count excludes seed features. Constraint IDs are reported dependencies, without inferred sketch ownership or evaluation.");
    }
}
