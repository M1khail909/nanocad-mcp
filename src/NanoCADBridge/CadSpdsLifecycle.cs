using Multicad;
using Multicad.Architecture;
using Multicad.DatabaseServices;
using NanoCAD.Contracts;
using NanoCAD.Ipc;
using Db = Teigha.DatabaseServices;
using Point = Multicad.Geometry.Point3d;
using Vector = Multicad.Geometry.Vector3d;

namespace NanoCADBridge;

internal static partial class CadSpdsDimensions
{
    // Native Russian catalog name for the unfilled doorway template.
    private const string PassageTemplate = "\u041F\u0440\u043E\u0451\u043C";

    private sealed record Jamb(OpeningState Before, double Station, double Direction, double Start);
    private sealed record NativePlan(Db.ObjectId Model, WallState? Wall = null, Jamb[]? Openings = null,
        IMaterial? Material = null, Db.ObjectId Erased = default, NoteState? Note = null);

    private static void RequireNative(bool valid, string message, string code = "SPDS_GEOMETRY_SCOPE")
    {
        if (!valid) throw new DomainException(code, message);
    }

    private static void CurrentNativeModel(DocumentState state, Db.Transaction tr, Db.ObjectId model)
    {
        using var active = McDocument.ActiveDocument;
        using var drawing = active?.TopDoc;
        RequireNative(drawing != null && drawing.ModelSpaceId.ToOldIdPtr() == model.OldIdPtr &&
            state.Document.Database.TileMode, "Activate Model in this drawing.", "OUT_OF_SCOPE");
        var layer = (Db.LayerTableRecord)tr.GetObject(state.Document.Database.Clayer, Db.OpenMode.ForRead);
        RequireNative(!layer.IsLocked && !layer.IsOff && !layer.IsFrozen && !layer.IsDependent,
            "The current layer must be visible, local and unlocked.", "LAYER_UNAVAILABLE");
    }

    private static double[] Samples(double start, double width) =>
        [start + width * .25, start + width * .5, start + width * .75];

    private static Point OnCenter(WallState w, double station)
    {
        var axis = AxisVector(w.baseline).GetNormal();
        double offset = AxisReferenceOffset(w);
        return new(w.baseline[0] + station * axis.X + offset * axis.Y,
            w.baseline[1] + station * axis.Y - offset * axis.X, w.baseline[2]);
    }

    private static double Heading(WallState w, double sign)
    {
        var axis = AxisVector(w.baseline);
        return (Math.Atan2(sign * axis.Y, sign * axis.X) * 180 / Math.PI + 360) % 360;
    }

    private static WallState Reposition(WallState wall, SpdsEndpoints edit)
    {
        double[] axis = [edit.Start.X, edit.Start.Y, wall.baseline[2], edit.End.X, edit.End.Y, wall.baseline[5], 0, wall.baseline[7]];
        return wall with { baseline = axis, length = AxisVector(axis).Length };
    }

    private static NativePlan PrepareNative(ModifyArguments args, SpdsNativeEdit edit, DocumentState state, Db.Transaction tr, Action cancel)
    {
        var database = state.Document.Database;
        var model = CadWriteSpace.Resolve(database, tr, "model");
        cancel();
        if (edit is SpdsNewWall or SpdsNewOpening) CurrentNativeModel(state, tr, model);
        if (edit is SpdsNewWall create)
            return new(model, Material: ResolveWallMaterial(create.Material));

        var (entity, _) = CadSpdsNative.EditableEntity(tr, state, edit.Handles.Single());
        if (edit is SpdsNoteEdit or SpdsErase)
        {
            using var note = Note(McObjectId.FromOldIdPtr(entity.ObjectId.OldIdPtr));
            if (note != null) return PrepareNote(entity, model, state, args, edit, cancel);
            if (edit is SpdsNoteEdit) throw new DomainException("SPDS_NOTE_REQUIRED", "Select a supported SPDS note.");
        }
        ElementState before;
        using (var element = CadSpdsNative.Bind<McPtObject>(entity, model, state,
            id => (McPtObject?)id.GetObjectOfType<McPTWall>() ?? CadSpdsNative.Opening(id)))
        {
            before = Observe(entity, element, state, tr, args.BridgeId, cancel);
            if (edit is SpdsErase)
                RequireNative(element.DbEntity.ParentId.IsNull && !element.DbEntity.ChildrenIds.Any() &&
                    CadSpdsNative.ReactorHandles(entity).Length == 0,
                    "Remove native ownership and dependencies separately. Cascading erase is unavailable.", "SPDS_DEPENDENCY");
        }
        var token = edit switch { SpdsNewOpening o => o.Token, SpdsEndpoints e => e.Token, SpdsErase removal => removal.Token, _ => null };
        RequireNative(SpdsAxisLabels.Token(before) == token, "Inspect this native object again.", "STALE_SPDS_STATE");
        var target = before as WallState;
        if (before is OpeningState opening && edit is SpdsErase)
        {
            if (opening.wall_handle == null) return new(model, Erased: entity.ObjectId);
            var (host, _) = CadSpdsNative.EditableEntity(tr, state, opening.wall_handle);
            using var native = CadSpdsNative.Bind(host, model, state, id => id.GetObjectOfType<McPTWall>());
            target = ObserveWall(host, native, state, args.BridgeId, cancel, tr);
            entity = host;
        }
        var wall = target ?? throw new DomainException("SPDS_WALL_REQUIRED", "Select the host wall.");
        RequireNative(!wall.is_arc && StraightRun(wall.baseline, wall.length) && Near(AxisVector(wall.baseline).Z, 0) &&
            wall.thickness > 0 && wall.justification is "Center" or "Left" or "Right" or "FromBaseLine" &&
            string.IsNullOrWhiteSpace(wall.floor), "Use a straight planar wall without a floor association.");
        if (edit is SpdsErase && before is WallState)
        {
            RequireNative(wall.openings.Length == 0, "Erase each attached opening explicitly first.", "SPDS_DEPENDENCY");
            using var native = CadSpdsNative.Bind(entity, model, state, id => id.GetObjectOfType<McPTWall>());
            RequireIsolatedWall(tr, model, native, wall, wall.length, cancel);
            return new(model, Erased: entity.ObjectId);
        }

        var proposed = edit is SpdsEndpoints endpoints ? Reposition(wall, endpoints) : wall;
        if (edit is SpdsEndpoints)
            RequireNative(wall.reactors.Length == 0 && wall.children.Length == 0,
                "The wall has unverified persistent dependencies.", "SPDS_DEPENDENCY");
        var axis = AxisVector(wall.baseline).GetNormal();
        var jambs = new List<Jamb>();
        foreach (var row in wall.openings)
        {
            cancel();
            var (child, _) = CadSpdsNative.EditableEntity(tr, state, row.handle);
            using var native = CadSpdsNative.Bind(child, model, state, CadSpdsNative.Opening);
            var item = ObserveOpeningState(child, native, state, tr, args.BridgeId, cancel, includeWall: false);
            var p = item.insertion;
            double station = (p[0] - wall.baseline[0]) * axis.X + (p[1] - wall.baseline[1]) * axis.Y;
            var center = OnCenter(wall, station);
            double direction = Near(Math.IEEERemainder(item.angle - Heading(wall, 1), 360), 0) ? 1 : -1;
            double start = direction > 0 ? station : station - item.width;
            RequireNative(item.wall_handle == wall.@ref.handle && Near(p[0], center.X) && Near(p[1], center.Y) &&
                Near(p[2], center.Z) && Near(Math.IEEERemainder(item.angle - Heading(wall, direction), 360), 0) &&
                item.width > 0 && start >= -1e-8 && start + item.width <= proposed.length + 1e-8 &&
                (edit is not SpdsEndpoints || item.reactors.Length == 0 && item.children.Length == 0),
                "Cannot preserve an opening, its dependencies or its jamb stations.", "SPDS_OPENING_SCOPE");
            if (edit is SpdsNewOpening add)
                RequireNative(add.Start >= start + item.width - 1e-8 || add.Start + add.Width <= start + 1e-8,
                    "The opening overlaps another cut.", "SPDS_OPENING_STATION_OVERLAP");
            jambs.Add(new(item, station, direction, start));
        }
        if (edit is SpdsNewOpening insert)
        {
            RequireNative(insert.Start + insert.Width <= wall.length && insert.Sill + insert.Height <= wall.height,
                "The opening exceeds the host length or height.");
            CheckWallContours(entity, wall.baseline, Samples(insert.Start, insert.Width), cancel, false);
        }
        if (edit is SpdsErase erase)
            RequireNative(jambs.Any(x => x.Before.@ref.handle == erase.Handle), "The host link could not be verified.");
        return new(model, proposed, jambs.ToArray(), Erased: edit is SpdsErase d ? CadStructureWriter.Find(database, d.Handle) : default);
    }

    private static string AddWall(SpdsNewWall edit, IMaterial material)
    {
        using var wall = new McPTWall
        {
            StartPoint = new Point(edit.Start.X, edit.Start.Y, 0), EndPoint = new Point(edit.End.X, edit.End.Y, 0),
            Width = edit.Thickness, Height = edit.Height, Justtify = McPTWall.WallJusttify.Center,
            Representation = WallRepresentation.Full
        };
        RequireNative(wall.DbEntity.AddToCurrentDocument(), "Wall insertion failed.");
        wall.TryModify((uint)McDbObject.ObjChangesType.Geom);
        wall.Materials.Clear();
        wall.Materials.Add(new MaterialLayer { Material = material, Hatch = material.Hatch, Width = edit.Thickness, Priority = material.Priority });
        RequireNative(wall.DbEntity.Update(), "Wall regeneration failed.");
        return wall.ID.Handle.ToString("X");
    }

    private static string AddOpening(SpdsNewOpening edit, McPTWall host, WallState wall)
    {
        using McPTWallObjectBase native = edit.Kind == "window" ? new McPTWindow() : new McPTDoor();
        if (edit.Kind == "passage")
            WithCatalog(native, properties =>
            {
                var property = CatalogPropertyApi.Property.Invoke(properties, ["Template"]);
                CatalogPropertyApi.Write.Invoke(property, [PassageTemplate]);
                return true;
            });
        native.InsertPoint = OnCenter(wall, edit.Start);
        native.Origin = native.InsertPoint;
        native.Angle = Heading(wall, 1);
        native.Width = edit.Width;
        native.Length = wall.thickness;
        native.Height = edit.Height;
        if (edit.Kind == "window") native.Bottom = edit.Sill;
        RequireNative(native.DbEntity.AddToCurrentDocument(), "Opening insertion failed.");
        native.WallID = host.ID;
        if (!host.SubObjects.Contains(native.ID)) host.SubObjects.Add(native.ID, 0);
        RequireNative(native.DbEntity.Update(), "Opening regeneration failed.");
        return native.ID.Handle.ToString("X");
    }

    private static string? ApplyNative(SpdsNativeEdit edit, NativePlan plan, DocumentState state, Db.Transaction tr)
    {
        if (plan.Note != null)
        {
            ApplyNote(edit, plan, state, tr);
            return null;
        }
        if (edit is SpdsNewWall create) return AddWall(create, plan.Material!);
        if (edit is SpdsErase erase)
        {
            var (entity, _) = CadSpdsNative.EditableEntity(tr, state, erase.Handle);
            using var element = CadSpdsNative.Bind<McPtObject>(entity, plan.Model, state,
                id => (McPtObject?)id.GetObjectOfType<McPTWall>() ?? CadSpdsNative.Opening(id));
            RequireNative(element.DbEntity.Erase(), "Native erase refused.", "NATIVE_ERASE_FAILED");
            if (plan.Wall == null) return null;
        }
        var wall = plan.Wall!;
        var (target, _) = CadSpdsNative.EditableEntity(tr, state, wall.@ref.handle);
        using var host = CadSpdsNative.Bind(target, plan.Model, state, id => id.GetObjectOfType<McPTWall>());
        host.TryModify((uint)McDbObject.ObjChangesType.Geom);
        string? created = null;
        if (edit is SpdsNewOpening insert) created = AddOpening(insert, host, wall);
        if (edit is SpdsEndpoints endpoints)
        {
            // A linked object's insertion setter projects onto the old host until it regenerates.
            foreach (var jamb in plan.Openings!)
            {
                var (child, _) = CadSpdsNative.EditableEntity(tr, state, jamb.Before.@ref.handle);
                using var opening = CadSpdsNative.Bind(child, plan.Model, state, CadSpdsNative.Opening);
                opening.TryModify((uint)McDbObject.ObjChangesType.Geom);
                opening.WallID = McObjectId.Null;
                RequireNative(opening.DbEntity.Update(), "Could not release the former host geometry.");
            }
            host.StartPoint = new Point(endpoints.Start.X, endpoints.Start.Y, wall.baseline[2]);
            host.EndPoint = new Point(endpoints.End.X, endpoints.End.Y, wall.baseline[5]);
            RequireNative(host.DbEntity.Update(), "Wall repositioning failed.");
            foreach (var jamb in plan.Openings!)
            {
                var (child, _) = CadSpdsNative.EditableEntity(tr, state, jamb.Before.@ref.handle);
                using var opening = CadSpdsNative.Bind(child, plan.Model, state, CadSpdsNative.Opening);
                opening.TryModify((uint)McDbObject.ObjChangesType.Geom);
                opening.Angle = Heading(wall, jamb.Direction);
                opening.InsertPoint = OnCenter(wall, jamb.Station);
                opening.WallID = host.ID;
                if (!host.SubObjects.Contains(opening.ID)) host.SubObjects.Add(opening.ID, 0);
                RequireNative(opening.DbEntity.Update(), "Attached opening regeneration failed.");
            }
        }
        RequireNative(host.DbEntity.Update(), "Host regeneration failed.");
        return created;
    }

    private static ModifiedEntities VerifyNative(ModifyArguments args, SpdsNativeEdit edit, NativePlan plan,
        string? created, DocumentState state, Db.Transaction tr, Action cancel)
    {
        EntityRef Ref(string handle) => new(args.BridgeId, state.Id, handle);
        var modified = new List<EntityRef>();
        if (edit is SpdsErase)
            RequireNative(plan.Erased.IsErased, "The selected object was not erased.", "SPDS_ERASE_READBACK");
        if (edit is SpdsNoteEdit note)
        {
            var (target, _) = CadSpdsNative.EditableEntity(tr, state, note.Handle);
            using var value = CadSpdsNative.Bind(target, plan.Model, state, Note);
            VerifyNote(plan.Note!, ObserveNote(target, value, state, args.BridgeId, cancel), note);
            modified.Add(Ref(note.Handle));
        }
        string? handle = edit is SpdsNewWall ? created : plan.Wall?.@ref.handle;
        if (handle != null)
        {
            var (entity, _) = CadSpdsNative.EditableEntity(tr, state, handle);
            using var native = CadSpdsNative.Bind(entity, plan.Model, state, id => id.GetObjectOfType<McPTWall>());
            var after = ObserveWall(entity, native, state, args.BridgeId, cancel, tr);
            var axis = after.baseline;
            if (edit is SpdsNewWall wall)
            {
                RequireNative(Near(axis[0], wall.Start.X) && Near(axis[1], wall.Start.Y) && Near(axis[3], wall.End.X) &&
                    Near(axis[4], wall.End.Y) && Near(axis[2], 0) && Near(axis[5], 0) && Near(after.height, wall.Height) &&
                    Near(after.thickness, wall.Thickness) && after.materials is [var layer] && layer.name == wall.Material &&
                    Near(layer.width, wall.Thickness) && after.justification == "Center" && !after.is_arc &&
                    after.openings.Length == 0, "Created wall differs from the request.", "SPDS_WALL_READBACK");
                CheckWallContours(entity, axis, [after.length / 2], cancel, false);
            }
            else
            {
                var wanted = plan.Wall!;
                modified.Add(after.@ref);
                RequireNative(axis.Zip(wanted.baseline, Near).All(x => x) && Near(after.length, wanted.length) &&
                    SpdsAxisLabels.Token(after with { openings = wanted.openings, baseline = wanted.baseline, length = wanted.length }) ==
                    SpdsAxisLabels.Token(wanted) && after.openings.Length == wanted.openings.Length +
                        (edit is SpdsNewOpening ? 1 : edit is SpdsErase ? -1 : 0),
                    "The host or its dependencies changed unexpectedly.", "SPDS_WALL_READBACK");
                foreach (var jamb in plan.Openings!)
                {
                    var before = jamb.Before;
                    bool erased = edit is SpdsErase removal && removal.Handle == before.@ref.handle;
                    CheckWallContours(entity, axis, Samples(jamb.Start, before.width), cancel, !erased);
                    if (erased) continue;
                    var (child, _) = CadSpdsNative.EditableEntity(tr, state, before.@ref.handle);
                    using var opening = CadSpdsNative.Bind(child, plan.Model, state, CadSpdsNative.Opening);
                    var current = ObserveOpeningState(child, opening, state, tr, args.BridgeId, cancel, includeWall: false);
                    var expected = before;
                    if (edit is SpdsEndpoints)
                    {
                        var point = OnCenter(after, jamb.Station);
                        RequireNative(current.insertion.Zip(Coordinates(point), Near).All(x => x) &&
                            Near(Math.IEEERemainder(current.angle - Heading(after, jamb.Direction), 360), 0),
                            "The opening did not follow its station.", "SPDS_OPENING_READBACK");
                        expected = before with { angle = current.angle, insertion = current.insertion };
                        modified.Add(current.@ref);
                    }
                    RequireNative(SpdsAxisLabels.Token(current) == SpdsAxisLabels.Token(expected) &&
                        after.openings.Any(o => o.handle == current.@ref.handle && o.placement != null),
                        "An existing opening or its link changed.", "SPDS_OPENING_READBACK");
                }
                if (edit is SpdsNewOpening insert)
                {
                    var (child, _) = CadSpdsNative.EditableEntity(tr, state, created!);
                    using var opening = CadSpdsNative.Bind(child, plan.Model, state, CadSpdsNative.Opening);
                    var result = ObserveOpeningState(child, opening, state, tr, args.BridgeId, cancel);
                    var template = CatalogField(ObserveCatalog(opening, result, cancel), "template_name").value as string;
                    RequireNative(result.wall_handle == handle && after.openings.Any(o => o.handle == created && o.placement != null) &&
                        result.kind == (insert.Kind == "window" ? "window" : "door") && (template == PassageTemplate) == (insert.Kind == "passage") &&
                        Near(result.width, insert.Width) && Near(result.height, insert.Height) && Near(result.length, after.thickness) &&
                        (insert.Kind != "window" || Near(result.sill_height, insert.Sill)) &&
                        result.insertion.Zip(Coordinates(OnCenter(after, insert.Start)), Near).All(x => x),
                        "Opening size, template, position or link mismatch.", "SPDS_OPENING_READBACK");
                    CheckWallContours(entity, axis, Samples(insert.Start, insert.Width), cancel, true);
                }
            }
        }
        return new(args.OperationId, "committed", false, modified.ToArray(), edit is SpdsErase erase ? [Ref(erase.Handle)] : [],
            created == null ? [] : [Ref(created)], [], "not_guaranteed");
    }

    private static Result ExecuteNative(ModifyArguments args, SpdsNativeEdit edit, DocumentState state, WriteJob job, ReadContext context)
    {
        bool started = false;
        string? created = null;
        Result Fail(Exception error)
        {
            if (job.CommittedResult is { } committed) return committed;
            string cause = (error as DomainException)?.Error.code ?? (error is OperationCanceledException ? "CANCELLED" : "SPDS_UPDATE_FAILED");
            return job.Error(started ? "WRITE_OUTCOME_UNKNOWN" : cause,
                started ? "Inspect affected objects and their dependencies before retrying." : error.Message,
                started ? "unknown" : "not_started", context, new { cause, created, details = (error as DomainException)?.Error.details }) with
            { warnings = started ? [WriteRecovery.Warning] : [] };
        }
        try
        {
            CadSpdsNative.RequireRuntime();
            var transactions = state.Document.Database.TransactionManager;
            NativePlan plan;
            using (var tr = transactions.StartTransaction())
                plan = PrepareNative(args, edit, state, tr, job.CheckCancellation);
            using (var undo = new McUndoPoint(false))
            {
                undo.Start();
                try
                {
                    using var tr = transactions.StartTransaction();
                    job.CheckCancellation();
                    started = true;
                    created = ApplyNative(edit, plan, state, tr);
                    tr.Commit();
                }
                finally { undo.Stop(); }
            }
            job.BeginCommit();
            return NativePostCommandVerification422.Defer(job, () =>
            {
                using var tr = transactions.StartTransaction();
                var result = VerifyNative(args, edit, plan, created, state, tr, job.CheckCancellation);
                var receipt = Result.Ok(job.OriginalRequestId, result, context, WriteRecovery.Warning);
                job.RecordCommit(receipt);
                return receipt;
            }, Fail);
        }
        catch (Exception error) { return Fail(error); }
    }
}
