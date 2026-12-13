using Multicad;
using Multicad.DatabaseServices;
using Multicad.Mc3D;
using NanoCAD.Contracts;
using Db = Teigha.DatabaseServices;

namespace NanoCADBridge;

// 3DCore.h IMcLoftFeature indexes the base at zero and requires the
// section profiles to be in the same part. Removing the final use of
// a profile can return it to document construction on this host.
internal sealed class ModelLoftSectionEditor
{
    sealed record Release(ModelProfileConsumers410.Snapshot Consumers, ModelProfileLifecycleState340.Snapshot Design);
    readonly List<Release> _retired = new();
    readonly McObjectId[] _before;
    readonly McObjectId[] _after;
    readonly McObjectId _feature;
    readonly Mc3dSolid _body;
    readonly McDocument _owner;
    readonly Dictionary<McObjectId, McObjectId> _previous = new();
    readonly RetainedHistoryChecks.SectionEdit<McObjectId>[] _steps;
    internal HashSet<McObjectId> Detached { get; } = new();
    internal bool Retires(McObjectId id) => _retired.Any(r => r.Design.Profile.ID == id);
    static void Need([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool ok, string message)
    {
        if (!ok) throw new DomainException("PROFILE_OWNERSHIP_MISMATCH", message);
    }

    internal ModelLoftSectionEditor(LoftFeature feature, Mc3dSolid body, McObjectId[] contents, McObjectId[] requested,
        IEnumerable<ModelProfileConsumers410.Snapshot> consumers, DocumentState state, Db.Transaction tx, Action cancel)
    {
        _before = ModelProfileLoftNative446.Profiles(feature, cancel);
        _after = requested;
        _steps = RetainedHistoryChecks.PlanSections(_before, _after, cancel);
        _body = body;
        _feature = feature.ID;
        _owner = ModelProfileDiscovery348.OwnerDocument(body, state);
        foreach (var id in _before.Except(requested))
        {
            cancel();
            var prior = consumers.Single(c => c.ProfileId == id.ToString());
            var actual = prior.Consumers.SingleOrDefault(c => c.FeatureId == _feature.ToString());
            Need(actual != null && actual.Kind == "loft" && actual.BodyId == body.ID.ToString() &&
                actual.Profiles.SequenceEqual(_before.Select(p => p.ToString())),
                "The outgoing section lacks this exact ordered loft binding.");
            var profile = ModelProfileDiscovery348.Resolve(prior.ProfileId, _owner, cancel);
            var design = ModelProfileRebindProfiles414.Capture(profile, body, state, tx, cancel, _owner);
            Need(profile.HostSolidID == body.ID && design.Sketch.HostSolidID == body.ID &&
                contents.Contains(profile.ID) && contents.Contains(design.Sketch.ID) && prior.SketchId == design.Sketch.ID.ToString(),
                "The outgoing profile and sketch need exact ownership in this part.");
            _retired.Add(new(prior, design));
        }
        if (_retired.Count == 0) return;
        foreach (var id in contents)
        {
            cancel();
            if (id.GetObjectOfType<HistoryItem>() is { } item) _previous.Add(id, item.OrderObjBefore);
        }
    }

    internal void Apply(LoftFeature feature, Action cancel)
    {
        Need(feature.ID == _feature && ModelProfileLoftNative446.Profiles(feature, cancel).SequenceEqual(_before),
            "The loft section inventory changed before the edit.");
        if (_steps.Length == 0) return;
        feature.TryModify((uint)McDbObject.ObjChangesType.Geom);
        // Complete this native link change before the first UpdateAll.
        foreach (var step in _steps)
        {
            switch (step.Operation)
            {
                case RetainedHistoryChecks.SectionOperation.Remove:
                    Need(feature.GetSection(step.Index)?.ID == step.Profile && feature.RemoveSection(step.Index),
                        "The loft rejected removal of the selected section.");
                    break;
                case RetainedHistoryChecks.SectionOperation.Base:
                    feature.ProfileID = step.Profile;
                    break;
                case RetainedHistoryChecks.SectionOperation.Append:
                    Need(step.Index == feature.SectionsCount && feature.AddSection(step.Profile), "The loft rejected the added section.");
                    break;
                case RetainedHistoryChecks.SectionOperation.Replace:
                    Need(feature.SetSection(step.Index, step.Profile), "The loft rejected the replacement section.");
                    break;
            }
        }
        Need(ModelProfileLoftNative446.Profiles(feature, static () => { }).SequenceEqual(_after), "Native section order differs from the requested order.");
        foreach (var released in _retired)
        {
            var profile = released.Design.Profile;
            if (profile.Dependent3dFeatureID != _feature) continue;
            Need(released.Consumers.Backlink == _feature.ToString() && profile.ParentSketchID == released.Design.Sketch.ID &&
                profile.DbEntity.Document?.ID == _owner.ID, "The outgoing profile backlink or owner changed during the edit.");
            // Clear only the demonstrably stale reverse link. Never claim an
            // unrelated consumer as the owner of a shared profile.
            profile.TryModify((uint)McDbObject.ObjChangesType.Geom);
            profile.Dependent3dFeatureID = McObjectId.Null;
            Need(profile.Dependent3dFeatureID.IsNull, "The released section still reports the former loft as its owner.");
            profile.DbEntity.Update();
        }
    }

    internal void Verify(DocumentState state, Action cancel, bool repairOrder)
    {
        var feature = _feature.GetObjectOfType<LoftFeature>();
        Need(feature != null && feature.ID == _feature && feature.HostSolidID == _body.ID &&
            ModelProfileLoftNative446.Profiles(feature, cancel).SequenceEqual(_after),
            "The edited loft lost the requested order or actual part owner.");
        if (_retired.Count == 0) return;
        var contents = ModelInventoryBudget.History(_body, cancel).ToHashSet();
        var detached = new HashSet<McObjectId>();
        using (var tx = state.Document.Database.TransactionManager.StartTransaction())
        {
            foreach (var retired in _retired)
            {
                var profile = ModelProfileDiscovery348.Resolve(retired.Consumers.ProfileId, _owner, cancel);
                var observed = ModelProfileConsumers410.Capture(profile, _owner, cancel);
                ModelProfileConsumers410.RequireBody(observed, _body);
                ModelProfileRebindConsumers414.VerifyDelta(retired.Consumers, observed, _feature, false, cancel);
                var current = ModelProfileRebindProfiles414.Capture(profile, _body, state, tx, cancel, _owner);
                var before = ModelProfileRebindState349.ProfileDesign(retired.Design.Stored, true, cancel);
                var after = ModelProfileRebindState349.ProfileDesign(current.Stored, true, cancel);
                Need(ModelProfileRebindState349.Equivalent(before, after, cancel),
                    "The released sketch, profile, support, source or contour changed.");
                foreach (var id in retired.Design.ProjectionIds.Append(profile.ID).Append(current.Sketch.ID))
                {
                    if (contents.Contains(id)) continue;
                    var item = id.GetObjectOfType<HistoryItem>();
                    Need(observed.Consumers.Length == 0 && item != null && item.ID == id && item.HostSolidID.IsNull &&
                        item.DbEntity.Document?.ID == _owner.ID, "A released section left the part without verifiable document ownership.");
                    detached.Add(id);
                }
            }
        }
        if (!repairOrder) Need(Detached.SetEquals(detached), "The released section changed owner during native closure.");
        Detached.UnionWith(detached);
        if (Detached.Count == 0) return;
        bool changed = false;
        foreach (var pair in _previous)
        {
            cancel();
            if (!contents.Contains(pair.Key) || !Detached.Contains(pair.Value)) continue;
            var item = pair.Key.GetObjectOfType<HistoryItem>();
            var target = pair.Value;
            var visited = new HashSet<McObjectId>();
            while (Detached.Contains(target))
            {
                Need(visited.Add(target) && _previous.ContainsKey(target), "The released section had an ambiguous predecessor chain.");
                target = _previous[target];
            }
            Need(item != null && item.ID == pair.Key && item.HostSolidID == _body.ID,
                "The retained successor of a released section changed identity.");
            if (item.OrderObjBefore == target) continue;
            // Removing an acquired section can clear the explicit predecessor
            // of its loft. OrderObjBefore returns null when the native order
            // assignment was cleared, even with an intact forming sequence.
            // Recreate only that exact edge, with both endpoints still local
            // and the surviving profile still feeding this same loft.
            var predecessor = target.IsNull ? null : target.GetObjectOfType<HistoryItem>();
            var current = item.OrderObjBefore;
            bool clearedLoftOrder = current.IsNull && item.ID == _feature &&
                predecessor is PlanarSketch && _after.Any(id => id.GetObjectOfType<SketchProfile>() is { } section &&
                    section.ID == id && section.ParentSketchID == target && section.HostSolidID == _body.ID &&
                    section.DbEntity.Document?.ID == _owner.ID && contents.Contains(section.ID));
            Need(repairOrder && (current == pair.Value || clearedLoftOrder) && contents.Contains(target) &&
                predecessor != null && predecessor.ID == target && predecessor.HostSolidID == _body.ID &&
                predecessor.DbEntity.Document?.ID == _owner.ID && item.DbEntity.Document?.ID == _owner.ID &&
                !item.IsBeyondEndOfPart && !predecessor.IsBeyondEndOfPart &&
                item.SetOrderObjBefore(target, true) && item.OrderObjBefore == current &&
                item.SetOrderObjBefore(target, false) && item.OrderObjBefore == target,
                "The native successor could not retain the closest surviving predecessor.");
            item.DbEntity.Update();
            changed = true;
        }
        if (changed)
        {
            McObjectManager.UpdateAll();
            Need(_body.RebuildPart(), "The loft could not rebuild after releasing the former section predecessor.");
            McObjectManager.UpdateAll();
            Verify(state, cancel, false);
        }
    }
}
