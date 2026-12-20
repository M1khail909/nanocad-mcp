using System.Runtime.CompilerServices;
using Multicad;
using Multicad.Architecture;
using Multicad.DatabaseServices;
using Multicad.Symbols;
using NanoCAD.Contracts;
using Db = Teigha.DatabaseServices;

namespace NanoCADBridge;

internal static class CadSpdsNative
{
    internal static void RequireRuntime()
    {
        if (!AppDomain.CurrentDomain.GetAssemblies().Any(assembly => assembly.GetName().Name == "mapimgd"))
            throw new DomainException("SPDS_RUNTIME_UNAVAILABLE", "The active host has not loaded the native MultiCAD runtime.");
    }

    internal static object Read(Db.Entity entity, Db.ObjectId model, DocumentState state, Db.Transaction transaction, string instance, Action cancel)
    {
        RequireRuntime();
        return ReadNative(entity, model, state, transaction, instance, cancel);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object ReadNative(Db.Entity entity, Db.ObjectId model, DocumentState state, Db.Transaction transaction, string instance, Action cancel)
    {
        cancel();
        if (entity.OwnerId != model)
        {
            using var format = Bind(entity, model, state, id => id.GetObjectOfType<McFormat>(), entity.OwnerId);
            return CadSpdsFormats.Read(entity, format, state, instance, cancel);
        }
        using var native = Bind<McEntity>(entity, model, state, id =>
            (McEntity?)id.GetObjectOfType<McAxisEntity>() ?? (McEntity?)id.GetObjectOfType<McSpdsGridRect>() ??
            (McEntity?)id.GetObjectOfType<McSpdsGridPolar>() ?? (McEntity?)id.GetObjectOfType<McPTWall>() ??
            (McEntity?)id.GetObjectOfType<McPTStair>() ?? (McEntity?)Opening(id) ?? (McEntity?)id.GetObjectOfType<McFormat>() ??
            (McEntity?)id.GetObjectOfType<McRoom>() ?? (McEntity?)id.GetObjectOfType<McSectionVS>() ?? id.GetObjectOfType<McNoteMultilayer>());
        return native switch
        {
            McPtObject element => CadSpdsDimensions.Read(entity, element, state, transaction, instance, cancel),
            McFormat format => CadSpdsFormats.Read(entity, format, state, instance, cancel),
            McRoom room => CadSpdsSectionRoom.ReadRoom(entity, room, state, instance, cancel),
            McSectionVS section => CadSpdsSectionRoom.ReadSectionMark(entity, section, state, instance, cancel),
            McNoteMultilayer note => CadSpdsSectionRoom.ReadMultilayerNote(entity, note, state, instance, cancel),
            _ => CadSpdsAxisLabels.Read(entity, native, state, instance, cancel)
        };
    }

    internal static McPTWallObjectBase? Opening(McObjectId id) =>
        (McPTWallObjectBase?)id.GetObjectOfType<McPTDoor>() ?? id.GetObjectOfType<McPTWindow>();

    internal static T Bind<T>(Db.Entity entity, Db.ObjectId model, DocumentState state, Func<McObjectId, T?> resolve, Db.ObjectId? sheet = null)
        where T : McEntity
    {
        using var active = McDocument.ActiveDocument;
        using var drawing = active?.TopDoc;
        var expectedOwner = sheet ?? model;
        if (drawing == null || drawing.ModelSpaceId.ToOldIdPtr() != model.OldIdPtr || entity.OwnerId != expectedOwner ||
            entity.Database?.UnmanagedObject != state.Document.Database.UnmanagedObject)
            throw new DomainException("OUT_OF_SCOPE", "Select a top-level native SPDS object in the intended space of this drawing.");
        var id = McObjectId.FromOldIdPtr(entity.ObjectId.OldIdPtr);
        if (id.IsNull || id.ToOldIdPtr() != entity.ObjectId.OldIdPtr)
            throw new DomainException("SPDS_OBJECT_UNAVAILABLE", "The selected DWG handle has no verified live MultiCAD identity.");
        var native = resolve(id) ?? throw new DomainException("UNSUPPORTED_SPDS_OBJECT", "The selected object has no supported native SPDS type for this operation.");
        try
        {
            using var owner = native.DbEntity.Document;
            using var ownerDrawing = owner?.TopDoc;
            bool objectMatches = native.ID == id && native.ID.ToOldIdPtr() == entity.ObjectId.OldIdPtr;
            bool ownerMatches = owner != null && native.DbEntity.DocumentID == owner.ID && owner.ID == id.IdHostDoc &&
                owner.ID.ToOldIdPtr() == expectedOwner.OldIdPtr;
            bool drawingMatches = ownerDrawing?.ID == drawing.ID && id.IdHostTopDoc == drawing.ID;
            if (!objectMatches || !ownerMatches || !drawingMatches)
                throw new DomainException("OBJECT_IDENTITY_MISMATCH", "The native object, space owner or top drawing identity differs from the selected DWG entity.",
                    false, new { object_matches = objectMatches, owner_matches = ownerMatches, drawing_matches = drawingMatches });
            return native;
        }
        catch { native.Dispose(); throw; }
    }

    internal static (Db.Entity Entity, Db.ObjectId Owner) EditableEntity(Db.Transaction transaction, DocumentState state, string handle, string space = "model")
    {
        var database = state.Document.Database;
        var owner = CadWriteSpace.Resolve(database, transaction, space);
        var id = CadStructureWriter.Find(database, handle);
        if (transaction.GetObject(id, Db.OpenMode.ForRead) is not Db.Entity entity || entity.OwnerId != owner)
            throw new DomainException("OUT_OF_SCOPE", "Select a top-level SPDS object in the intended space.");
        var layer = (Db.LayerTableRecord)transaction.GetObject(entity.LayerId, Db.OpenMode.ForRead);
        if (layer.IsLocked || layer.IsOff || layer.IsFrozen || layer.IsDependent)
            throw new DomainException("LAYER_UNAVAILABLE", "The selected SPDS object's layer must be visible, unlocked and local.");
        return (entity, owner);
    }

    internal static string[] ReactorHandles(Db.Entity entity)
    {
        using var ids = entity.GetPersistentReactorIds();
        return ids.Cast<Db.ObjectId>().Select(id => id.Handle.ToString()).OrderBy(id => id, StringComparer.Ordinal).ToArray();
    }
}
