using Multicad;
using Multicad.DatabaseServices;
using Multicad.Mc3D;
using NanoCAD.Contracts;
using System.Text.Json;
using Db = Teigha.DatabaseServices;
using Review = NanoCAD.Contracts.ModelChangeReview;

namespace NanoCADBridge;

// Per-request observations only. HistoryItem.GetDependent and GetAllDependent
// are separate SDK inventories. The recursive list supplies no ordering.
internal sealed class ModelChangeReviewReader
{
    private static readonly StringComparer Id = StringComparer.OrdinalIgnoreCase;
    private readonly McObjectId body;
    private readonly HashSet<McObjectId> contents;
    private readonly Action check;
    private readonly ModelInventoryBudget budget;
    private readonly List<Review.Gap> gaps = new();
    private readonly List<Review.Link> links = new();
    private readonly Dictionary<string, (string? Sketch, string? Backlink)> profiles = new(Id);
    private readonly Dictionary<string, HashSet<string>> uses = new(Id);
    private readonly Dictionary<string, PlanarSketch> sketches = new(Id);
    private readonly Dictionary<string, string> supportCreators = new(Id);
    private readonly Dictionary<string, (bool Suppressed, bool PastEnd, string Status)> health = new(Id);
    private readonly ModelFixedHoleImpact holes;
    private bool profilesComplete = true;
    private string[]? direct;
    private string[]? all;
    private Review.Trace? trace;

    internal ModelChangeReviewReader(Mc3dSolid solid, IEnumerable<McObjectId> members, Action cancel)
    {
        body = solid.ID;
        check = cancel;
        budget = new(cancel);
        contents = members.ToHashSet();
        holes = new(body, contents, check);
        foreach (var hole in holes.Supports)
        {
            check();
            if (hole.support_creator_feature_id is { } creator)
                Add(creator, hole.hole_feature_id, "fixed_hole_support_creator");
            else Gap(hole.hole_feature_id, "fixed_hole_support", hole.creator_unavailable_reason ?? "unresolved_creator");
        }
    }

    private static bool Missing(Exception error) => error is not (OperationCanceledException or OutOfMemoryException or AccessViolationException) &&
        (error is not DomainException domain || domain.Error.code is not ("RESPONSE_LIMIT_EXCEEDED" or "RESPONSE_TOO_LARGE" or "CANCELLED" or "TIMEOUT" or "STALE_DOCUMENT" or "DOCUMENT_CONTEXT_MISMATCH"));
    private static string Reason(Exception e) => e is DomainException d ? d.Error.code : e.GetType().Name;
    private static string? Key(McObjectId id) => id.IsNull ? null : id.ToString();
    private void Gap(string? key, string inventory, string reason)
    {
        var row = new Review.Gap(key, inventory, reason);
        budget.Add(row);
        gaps.Add(row);
    }

    private void Add(string source, string consumer, string evidence)
    {
        var row = new Review.Link(source, consumer, evidence);
        budget.Add(row);
        links.Add(row);
    }

    internal List<McObjectId> ReadConsumers(HistoryItem item)
    {
        List<McObjectId>? Read(string inventory, Func<IEnumerable<McObjectId>?> read)
        {
            check();
            try
            {
                var result = read()?.ToList();
                if (result == null) Gap(item.ID.ToString(), inventory, "unavailable");
                else
                {
                    if (result.Any(id => id.IsNull)) Gap(item.ID.ToString(), inventory, "null_identity");
                    result.RemoveAll(id => id.IsNull || id == body);
                    ModelInventoryBudget.Ids(result, check);
                }
                return result;
            }
            catch (Exception e) when (Missing(e)) { Gap(item.ID.ToString(), inventory, Reason(e)); return null; }
        }
        direct = Read("get_dependent", () => item.GetDependent())?.Select(id => id.ToString()).ToArray();
        var recursive = Read("get_all_dependent", () => item.GetAllDependent(false));
        all = recursive?.Select(id => id.ToString()).ToArray();
        return recursive ?? [];
    }

    internal void Observe(McObjectId id, HistoryItem item, string[] dependencies, string? problem)
    {
        string key = id.ToString();
        if (problem != null) Gap(key, "get_depends_on", problem);
        if (item.ID != id || item.HostSolidID != body)
        {
            profilesComplete = false;
            Gap(key, "part_history", "item_owner_unverified");
            return;
        }
        health.Add(key, (item.IsSuppressed, item.IsBeyondEndOfPart, item.Status.ToString()));
        foreach (var input in dependencies) Add(input, key, "get_depends_on");
        void Use(HistoryItem feature, McObjectId profile)
        {
            if (profile.IsNull || feature.ID != id || feature.HostSolidID != body)
            {
                profilesComplete = false;
                Gap(key, "profile_binding", "identity_unavailable");
                return;
            }
            string source = profile.ToString();
            if (!uses.TryGetValue(source, out var consumers)) uses[source] = consumers = new(Id);
            if (consumers.Add(key)) Add(source, key, "forming_feature_profile");
        }
        try
        {
            if (id.GetObjectOfType<SketchProfile>() is { } profile && profile.ID == id && profile.HostSolidID == body)
            {
                var sketchId = Key(profile.ParentSketchID);
                profiles.Add(key, (sketchId, Key(profile.Dependent3dFeatureID)));
                if (sketchId == null) Gap(key, "parent_sketch", "identity_unavailable");
                else Add(sketchId, key, "profile_parent_sketch");
            }
            if (id.GetObjectOfType<LoftFeature>() is { } loft)
                foreach (var section in ModelProfileLoftNative446.InventoryProfiles(loft, check)) Use(loft, section);
            else if (id.GetObjectOfType<ExtrudeAlongPathFeature>() is { } sweep) Use(sweep, sweep.ProfileID);
            else if (id.GetObjectOfType<RevolveFeature>() is { } revolution) Use(revolution, revolution.ProfileID);
            else if (id.GetObjectOfType<ExtrudeFeature>() is { } extrusion) Use(extrusion, extrusion.ProfileID);
        }
        catch (Exception error) when (Missing(error)) { profilesComplete = false; Gap(key, "profile_bindings", Reason(error)); }
        try
        {
            if (id.GetObjectOfType<PlanarSketch>() is not { } sketch || sketch.ID != id || sketch.HostSolidID != body) return;
            sketches.Add(key, sketch);
            var target = sketch.PlanarEntityID;
            if (target.IsNull) return;
            Add(target.ToString(), key, "sketch_planar_entity");
            if (!target.IsFace) return;
            if (target.IsInexactFEV || target.ParentId != body) { Gap(key, "support_creator", "not_exact_local_face"); return; }
            var creator = Service.GetFeatureObjectIdForFEV(target);
            if (creator.IsNull || creator == id || !contents.Contains(creator) ||
                creator.GetObjectOfType<HistoryItem>() is not { } owner || owner.ID != creator || owner.HostSolidID != body)
            { Gap(key, "support_creator", "no_verified_same_part_creator"); return; }
            supportCreators.Add(key, creator.ToString());
            Add(creator.ToString(), key, "sketch_support_face_creator");
        }
        catch (Exception error) when (Missing(error)) { Gap(key, "sketch_support", Reason(error)); }
    }

    internal Review.Trace Trace(string selected, IEnumerable<ModelConcentricHole.CreatorLink> placements)
    {
        foreach (var p in placements) Add(p.creator_id, p.hole_id, "concentric_hole_edge_creator");
        return trace = Review.Analyze(selected, contents.Where(id => !id.IsNull).Select(id => id.ToString()), links, direct, all, check);
    }

    private object Sketch(string key, PlanarSketch sketch, string role, HistoryIssueDiagnosis.Support? support)
    {
        SketchMobilityReport? mobility = null;
        string? source = null;
        int? elementCount = null, projectionCount = null, curveCount = null, pointCount = null, count = null;
        bool complete = false;
        var dimensional = new List<object>();
        var kinds = new SortedDictionary<string, int>(StringComparer.Ordinal);
        if (support == null || support.state == "unavailable") Gap(key, "support_geometry", "unverified");
        try
        {
            if (sketch.IsInEditMode) Gap(key, "sketch_constraints", "active_editor_scope_excluded");
            else
            {
                using var manager = NativeSketchMembers385.Manager(sketch);
                var inventory = NativeSketchInventory.Read(manager, sketch, check);
                source = inventory.Source;
                count = inventory.Ids.Count;
                complete = inventory.Complete;
                if (!complete) Gap(key, "sketch_constraints", inventory.Reason ?? "partial_inventory");
                foreach (var id in inventory.Ids)
                {
                    check();
                    using var info = manager.GetConstraintInfo(id);
                    if (info == null) { complete = false; Gap(key, "constraint_metadata", id.ToString()); continue; }
                    string kind = info.Type.ToString();
                    kinds[kind] = kinds.GetValueOrDefault(kind) + 1;
                    if (info.IsDimensional)
                        dimensional.Add(new { constraint_id = id.ToString(), variable_id = Key(info.VarId), dimension_id = Key(info.DimId) });
                }
                mobility = NativeSketchMobilityReader.Read(sketch, manager, inventory with { Complete = complete }, null, null, check,
                    (elements, projected, curves, points) => (elementCount, projectionCount, curveCount, pointCount) = (elements, projected, curves, points));
            }
        }
        catch (Exception e) when (Missing(e))
        {
            if (count != kinds.Values.Sum()) complete = false;
            Gap(key, complete ? "sketch_mobility" : "sketch_constraints", Reason(e));
        }
        var summary = Review.Summarize(complete, mobility);
        if (summary.Freedom == null && complete) Gap(key, "freedom", "equations_not_fully_resolved");
        return new
        {
            sketch_id = key,
            role,
            support_id = support?.id,
            support_kind = support?.kind,
            support_state = support?.state ?? "unavailable",
            support_creator_id = supportCreators.GetValueOrDefault(key),
            element_count = elementCount,
            projection_count = projectionCount,
            curve_or_segment_count = curveCount,
            construction_point_count = pointCount,
            constraint_inventory = source,
            constraints_complete = complete,
            observed_constraint_count = count,
            observed_constraint_types = kinds,
            dimension_bindings = dimensional,
            mobility_state = summary.State,
            remaining_dof = summary.Freedom,
            component_count = summary.Components,
            unresolved_equations = summary.Reasons,
            relation_findings = summary.Findings
        };
    }

    internal object Describe(Dictionary<string, HistoryIssueDiagnosis.Support> supports, Dictionary<string, string> failures,
        Arguments args, DocumentState state, Db.Transaction tx, string instance, CancellationToken cancellation)
    {
        var path = trace ?? throw new InvalidOperationException("Review tracing requires a selected history item.");
        var inputs = path.input_only_ids.ToHashSet(Id);
        var included = path.direct_ids.Concat(path.transitive_ids).Concat(path.distance_unknown_ids)
            .Concat(inputs).Append(path.start_id).ToHashSet(Id);
        var sketchRows = new List<object>();
        var profileRows = new List<Review.Profile>();
        foreach (string key in included.OrderBy(x => x, Id))
        {
            check();
            if (failures.ContainsKey(key)) Gap(key, "native_reference", "see_history_node_detail");
            if (sketches.TryGetValue(key, out var sketch))
            {
                string role = Id.Equals(key, path.start_id) ? "selected" : inputs.Contains(key) ? "input_only" : "downstream";
                var row = Sketch(key, sketch, role, supports.GetValueOrDefault(key));
                budget.Add(row); sketchRows.Add(row);
            }
            if (profiles.TryGetValue(key, out var profile))
            {
                var row = Review.ProfileUse(key, profile.Sketch, profile.Backlink, uses.GetValueOrDefault(key) ?? [], profilesComplete);
                budget.Add(row); profileRows.Add(row);
            }
        }
        var layout = args.ReviewLayoutHandle;
        JsonElement? drawing = null;
        if (layout != null)
        {
            check();
            try
            {
                var request = args with { Handles = [layout], DrawingViewSourceBody = args.Handles!.Single() };
                var result = Wire.Element(DrawingViewsReader.Read(request, state, tx, instance, cancellation));
                drawing = result.GetProperty("body_dependencies");
                if (!drawing.Value.GetProperty("complete").GetBoolean()) Gap(null, "paper_layout", "unclassified_views_or_dimensions");
            }
            catch (Exception e) when (Missing(e)) { Gap(null, "paper_layout", Reason(e)); }
        }
        var scoped = health.Where(pair => included.Contains(pair.Key)).ToArray();
        return new
        {
            impact = path,
            profiles = profileRows,
            shared_profile_ids = profileRows.Where(p => p.observed_shared).Select(p => p.profile_id).ToArray(),
            profile_inventory_complete = profilesComplete,
            sketches = sketchRows,
            suppressed_ids = scoped.Where(p => p.Value.Suppressed).Select(p => p.Key).ToArray(),
            beyond_end_ids = scoped.Where(p => p.Value.PastEnd).Select(p => p.Key).ToArray(),
            status_attention = scoped.Where(p => p.Value.Status != "Ok").Select(p => new { id = p.Key, status = p.Value.Status }).ToArray(),
            fixed_hole_supports = holes.Supports.Where(s => included.Contains(s.hole_feature_id)).ToArray(),
            review_layout_handle = layout,
            drawing_state = layout == null ? "not_requested" : drawing == null ? "unavailable" :
                drawing.Value.GetProperty("complete").GetBoolean() ? "selected_layout_observed" : "selected_layout_partial",
            drawing,
            gaps,
            scope = "Current part contents. Direct links use stored dependencies, native direct consumers and typed references. Path length counts observed links only. External IDs are leaves. Different inventories and shared profiles merit inspection and do not prove corruption. Profile uses cover local extrusion, revolution, sweep and loft. Mobility uses observed geometry and equations without solving. Remaining freedom can be intentional. Drawing links use direct body sources and stored anchors on one requested paper layout. No regeneration, feature visibility or edit safety is inferred."
        };
    }
}
