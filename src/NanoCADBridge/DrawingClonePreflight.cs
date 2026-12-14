using System.Runtime.CompilerServices;
using NanoCAD.Contracts;
using Teigha.DatabaseServices;
using Teigha.Runtime;

namespace NanoCADBridge;

internal static class DrawingClonePreflight
{
    const string Container = "SPDSDIMCONTAINER2";
    const string Alternatives = "Use windows_graphics_capture for the live drawing, or saved_drawing for the file on disk.";

    internal sealed record Match(string Instance, string Dimension, string Dictionary, string Block, bool OriginalProxyClass)
    {
        internal DomainException Refusal() => new("DRAWING_CLONE_UNSAFE",
            "Taking a current_drawing snapshot can modify an existing native dimension container. " + Alternatives,
            false, new
            {
                native_class = Container,
                instance_handle = Instance,
                dimension_handle = Dimension,
                dictionary_handle = Dictionary,
                block_record_handle = Block,
                original_proxy_class = OriginalProxyClass,
                clone_started = false
            });
    }

    static bool Live(ObjectId id, Database db) => !id.IsNull && id.IsValid && !id.IsErased && !id.IsEffectivelyErased &&
        id.Database?.UnmanagedObject == db.UnmanagedObject;

    static bool Owned(DBObject item, ObjectId id, ObjectId owner, Database db) =>
        item.ObjectId == id && item.OwnerId == owner && item.Database?.UnmanagedObject == db.UnmanagedObject;

    static Match? FindInDimension(Transaction tx, Database db, DBObject dimension, ObjectId block, CancellationToken cancel)
    {
        var extension = dimension.ExtensionDictionary;
        if (!Live(extension, db)) return null;
        var pending = new Stack<(ObjectId Id, ObjectId Owner)>();
        var seen = new HashSet<ObjectId>();
        pending.Push((extension, dimension.ObjectId));
        while (pending.TryPop(out var next))
        {
            cancel.ThrowIfCancellationRequested();
            var value = tx.GetObject(next.Id, OpenMode.ForRead);
            if (!Owned(value, next.Id, next.Owner, db) || !seen.Add(next.Id)) continue;
            using var type = value.GetRXClass();
            if (type.DxfName == Container || value is ProxyObject { OriginalDxfName: Container })
                return new(next.Id.Handle.ToString(), dimension.ObjectId.Handle.ToString(), next.Owner.Handle.ToString(),
                    block.Handle.ToString(), type.DxfName != Container);
            if (value is not DBDictionary dictionary) continue;
            foreach (DBDictionaryEntry child in dictionary)
            {
                cancel.ThrowIfCancellationRequested();
                if (Live(child.Value, db)) pending.Push((child.Value, next.Id));
            }
        }
        return null;
    }

    // Wblock operates on the complete database. A registered DWG class or its
    // reported instance count cannot identify a live object or its owner.
    internal static DomainException? Find(DocumentState state, CancellationToken cancel)
    {
        var db = state.Document.Database;
        try
        {
            using var tx = db.TransactionManager.StartOpenCloseTransaction();
            using var dimensionType = RXObject.GetClass(typeof(Dimension));
            using var proxyType = RXObject.GetClass(typeof(ProxyEntity));
            using var solidType = RXObject.GetClass(typeof(Solid3d));
            var loaded = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool checkParts = state.Document.IsNamedDrawing && loaded.Contains("mapimgd") && loaded.Contains("MapiBaseTypes");
            var table = (BlockTable)tx.GetObject(db.BlockTableId, OpenMode.ForRead);
            var model = table[BlockTableRecord.ModelSpace];
            foreach (ObjectId block in table)
            {
                cancel.ThrowIfCancellationRequested();
                if (!Live(block, db)) continue;
                var definition = (BlockTableRecord)tx.GetObject(block, OpenMode.ForRead);
                if (!Owned(definition, block, table.ObjectId, db)) continue;
                foreach (ObjectId id in definition)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (!Live(id, db)) continue;
                    using var type = id.ObjectClass;
                    if (checkParts && block == model && type.IsDerivedFrom(solidType) &&
                        FindModelCloneRisk(state, id, cancel) is { } unsafePart)
                        return unsafePart;
                    bool nativeDimension = type.IsDerivedFrom(dimensionType);
                    if (!nativeDimension && !type.IsDerivedFrom(proxyType)) continue;
                    var item = tx.GetObject(id, OpenMode.ForRead);
                    if (!Owned(item, id, block, db)) continue;
                    if (!nativeDimension && item is not ProxyEntity { OriginalDxfName: "DIMENSION" or "ARC_DIMENSION" or "LARGE_RADIAL_DIMENSION" }) continue;
                    if (FindInDimension(tx, db, item, block, cancel) is { } match) return match.Refusal();
                }
            }
            return null;
        }
        catch (System.Exception e) when (e is Teigha.Runtime.Exception or InvalidCastException)
        {
            throw new DomainException("DRAWING_CLONE_STATUS_UNAVAILABLE",
                "The drawing's dimension owners or native sketch supports could not be checked before taking a snapshot. " + Alternatives);
        }
    }

    // Keep the optional modeling assemblies out of the base platform's JIT path.
    // A live middle plane alone was unaffected. Cloning a part with a sketch
    // on that plane replaced MCS variable IDs without changing the host stamp.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static DomainException? FindModelCloneRisk(DocumentState state, ObjectId representation, CancellationToken cancel)
    {
        var drawing = Multicad.DatabaseServices.McDocument.ActiveDocument;
        if (drawing == null || string.IsNullOrWhiteSpace(drawing.Path) ||
            !string.Equals(Path.GetFullPath(drawing.Path), Path.GetFullPath(state.Document.Name), StringComparison.OrdinalIgnoreCase))
            return new("DRAWING_CLONE_STATUS_UNAVAILABLE", "The active model document could not be verified. " + Alternatives);
        var id = Multicad.McObjectId.FromHandle(representation.Handle.Value, drawing.ID);
        if (id.IsNull || id.GetObjectOfType<Multicad.Mc3D.Mc3dSolid>() is not { } body || body.LastPartItemID.IsNull)
            return null;
        if (body.ID != id || body.GetPartContents(true) is not { } items)
            return new("DRAWING_CLONE_STATUS_UNAVAILABLE", "The part's construction could not be verified. " + Alternatives);
        var members = items.ToHashSet();
        foreach (var item in items)
        {
            cancel.ThrowIfCancellationRequested();
            var sketch = item.GetObjectOfType<Multicad.Mc3D.PlanarSketch>();
            if (sketch == null || sketch.ID != item) continue;
            // Wblock also replaced MCS inventory IDs after acquisition of
            // sibling profiles. Identify the observed combination by native
            // membership, parent and actual extrusion input, never by geometry.
            if (sketch.HostSolidID == body.ID && sketch.GetProfiles() is { Count: > 1 } profiles)
            {
                string? used = null, peer = null;
                foreach (var profileId in profiles)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (!members.Contains(profileId) ||
                        profileId.GetObjectOfType<Multicad.Mc3D.SketchProfile>() is not { } profile ||
                        profile.ID != profileId || profile.ParentSketchID != item || profile.HostSolidID != body.ID) continue;
                    var consumer = profile.Dependent3dFeatureID;
                    if (consumer.IsNull) peer = profileId.ToString();
                    else if (members.Contains(consumer) &&
                        consumer.GetObjectOfType<Multicad.Mc3D.ExtrudeFeature>() is { } extrusion &&
                        extrusion.ID == consumer && extrusion.HostSolidID == body.ID && extrusion.ProfileID == profileId)
                        used = profileId.ToString();
                    if (used != null && peer != null && used != peer)
                        return new("DRAWING_CLONE_UNSAFE",
                            "A whole-drawing clone can invalidate model variables when an extrusion shares its sketch with a retained profile. " +
                            "Use current_drawing with solid_view for a direct edge projection or section. " + Alternatives,
                            false, new
                            {
                                body_handle = representation.Handle.ToString(),
                                sketch_id = item.ToString(),
                                extrusion_profile_id = used,
                                retained_profile_id = peer,
                                clone_started = false
                            });
                }
            }
            var support = sketch.PlanarEntityID;
            if (support.IsNull || support.IsFace || support.IsEdge || support.IsVertex) continue;
            var plane = support.GetObjectOfType<Multicad.Mc3D.WorkPlane>();
            if (plane == null || plane.ID != support || plane.DefinitionType != Multicad.Mc3D.WPLDefinitionType.MiddlePlane)
                continue;
            return new("DRAWING_CLONE_UNSAFE",
                "Taking a current_drawing snapshot can invalidate model variable references for a sketch on a middle plane. " + Alternatives,
                false, new
                {
                    body_handle = representation.Handle.ToString(),
                    sketch_id = item.ToString(),
                    plane_id = support.ToString(),
                    clone_started = false
                });
        }
        return null;
    }
}
