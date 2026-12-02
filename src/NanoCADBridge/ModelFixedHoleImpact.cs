using Multicad;
using Multicad.Mc3D;

namespace NanoCADBridge;

// Observe the stored input face of each Fixed hole, including historical
// supports that the host can no longer resolve to a same-part creator.
internal sealed class ModelFixedHoleImpact
{
    internal sealed record Support(string hole_feature_id, string? support_face_id, string? support_ref_key,
        string? support_creator_feature_id, string? creator_unavailable_reason, double[]? center,
        double[]? support_normal_wcs, string? position_unavailable_reason);
    private sealed record Unclassified(string feature_id, string reason);
    internal List<Support> Supports { get; } = new();
    private readonly List<Unclassified> unclassified = new();
    private readonly bool inventoryAvailable;

    internal ModelFixedHoleImpact(McObjectId body, HashSet<McObjectId>? members, Action cancel)
    {
        inventoryAvailable = members != null && !members.Contains(McObjectId.Null);
        if (members == null) return;
        var budget = new ModelInventoryBudget(cancel);
        foreach (var id in members)
        {
            cancel();
            if (id.IsNull) continue;
            try
            {
                if (id.GetObjectOfType<HoleFeature>() is not { } hole) continue;
                if (hole.ID != id || hole.HostSolidID != body)
                {
                    AddUnclassified(id, "hole_ownership_unverified");
                    continue;
                }
                using var placement = hole.GetPlacement();
                if (placement == null) { AddUnclassified(id, "placement_unavailable"); continue; }
                if (placement.DefType != IppDefinitionType.Fixed) continue;
                var support = Read(id, placement, body, members);
                budget.Add(support);
                Supports.Add(support);
            }
            catch (Exception e) when (ModelVariableImpact.MissingNativeRead(e))
            {
                AddUnclassified(id, "hole_or_placement_unavailable");
            }
        }
        void AddUnclassified(McObjectId id, string reason)
        {
            var item = new Unclassified(id.ToString(), reason);
            budget.Add(item);
            unclassified.Add(item);
        }
    }

    private static Support Read(McObjectId hole, IppDefinition placement, McObjectId body, HashSet<McObjectId> members)
    {
        var frame = ModelManufacturingHistory.FixedPlacement(placement);
        string? faceId = null, refKey = null, creatorId = null;
        string? problem = "target_face_unavailable";
        try
        {
            var face = placement.TargetPlaneId;
            if (!face.IsNull)
            {
                faceId = face.ToString();
                problem = "target_is_not_an_exact_same_part_face";
                if (face.IsFace && !face.IsInexactFEV && face.ParentId == body)
                {
                    // Exact stored identity, parent and the native FEV creator
                    // establish the link. A persistent key is extra evidence.
                    problem = "same_part_face_creator_unavailable";
                    var creator = Service.GetFeatureObjectIdForFEV(face);
                    if (creator != hole && !creator.IsNull && members.Contains(creator) &&
                        creator.GetObjectOfType<HistoryItem>() is { } item && item.ID == creator && item.HostSolidID == body)
                    {
                        creatorId = creator.ToString();
                        problem = null;
                    }
                    using var key = face.RefKey;
                    if (key != null && !key.IsNull && McObjectId.FromRefKey(body, key) == face) refKey = key.ToString();
                }
            }
        }
        catch (Exception e) when (ModelVariableImpact.MissingNativeRead(e)) { }
        return new(hole.ToString(), faceId, refKey, creatorId, problem, frame.Center, frame.Normal, frame.Unavailable);
    }

    internal object Describe(IReadOnlySet<string> direct, IEnumerable<string>? descendants, bool graphComplete)
    {
        var reached = descendants?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new
        {
            coverage = !inventoryAvailable ? "inventory_unavailable" :
                unclassified.Count > 0 || Supports.Any(s => s.support_creator_feature_id == null) ? "partial" : "complete",
            holes = Supports.Select(s => new
            {
                s.hole_feature_id,
                s.support_face_id,
                s.support_ref_key,
                s.support_creator_feature_id,
                s.creator_unavailable_reason,
                s.center,
                s.support_normal_wcs,
                s.position_unavailable_reason,
                parameter_path = direct.Contains(s.hole_feature_id) ? "direct_consumer" :
                    reached?.Contains(s.hole_feature_id) == true ? "downstream" :
                    graphComplete && s.support_creator_feature_id != null ? "no_observed_path" : "unknown"
            }),
            unclassified_features = unclassified
        };
    }
}
