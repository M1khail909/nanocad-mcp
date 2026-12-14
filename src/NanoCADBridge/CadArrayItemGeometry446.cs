using System.Security.Cryptography;
using NanoCAD.Contracts;
using Teigha.DatabaseServices;
using Teigha.Geometry;

namespace NanoCADBridge;

// Optional current action-body item/anonymous-block observations. No desired
// count generates items, and different cardinalities do not veto a working write.
internal static class CadArrayItemGeometry446
{
    static void Need([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool value, string message)
    { if (!value) throw new DomainException("NATIVE_ARRAY_ITEM_GEOMETRY_MISMATCH", message); }
    static string Handle(ObjectId id) => Validation.NormalizeHandle(id.Handle.ToString());

    // On this host getItemLocators does not consume its subpaths and
    // GetItemTransform does not consume its index. Neither provides a usable
    // locator-to-insertion correspondence. Measure actual native inserts.
    static List<Point3d>? Anchors(BlockReference root, ObjectId sourceOwner, Transaction tr, Action cancel)
    {
        if (root.BlockTableRecord == sourceOwner ||
            tr.GetObject(root.BlockTableRecord, OpenMode.ForRead) is not BlockTableRecord block ||
            !block.IsAnonymous || block.IsLayout || block.IsFromExternalReference || block.IsDependent ||
            block.OwnerId != root.Database.BlockTableId) return null;
        var points = new List<Point3d>();
        var transform = root.BlockTransform;
        foreach (ObjectId id in block)
        {
            cancel();
            if (id.IsErased || id.IsEffectivelyErased) continue;
            if (tr.GetObject(id, OpenMode.ForRead) is not BlockReference child ||
                child.GetType() != typeof(BlockReference) || child.OwnerId != block.ObjectId ||
                child.BlockTableRecord != sourceOwner) return null;
            points.Add(Point3d.Origin.TransformBy(child.BlockTransform).TransformBy(transform));
        }
        return points;
    }

    static ObjectId SourceOwner(AssocArray array, Transaction tr, Action cancel)
    {
        using var sources = array.SourceEntities;
        var owner = ObjectId.Null;
        foreach (ObjectId id in sources)
        {
            cancel();
            if (tr.GetObject(id, OpenMode.ForRead) is not Entity source ||
                !owner.IsNull && owner != source.OwnerId) return ObjectId.Null;
            owner = source.OwnerId;
        }
        return owner;
    }

    // Current materialized references only. Do not request locators or evaluate
    // the action network to produce an inspection result.
    internal static PathArrayInsertionObservation ReadOrigins(AssocArray array, BlockReference root, Transaction tr, Action cancel)
    {
        try
        {
            var owner = SourceOwner(array, tr, cancel);
            if (owner.IsNull || tr.GetObject(owner, OpenMode.ForRead) is not BlockTableRecord source ||
                !source.IsAnonymous || source.IsLayout || source.IsFromExternalReference || source.IsDependent ||
                source.OwnerId != root.Database.BlockTableId || source.Origin != Point3d.Origin)
                return ArrayPlacement.MissingOrigins("single_source_representation_unavailable");
            var points = Anchors(root, owner, tr, cancel);
            return points == null ? ArrayPlacement.MissingOrigins("incomplete_or_mixed_insertion_representation")
                : ArrayPlacement.ObserveOrigins(points.Select(p => (p.X, p.Y, p.Z)), cancel);
        }
        catch (Teigha.Runtime.Exception e) when (!e.ErrorStatus.ToString().Contains("Lock", StringComparison.OrdinalIgnoreCase))
        { cancel(); return ArrayPlacement.MissingOrigins("native_read_failed_" + e.ErrorStatus); }
        catch (InvalidOperationException)
        { cancel(); return ArrayPlacement.MissingOrigins("invalid_native_wrapper_state"); }
    }

    internal static void CheckPolar(BlockReference root, AssociativePolarArrayObservation441 data, Transaction tr, Action cancel)
    {
        var owner = SourceOwner(AssocArray.GetAssociativeArray(root.ObjectId), tr, cancel);
        var points = owner.IsNull ? null : Anchors(root, owner, tr, cancel);
        // Alternative native representations are not a mismatch. For an
        // observable single ring, verify the positions as well as the radius.
        if (points == null || points.Count == 0) return;
        Need(points.All(point => Math.Abs(point.Z) <= 1e-8) && ArrayPlacement.Polar(
            points.Select(p => new Point2(p.X, p.Y)).ToArray(), new(data.position_wcs[0], data.position_wcs[1]),
            data.count, data.radius, data.start_angle_degrees, data.angle_step_degrees, cancel),
            "Native polar insertion positions differ from the requested ring.");
    }

    static AssociativeArrayPitchObservation ObservePitch(AssociativePathArrayObservation441 data,
        BlockReference root, Transaction tr, ObjectId sourceOwner, long active, long erased,
        long? references, Action cancel)
    {
        AssociativeArrayPitchObservation Missing(string reason) => new("unavailable", data.item_spacing, null, null, reason);
        if (data.method != "Measure" || data.rows != 1 || data.levels != 1 ||
            data.start_offset != 0 || data.end_offset != 0 || data.native_base_point.Any(x => x != 0) ||
            !root.BlockTransform.IsEqualTo(Matrix3d.Identity)) return Missing("not_a_single_unoffset_measure_run");
        if (data.path_handle == null || data.path_binding_observation.state != "live_identity")
            return Missing("live_path_identity_unavailable");
        if (erased != 0 || active != data.count || data.count < 2) return Missing("incomplete_active_item_run");
        if (references != data.count || sourceOwner.IsNull ||
            tr.GetObject(sourceOwner, OpenMode.ForRead) is not BlockTableRecord source ||
            !source.IsAnonymous || source.IsLayout || source.IsFromExternalReference || source.IsDependent ||
            source.OwnerId != root.Database.BlockTableId || source.Origin != Point3d.Origin)
            return Missing("single_source_representation_unavailable");
        var pathId = CadStructureWriter.Find(root.Database, data.path_handle);
        if (tr.GetObject(pathId, OpenMode.ForRead) is not Line line || line.GetType() != typeof(Line) ||
            line.OwnerId != root.OwnerId || line.Length <= 0) return Missing("path_not_a_live_straight_line");
        var points = Anchors(root, sourceOwner, tr, cancel);
        if (points == null) return Missing("native_insertion_positions_unavailable");
        var axis = (line.EndPoint - line.StartPoint).GetNormal();
        var stations = new List<(double, double)>(points.Count);
        foreach (var point in points)
        {
            cancel();
            var delta = point - line.StartPoint;
            stations.Add((delta.DotProduct(axis), delta.CrossProduct(axis).Length));
        }
        return ArrayPlacement.Measure(stations, data.count, data.item_spacing, line.Length, cancel);
    }

    // A witness lives only for the current write. It is eligible solely for a
    // count increase on a reopened, unoffset Measure run with a missing leaf.
    internal static ArrayPlacement.Run? CountRun(BlockReference root, AssociativePathArrayObservation441 data,
        Transaction tr, Action cancel)
    {
        if (data is not
            {
                method: "Measure", rows: 1, levels: 1, start_offset: 0, end_offset: 0,
                path_handle: null, path_binding_observation.unavailable_reason: "native_leaf_not_live",
                evaluation_observation: { complete: true, controller_status: "IsUpToDateAssocStatus" }
            } ||
            !root.BlockTransform.IsEqualTo(Matrix3d.Identity)) return null;
        var array = AssocArray.GetAssociativeArray(root.ObjectId);
        var locators = array.getItems(false);
        if (locators.Length <= data.count) return null;
        var counts = new Dictionary<int, int>();
        foreach (var locator in locators)
        {
            cancel();
            if (locator.RowIndex != 0 || locator.LevelIndex != 0 || array.IsErased(locator)) return null;
            counts[locator.ItemIndex] = counts.GetValueOrDefault(locator.ItemIndex) + 1;
        }
        var owner = SourceOwner(array, tr, cancel);
        if (owner.IsNull || owner == root.BlockTableRecord ||
            tr.GetObject(root.BlockTableRecord, OpenMode.ForRead) is not BlockTableRecord block ||
            !block.IsAnonymous || block.IsLayout || block.IsFromExternalReference || block.IsDependent ||
            block.OwnerId != root.Database.BlockTableId) return null;
        var inserts = new Dictionary<string, double[]>();
        foreach (ObjectId id in block)
        {
            cancel();
            if (id.IsErased || id.IsEffectivelyErased) continue;
            if (tr.GetObject(id, OpenMode.ForRead) is not BlockReference child ||
                child.GetType() != typeof(BlockReference) || child.OwnerId != block.ObjectId ||
                child.BlockTableRecord != owner || !child.Visible ||
                !inserts.TryAdd(Handle(id), child.BlockTransform.ToArray())) return null;
        }
        return new(data.count, Handle(owner), counts, inserts);
    }

    internal static AssociativeArrayItemsObservation446 Read(AssocArray array, BlockReference root,
        AssociativePathArrayObservation441 data, Transaction tr, Action cancel, ArrayPlacement.Run? before = null)
    {
        cancel(); var locators = array.getItems(false);
        bool repeated = false;
        var seen = new HashSet<(int Item, int Row, int Level)>(); var erased = new HashSet<(int Item, int Row, int Level)>();
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); long active = 0;
        foreach (var locator in locators)
        {
            cancel(); var key = (locator.ItemIndex, locator.RowIndex, locator.LevelIndex);
            Need(key.ItemIndex >= 0 && key.RowIndex >= 0 && key.LevelIndex >= 0, "Invalid native item locator.");
            if (!seen.Add(key)) repeated = true;
            bool gone = array.IsErased(locator);
            digest.AppendData(BitConverter.GetBytes(key.ItemIndex)); digest.AppendData(BitConverter.GetBytes(key.RowIndex)); digest.AppendData(BitConverter.GetBytes(key.LevelIndex));
            digest.AppendData(new[] { gone ? (byte)1 : (byte)0 });
            if (gone) { erased.Add(key); continue; }
            active++; var transform = array.GetItemTransform(locator).ToArray();
            Need(transform.Length == 16 && transform.All(double.IsFinite), "A native array transform observation is unavailable or nonfinite.");
            foreach (double value in transform) digest.AppendData(BitConverter.GetBytes(value));
        }
        if (repeated)
            Need(before != null && CountRun(root, data, tr, cancel) is { } after &&
                after.RetainsPriorDuplicates(before, cancel),
                "Repeated locators require proof of unchanged prior overlaps and distinct added positions.");
        long? references = null; string? reason = null; ObjectId owner = ObjectId.Null;
        using (var ids = array.SourceEntities)
        {
            var owners = new HashSet<ObjectId>();
            foreach (ObjectId id in ids) { cancel(); Need(tr.GetObject(id, OpenMode.ForRead) is Entity, "Array source storage is unavailable."); owners.Add(((Entity)tr.GetObject(id, OpenMode.ForRead)).OwnerId); }
            if (owners.Count != 1) reason = "source_entities_have_multiple_native_owners";
            else
            {
                owner = owners.Single();
                if (owner == root.BlockTableRecord) reason = "root_definition_is_also_source_storage";
                else if (tr.GetObject(root.BlockTableRecord, OpenMode.ForRead) is not BlockTableRecord representation)
                    reason = "root_definition_unavailable";
                else
                {
                    long count = 0; bool other = false;
                    foreach (ObjectId id in representation)
                    {
                        cancel(); if (id.IsErased || id.IsEffectivelyErased) continue;
                        if (tr.GetObject(id, OpenMode.ForRead) is BlockReference child && child.GetType() == typeof(BlockReference) && child.BlockTableRecord == owner) count++;
                        else other = true;
                    }
                    if (other) reason = "representation_contains_other_native_entities";
                    else references = count;
                }
            }
        }
        AssociativeArrayPitchObservation pitch;
        try
        {
            pitch = repeated ? new("unavailable", data.item_spacing, null, null, "retained_coincident_inserts")
                : ObservePitch(data, root, tr, owner, active, erased.Count, references, cancel);
        }
        catch (Teigha.Runtime.Exception e)
        { cancel(); pitch = new("unavailable", data.item_spacing, null, null, "native_read_failed_" + e.ErrorStatus); }
        catch (InvalidOperationException)
        { cancel(); pitch = new("unavailable", data.item_spacing, null, null, "invalid_native_wrapper_state"); }
        catch (DomainException e) when (e.Error.code != "CANCELLED")
        { cancel(); pitch = new("unavailable", data.item_spacing, null, null, "native_read_failed_" + e.Error.code); }
        var observation = new AssociativeArrayItemsObservation446(locators.LongLength, active, erased.Count,
            Convert.ToHexString(digest.GetHashAndReset()), references, owner.IsNull ? null : Handle(owner), reason,
            "The locator digest includes the public transform getter, which does not establish individual positions on this host. Pitch uses actual WCS insertion origins in the retained straight run. No item identity is inferred from positions or order. Inspect rendered appearance separately.", pitch);
        return observation;
    }
}
