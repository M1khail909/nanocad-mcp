using System.Diagnostics.CodeAnalysis;
using Multicad;
using Multicad.DatabaseServices;
using Multicad.Mc3D;
using NanoCAD.Contracts;

namespace NanoCADBridge;

// ArrayFeature.GetSourceItem and GetSourceItemFeature identify different objects.
// Preserve each pair in SDK order and verify the retained forming dependencies
// independently. A private program-feature ID need not occur in part contents.
internal static class ModelMirrorSources
{
    internal sealed record Item(int index, string object_id, string native_feature_id);
    internal sealed record Evidence(Item[] source_items, string[] retained_forming_dependencies);
    static string Key(McObjectId id) => id.ToString();
    static void Need([DoesNotReturnIf(false)] bool ok, string code, string message)
    { if (!ok) throw new DomainException(code, message); }

    internal static Evidence Capture(MirrorFeature mirror, Mc3dSolid body, McObjectId[] contents,
        McDocument owner, Action cancel, bool requireActive)
    {
        Need(mirror.HasSubFeatureItems && !mirror.HasWholeSolidsItems && !mirror.HasBlockReferenceItems && mirror.SourceItemsCount > 0,
            "OUT_OF_SCOPE", "This mirror operation supports retained same-part features. Whole solids and block sources require separate preservation checks.");
        var members = contents.ToHashSet();
        var rows = new List<Item>();
        var bytes = new ModelInventoryBudget(cancel);
        for (int index = 0; index < mirror.SourceItemsCount; index++)
        {
            cancel();
            var source = mirror.GetSourceItem(index);
            var feature = mirror.GetSourceItemFeature(index);
            var item = source.IsNull ? null : source.GetObjectOfType<HistoryItem>();
            Need(!source.IsNull && !feature.IsNull && source != mirror.ID && item != null && item.ID == source &&
                (source == body.ID || members.Contains(source) && item.HostSolidID == body.ID) &&
                item.DbEntity.Document?.ID == owner.ID && !item.IsBeyondEndOfPart,
                "DEPENDENCY_OWNERSHIP_MISMATCH", "The mirror source object must belong to the selected part and its owner document.");
            if (source != body.ID)
            {
                bool healthy = item.Status.ToString() == "Ok";
                Need(requireActive ? healthy && !item.IsSuppressed : healthy || ProjectedHistorySources.HealthySuppressed(item),
                    "DEPENDENCY_OWNERSHIP_MISMATCH", "The mirror source object must be healthy and active for this operation.");
            }
            var row = new Item(index, Key(source), Key(feature));
            bytes.Add(row);
            rows.Add(row);
        }

        var dependencies = mirror.GetDependsOn(false, false);
        Need(dependencies != null, "DEPENDENCY_INVENTORY_UNAVAILABLE", "The selected mirror's input dependencies are unavailable.");
        ModelInventoryBudget.Ids(dependencies, cancel);
        var originals = new List<string>();
        foreach (var id in dependencies)
        {
            cancel();
            if (requireActive) Need(!id.IsNull, "DEPENDENCY_INVENTORY_UNAVAILABLE", "A retained mirror dependency has no ID.");
            if (id.IsNull || id == body.ID || (!requireActive && !members.Contains(id)) ||
                id.GetObjectOfType<FeatureEntity>() is not { } source) continue;
            bool owned = members.Contains(id) && id != mirror.ID && source.ID == id &&
                source.HostSolidID == body.ID && source.DbEntity.Document?.ID == owner.ID;
            if (requireActive)
                Need(owned && source.Status.ToString() == "Ok" && !source.IsSuppressed && !source.IsBeyondEndOfPart,
                    "DATUM_CONSUMER_ADAPTER_REQUIRED", "A mirror forming dependency is inactive or outside the retained part.");
            if (owned) originals.Add(Key(id));
        }
        Need(originals.Count > 0, "DEPENDENCY_OWNERSHIP_MISMATCH", "The selected mirror needs retained forming dependencies in this part.");
        return new(rows.ToArray(), originals.OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray());
    }
}
