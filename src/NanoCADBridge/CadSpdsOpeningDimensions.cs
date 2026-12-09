using Multicad.Architecture;
using NanoCAD.Contracts;
using Db = Teigha.DatabaseServices;

namespace NanoCADBridge;

internal static partial class CadSpdsDimensions
{
    private sealed record OpeningState(string kind, EntityRef @ref, long template_id, string native_id, string document,
        string owner, string layer, string parent, string[] children, string[] reactors,
        double height, double sill_height, double length, double width, double[] origin, double[] insertion,
        double angle, double[] scale, bool mirror, bool mirror_x, bool mirror_y, string representation,
        double? panel_position, string? wall_handle, WallState? wall, bool wall_layer_writable) : ElementState(kind, @ref, template_id);

    private static OpeningState ObserveOpeningState(Db.Entity entity, McPTWallObjectBase native, DocumentState state,
        Db.Transaction tr, string instance, Action cancel)
    {
        cancel();
        var db = native.DbEntity;
        var wallId = native.WallID;
        string? wallHandle = wallId.IsNull ? null : wallId.Handle.ToString("X");
        WallState? observedWall = null;
        bool wallWritable = false;
        if (wallHandle != null && wallId.IdHostTopDoc == native.ID.IdHostTopDoc &&
            state.Document.Database.TryGetObjectId(new Db.Handle(wallId.Handle), out var physical) &&
            !physical.IsErased && physical.OldIdPtr == wallId.ToOldIdPtr() &&
            tr.GetObject(physical, Db.OpenMode.ForRead) is Db.Entity physicalWall && physicalWall.OwnerId == entity.OwnerId)
        {
            using var wall = wallId.GetObjectOfType<McPTWall>();
            if (wall != null && wall.ID == wallId && wall.ID.ToOldIdPtr() == physical.OldIdPtr &&
                wall.DbEntity.DocumentID == db.DocumentID && wall.ID.IdHostDoc == native.ID.IdHostDoc)
            {
                observedWall = ObserveWall(physicalWall, wall, state, instance, cancel);
                var layer = (Db.LayerTableRecord)tr.GetObject(physicalWall.LayerId, Db.OpenMode.ForRead);
                wallWritable = !layer.IsLocked && !layer.IsOff && !layer.IsFrozen && !layer.IsDependent;
            }
        }

        double? panel = native is McPTWindow window ? window.PanelDisposition : null;
        var snapshot = new OpeningState(native is McPTDoor ? "door" : "window", new(instance, state.Id, entity.Handle.ToString()),
            native.TemplateID, native.ID.ToString(), db.DocumentID.ToString(), entity.OwnerId.Handle.ToString(), entity.LayerId.Handle.ToString(),
            db.ParentId.ToString(), db.ChildrenIds.Select(id => id.ToString()).OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            CadSpdsNative.ReactorHandles(entity), native.Height, native.Bottom, native.Length, native.Width, Coordinates(native.Origin),
            Coordinates(native.InsertPoint), native.Angle, [native.Scale, native.ScaleX, native.ScaleY],
            native.IsMirror, native.IsMirrorX, native.IsMirrorY, native.Representation.ToString(), panel, wallHandle, observedWall, wallWritable);
        double[] values = [snapshot.height, snapshot.sill_height, snapshot.length, snapshot.width, snapshot.angle,
            .. snapshot.origin, .. snapshot.insertion, .. snapshot.scale];
        if (values.Any(value => !double.IsFinite(value)) || panel is double position && !double.IsFinite(position))
            throw new DomainException("SPDS_GEOMETRY_UNAVAILABLE", "The native opening reported nonfinite geometry.");
        SerializedCapacity357.Check(snapshot, Wire.PayloadBudget - 16384, cancel);
        return snapshot;
    }

    private static string? OpeningBlockReason(OpeningState opening, string parameter)
    {
        if (parameter == "sill_height" && opening.kind != "window") return "SPDS_WINDOW_REQUIRED";
        if (opening.wall_handle != null && opening.wall == null) return "SPDS_OPENING_WALL_UNVERIFIED";
        if (opening.wall != null && (!opening.wall_layer_writable || opening.wall.is_arc ||
            opening.wall.openings.Any(item => !item.height.HasValue))) return "SPDS_OPENING_WALL_SCOPE";
        return null;
    }

    private static void RequireClearance(OpeningState opening, SpdsDimensionEdit edit)
    {
        double height = edit.Parameter == "height" ? edit.Value : opening.height;
        double sill = edit.Parameter == "sill_height" ? edit.Value : opening.sill_height;
        if (opening.wall is { } wall && height + sill > wall.height)
            throw new DomainException("SPDS_OPENING_WALL_CLEARANCE", "The opening would exceed the observed wall height.",
                false, new { wall_height = wall.height, opening_top = height + sill });
    }

    private static object ReadOpening(OpeningState opening)
    {
        var parameters = opening.kind == "window" ? new[] { "height", "sill_height" } : new[] { "height" };
        return new
        {
            opening.kind, opening.@ref, opening.height, opening.sill_height, opening.length, opening.width,
            opening.origin, opening.insertion, opening.wall_handle, wall_height = opening.wall?.height,
            wall_link = opening.wall != null ? "verified" : opening.wall_handle != null ? "unverified" : "detached",
            template_id = TemplateId(opening.template_id),
            editable_parameters = parameters.Where(parameter => OpeningBlockReason(opening, parameter) == null).ToArray(),
            blocked_parameters = parameters.Where(parameter => OpeningBlockReason(opening, parameter) != null)
                .ToDictionary(parameter => parameter, parameter => OpeningBlockReason(opening, parameter)),
            expected_spds_token = SpdsAxisLabels.Token(opening)
        };
    }

    private static OpeningState ExpectedOpening(OpeningState before, string parameter, double actual)
    {
        double height = parameter == "height" ? actual : before.height;
        double sill = parameter == "sill_height" ? actual : before.sill_height;
        var wall = before.wall;
        if (wall != null)
            wall = wall with { openings = wall.openings.Select(opening => opening.handle == before.@ref.handle
                ? opening with { height = height, bottom = sill } : opening).ToArray() };
        return before with { height = height, sill_height = sill, wall = wall };
    }
}
