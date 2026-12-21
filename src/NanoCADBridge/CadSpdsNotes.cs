using Multicad;
using Multicad.DatabaseServices;
using Multicad.Symbols;
using NanoCAD.Contracts;
using Db = Teigha.DatabaseServices;

namespace NanoCADBridge;

internal static partial class CadSpdsDimensions
{
    private sealed record NoteState(EntityRef Reference, string Type, string Layer, Dictionary<string, string?> Fields,
        QueryEnvelope Bounds, bool Independent);

    internal static McEntity? Note(McObjectId id) =>
        (McEntity?)id.GetObjectOfType<McNoteKnot>() ?? (McEntity?)id.GetObjectOfType<McNotePosition>() ??
        (McEntity?)id.GetObjectOfType<McNoteChain>() ?? (McEntity?)id.GetObjectOfType<McNoteSecant>() ??
        (McEntity?)id.GetObjectOfType<McNoteComb>() ?? (McEntity?)id.GetObjectOfType<McNoteMultilayer>() ??
        (McEntity?)id.GetObjectOfType<McNoteLinearMark>() ?? id.GetObjectOfType<McNote>();

    internal static bool IsNote(McEntity value) => value is McNoteKnot or McNotePosition or McNoteChain or McNoteSecant
        or McNoteComb or McNoteMultilayer or McNoteLinearMark or McNote;

    private static NoteState ObserveNote(Db.Entity entity, McEntity value, DocumentState state, string instance, Action cancel)
    {
        Dictionary<string, string?> fields = value switch
        {
            McNoteKnot knot => new() { ["knot"] = knot.Knot, ["sheet"] = knot.Sheet, ["note"] = knot.Note },
            McNotePosition position => new() { ["first_line"] = position.FirstLine, ["second_line"] = position.SecondLine },
            _ => new()
        };
        bool independent = value.DbEntity.ParentId.IsNull && !value.DbEntity.ChildrenIds.Any() &&
            !entity.HasFields && CadSpdsNative.ReactorHandles(entity).Length == 0;
        return new(new(instance, state.Id, entity.Handle.ToString()), value.GetType().Name, entity.LayerId.Handle.ToString(),
            fields, OpeningBounds(entity, cancel), independent);
    }

    internal static object ReadNote(Db.Entity entity, McEntity value, DocumentState state, string instance, Action cancel)
    {
        var note = ObserveNote(entity, value, state, instance, cancel);
        return new
        {
            kind = "note",
            @ref = note.Reference,
            native_type = note.Type,
            multilayer = value is McNoteMultilayer layers ? CadSpdsSectionRoom.ReadMultilayerNote(layers, cancel) : null,
            fields = note.Fields,
            independent = note.Independent,
            bounds_wcs = ReadSpdsBounds(entity, cancel),
            expected_spds_token = SpdsAxisLabels.Token(note)
        };
    }

    private static NativePlan PrepareNote(Db.Entity entity, Db.ObjectId model, DocumentState state,
        ModifyArguments args, SpdsNativeEdit edit, Action cancel)
    {
        using var native = CadSpdsNative.Bind(entity, model, state, Note);
        var before = ObserveNote(entity, native, state, args.BridgeId, cancel);
        string token = edit is SpdsNoteEdit note ? note.Token : ((SpdsErase)edit).Token;
        RequireNative(token == SpdsAxisLabels.Token(before), "Inspect the note again.", "STALE_SPDS_STATE");
        RequireNative(before.Independent, "The note has external dependencies.", "SPDS_DEPENDENCY");
        if (edit is SpdsNoteEdit { Shift: null } field)
            RequireNative(before.Fields.ContainsKey(field.Parameter), "Select an observed text field.", "SPDS_NOTE_FIELD");
        return new(model, Erased: edit is SpdsErase ? entity.ObjectId : default, Note: before);
    }

    private static void ApplyNote(SpdsNativeEdit edit, NativePlan plan, DocumentState state, Db.Transaction tr)
    {
        var (entity, _) = CadSpdsNative.EditableEntity(tr, state, edit.Handles.Single());
        using var native = CadSpdsNative.Bind(entity, plan.Model, state, Note);
        if (edit is SpdsNoteEdit { Shift: { } shift } && native is McNoteKnot node)
        {
            var vector = new Multicad.Geometry.Vector3d(shift.X, shift.Y, 0);
            var center = node.Center + vector;
            var rack = node.Rack + vector;
            node.TryModify((uint)McDbObject.ObjChangesType.Geom);
            node.Center = center;
            node.Rack = rack;
            RequireNative(node.DbEntity.Update(), "Node mark regeneration failed.");
            return;
        }
        if (edit is SpdsNoteEdit { Shift: { } translation })
        {
            entity.UpgradeOpen();
            entity.TransformBy(Teigha.Geometry.Matrix3d.Displacement(new Teigha.Geometry.Vector3d(translation.X, translation.Y, 0)));
            return;
        }
        if (edit is SpdsErase)
        {
            RequireNative(native.DbEntity.Erase(), "Native note erase refused.", "NATIVE_ERASE_FAILED");
            return;
        }
        var update = (SpdsNoteEdit)edit;
        native.TryModify((uint)McDbObject.ObjChangesType.Geom);
        switch (native, update.Parameter)
        {
            case (McNoteKnot knot, "knot"): knot.Knot = update.Text!; break;
            case (McNoteKnot knot, "sheet"): knot.Sheet = update.Text!; break;
            case (McNoteKnot knot, "note"): knot.Note = update.Text!; break;
            case (McNotePosition position, "first_line"): position.FirstLine = update.Text!; break;
            case (McNotePosition position, "second_line"): position.SecondLine = update.Text!; break;
            default: throw new DomainException("SPDS_NOTE_FIELD", "Unsupported native note field.");
        }
        RequireNative(native.DbEntity.Update(), "Note regeneration failed.");
    }

    private static void VerifyNote(NoteState before, NoteState after, SpdsNoteEdit edit)
    {
        var fields = new Dictionary<string, string?>(before.Fields);
        if (edit.Shift is { } shift)
        {
            var b = before.Bounds;
            RequireNative(WallFootprintsMatch(b with
            {
                MinX = b.MinX + shift.X,
                MinY = b.MinY + shift.Y,
                MaxX = b.MaxX + shift.X,
                MaxY = b.MaxY + shift.Y
            }, after.Bounds), "The native note did not translate as requested.", "SPDS_NOTE_READBACK");
        }
        else fields[edit.Parameter] = edit.Text;
        RequireNative(SpdsAxisLabels.Token(before with { Fields = fields, Bounds = after.Bounds }) == SpdsAxisLabels.Token(after),
            "Native note fields, identity or dependencies differ.", "SPDS_NOTE_READBACK");
    }
}
