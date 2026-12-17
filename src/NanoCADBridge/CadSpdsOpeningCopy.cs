using Multicad;
using Multicad.Architecture;
using Multicad.DatabaseServices;
using NanoCAD.Contracts;
using NanoCAD.Ipc;
using Db = Teigha.DatabaseServices;
using Vector = Multicad.Geometry.Vector3d;

namespace NanoCADBridge;

internal static partial class CadSpdsDimensions
{
    private sealed record CopyPlan(Db.ObjectId Source, Db.ObjectId Target, Db.ObjectId Model,
        OpeningState Opening, WallState Wall, Vector Shift, QueryEnvelope Bounds, double[] Cuts);

    private static CopyPlan PrepareCopy(ModifyArguments args, SpdsOpeningCopyEdit edit, DocumentState state,
        Db.Transaction tr, Action cancel)
    {
        var (entity, model) = CadSpdsNative.EditableEntity(tr, state, edit.Source);
        var (target, _) = CadSpdsNative.EditableEntity(tr, state, edit.Target);
        using var source = CadSpdsNative.Bind(entity, model, state, id => id.GetObjectOfType<McPTDoor>());
        using var wall = CadSpdsNative.Bind(target, model, state, id => id.GetObjectOfType<McPTWall>());
        var opening = ObserveOpeningState(entity, source, state, tr, args.BridgeId, cancel);
        var destination = ObserveWall(target, wall, state, args.BridgeId, cancel, tr);
        if (SpdsAxisLabels.Token(opening) != edit.SourceToken || SpdsAxisLabels.Token(destination) != edit.TargetToken)
            throw new DomainException("STALE_SPDS_STATE", "Inspect both the door and target wall again.");
        if (opening.wall is not { is_arc: false } original || original.@ref.handle == edit.Target ||
            destination.is_arc || !StraightRun(original.baseline, original.length) ||
            !StraightRun(destination.baseline, destination.length) || !Near(original.thickness, destination.thickness) ||
            !Near(opening.length, destination.thickness) || opening.width <= 0 || opening.height <= 0 ||
            opening.sill_height < 0 || opening.height + opening.sill_height > destination.height ||
            destination.justification is not ("Left" or "Right" or "Center" or "FromBaseLine") ||
            destination.openings.Any(o => o.placement == null))
            throw new DomainException("SPDS_COPY_WALL_SCOPE", "Use a different straight wall matching the opening depth and height.");

        var shift = new Vector(edit.Dx, edit.Dy, 0);
        var axis = AxisVector(destination.baseline).GetNormal();
        var oldAxis = AxisVector(original.baseline).GetNormal();
        var normal = new Vector(-axis.Y, axis.X, 0);
        var delta = new Vector(opening.insertion[0] - destination.baseline[0],
            opening.insertion[1] - destination.baseline[1], opening.insertion[2] - destination.baseline[2]) + shift;
        if (!Near(axis.Z, 0) || !Near(oldAxis.Z, 0) || !Near(Math.Abs(Dot(axis, oldAxis)), 1) ||
            !Near(delta.Z, 0) || !Near(Dot(delta, normal), -AxisReferenceOffset(destination)))
            throw new DomainException("SPDS_COPY_ALIGNMENT", "The translated insertion must lie on the destination wall centerline.");

        var bounds = OpeningBounds(entity, cancel);
        var (start, end) = StationExtent(bounds, destination.baseline, axis);
        start += Dot(shift, axis);
        end += Dot(shift, axis);
        if (start < -1e-8 || end > destination.length + 1e-8 || !Near(end - start, opening.width) ||
            !(Near(Dot(delta, axis), start) || Near(Dot(delta, axis), end)))
            throw new DomainException("SPDS_COPY_FOOTPRINT", "The opening width and endpoints must fit the straight destination wall.");
        foreach (var other in destination.openings)
        {
            cancel();
            var id = CadStructureWriter.Find(target.Database, other.handle);
            var neighbor = (Db.Entity)tr.GetObject(id, Db.OpenMode.ForRead);
            var (low, high) = StationExtent(OpeningBounds(neighbor, cancel), destination.baseline, axis);
            if (start < high - 1e-8 && end > low + 1e-8)
                throw new DomainException("SPDS_OPENING_STATION_OVERLAP", "The copy would overlap an opening on the destination wall.",
                    false, new { neighboring_handle = other.handle });
        }
        double[] cuts = [start + opening.width / 4, start + opening.width / 2, start + opening.width * 3 / 4];
        CheckWallContours(target, destination.baseline, cuts, cancel, expectCut: false);
        return new(entity.ObjectId, target.ObjectId, model, opening, destination, shift, bounds, cuts);
    }

    private static Result ExecuteCopy(ModifyArguments args, SpdsOpeningCopyEdit edit, DocumentState state,
        WriteJob job, ReadContext context)
    {
        bool started = false;
        string? created = null;
        Result Fail(Exception error)
        {
            if (job.CommittedResult is { } committed) return committed;
            string cause = (error as DomainException)?.Error.code ??
                (error is OperationCanceledException ? "CANCELLED" : "SPDS_COPY_FAILED");
            return job.Error(started ? "WRITE_OUTCOME_UNKNOWN" : cause,
                started ? "Inspect the source, destination and possible copy before retrying." : error.Message,
                started ? "unknown" : "not_started", context, new { cause, source = edit.Source, target = edit.Target, created, details = (error as DomainException)?.Error.details }) with
            { warnings = started ? [WriteRecovery.Warning] : [] };
        }

        try
        {
            CadSpdsNative.RequireRuntime();
            var transactions = state.Document.Database.TransactionManager;
            CopyPlan plan;
            Db.ObjectId copyId;
            using (var tr = transactions.StartTransaction())
                plan = PrepareCopy(args, edit, state, tr, job.CheckCancellation);
            using (var undo = new McUndoPoint(false))
            {
                undo.Start();
                try
                {
                    using var tr = transactions.StartTransaction();
                    var entity = (Db.Entity)tr.GetObject(plan.Source, Db.OpenMode.ForRead);
                    var target = (Db.Entity)tr.GetObject(plan.Target, Db.OpenMode.ForRead);
                    using var wall = CadSpdsNative.Bind(target, plan.Model, state, id => id.GetObjectOfType<McPTWall>());
                    // Clone the native template and its catalog data before rebinding the copy.
                    using var ids = new Db.ObjectIdCollection([plan.Source]);
                    using var mapping = new Db.IdMapping();
                    job.CheckCancellation();
                    started = true;
                    entity.Database.DeepCloneObjects(ids, plan.Model, mapping, false);
                    copyId = mapping[plan.Source].Value;
                    if (copyId.IsNull || copyId == plan.Source || !mapping[plan.Source].IsCloned)
                        throw new DomainException("SPDS_COPY_INSERT", "The host did not create an independent door.");
                    var clone = (Db.Entity)tr.GetObject(copyId, Db.OpenMode.ForWrite);
                    created = clone.Handle.ToString();
                    using var copy = CadSpdsNative.Bind(clone, plan.Model, state, id => id.GetObjectOfType<McPTDoor>());
                    wall.TryModify((uint)McDbObject.ObjChangesType.Geom);
                    copy.TryModify((uint)McDbObject.ObjChangesType.Geom);
                    copy.InsertPoint += plan.Shift;
                    copy.WallID = wall.ID;
                    if (!wall.SubObjects.Contains(copy.ID)) wall.SubObjects.Add(copy.ID, 0);
                    if (!copy.DbEntity.Update() || !wall.DbEntity.Update() || copy.WallID != wall.ID)
                        throw new DomainException("SPDS_COPY_UPDATE", "The destination wall did not regenerate with the copied opening.");
                    tr.Commit();
                }
                finally { undo.Stop(); }
            }
            job.BeginCommit();
            return NativePostCommandVerification422.Defer(job, () =>
            {
                using var tr = transactions.StartTransaction();
                var result = VerifyCopy(args, plan, copyId, state, tr, job.CheckCancellation);
                var receipt = Result.Ok(job.OriginalRequestId, result, context, WriteRecovery.Warning);
                job.RecordCommit(receipt);
                return receipt;
            }, Fail);
        }
        catch (Exception error) { return Fail(error); }
    }

    private static ModifiedEntities VerifyCopy(ModifyArguments args, CopyPlan plan, Db.ObjectId copyId,
        DocumentState state, Db.Transaction tr, Action cancel)
    {
        var entity = (Db.Entity)tr.GetObject(plan.Source, Db.OpenMode.ForRead);
        var target = (Db.Entity)tr.GetObject(plan.Target, Db.OpenMode.ForRead);
        var clone = (Db.Entity)tr.GetObject(copyId, Db.OpenMode.ForRead);
        using var source = CadSpdsNative.Bind(entity, plan.Model, state, id => id.GetObjectOfType<McPTDoor>());
        using var copy = CadSpdsNative.Bind(clone, plan.Model, state, id => id.GetObjectOfType<McPTDoor>());
        using var wall = CadSpdsNative.Bind(target, plan.Model, state, id => id.GetObjectOfType<McPTWall>());
        var original = ObserveOpeningState(entity, source, state, tr, args.BridgeId, cancel);
        var after = ObserveOpeningState(clone, copy, state, tr, args.BridgeId, cancel);
        var host = ObserveWall(target, wall, state, args.BridgeId, cancel, tr);
        var b = OpeningBounds(clone, cancel);
        var shift = plan.Shift;
        var expected = plan.Opening;
        if (SpdsAxisLabels.Token(original) != SpdsAxisLabels.Token(expected) ||
            after.wall_handle != host.@ref.handle || after.wall == null || copy.WallID != wall.ID ||
            !host.openings.Any(o => o.handle == after.@ref.handle && o.placement != null) ||
            SpdsAxisLabels.Token(host with
            {
                openings = host.openings.Where(o => o.handle != after.@ref.handle).ToArray(),
                reactors = plan.Wall.reactors,
                children = plan.Wall.children
            }) != SpdsAxisLabels.Token(plan.Wall) ||
            after.template_id != expected.template_id || after.layer != expected.layer ||
            !Near(after.width, expected.width) || !Near(after.length, expected.length) || !Near(after.height, expected.height) ||
            !Near(after.sill_height, expected.sill_height) || !Near(after.angle, expected.angle) ||
            after.mirror != expected.mirror || after.mirror_x != expected.mirror_x || after.mirror_y != expected.mirror_y ||
            after.representation != expected.representation || !after.scale.SequenceEqual(expected.scale) ||
            !Near(after.insertion[0], expected.insertion[0] + shift.X) || !Near(after.insertion[1], expected.insertion[1] + shift.Y) ||
            !Near(after.insertion[2], expected.insertion[2]) ||
            !Near(b.MinX, plan.Bounds.MinX + shift.X) || !Near(b.MaxX, plan.Bounds.MaxX + shift.X) ||
            !Near(b.MinY, plan.Bounds.MinY + shift.Y) || !Near(b.MaxY, plan.Bounds.MaxY + shift.Y))
            throw new DomainException("SPDS_COPY_READBACK", "Could not verify the native copy, links, neighbors and retained source.");
        // SubObjects can be empty after regeneration. Require both the resolved host and a physical gap.
        CheckWallContours(target, host.baseline, plan.Cuts, cancel, expectCut: true);
        return new(args.OperationId, "committed", false, [host.@ref], [], [after.@ref],
            [new(0, original.@ref, after.@ref)], "not_guaranteed");
    }
}
