using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using NanoCAD.Contracts;
using NanoCAD.Ipc;
using Teigha.DatabaseServices;
using Teigha.Geometry;

namespace NanoCADBridge;

// The original body and curves stay open for read. Native projection can yield
// several distinct results for the same source, including the opposite side.
internal static class CadSolidProjection
{
    private const string Scope = "SOLID_PROJECTION: All native results are independent curves. The projection direction can produce hits on both sides. No nearest-face selection, imprint or persistent link was applied.";
    private sealed record Source(Curve Curve, SolidImprintCurve393 Input, CadSolidFacePath389.State Before);
    private sealed record Binding(SolidProjectionEdit Edit, Solid3d Body, EntityRef Target, JsonElement Root,
        ObjectId Model, LayerTableRecord Layer, Source[] Sources);
    private sealed record Piece(Curve Curve, JsonElement Shape);

    internal static bool Handles(ModifyArguments args) => args.Operations.Any(op => op is SolidProjectionEdit);

    private static void Require([DoesNotReturnIf(false)] bool ok, string code, string message)
    {
        if (!ok) throw new DomainException(code, message);
    }

    private static bool Live(ObjectId id) => !id.IsNull && id.IsValid && !id.IsErased && !id.IsEffectivelyErased;

    private static string Snapshot(Solid3d body, EntityRef target, Action cancel)
        => Wire.Element(SolidTopologyReader.Capture(body, target, CancellationToken.None, cancel))
            .GetProperty("snapshot_token").GetString()!;

    private static Binding Resolve(ModifyArguments args, Database db, Transaction tr, Action cancel)
    {
        Require(args.Operations is [SolidProjectionEdit], "INVALID_ARGUMENT", "Project curves in a separate request.");
        WriteSpace.Check(args);
        Require(args.TargetSpace == "model", "OUT_OF_SCOPE", "Solid projection requires Model Space.");
        var edit = (SolidProjectionEdit)args.Operations[0];
        var model = CadWriteSpace.Resolve(db, tr, "model");
        var table = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
        Require(table.Has(edit.Layer) && Live(table[edit.Layer]), "LAYER_UNAVAILABLE", "The projection layer does not exist.");
        var layer = (LayerTableRecord)tr.GetObject(table[edit.Layer], OpenMode.ForRead);
        Require(layer.OwnerId == db.LayerTableId && !layer.IsDependent && !layer.IsLocked && !layer.IsFrozen && !layer.IsOff,
            "LAYER_UNAVAILABLE", "Choose a local, unlocked, visible and thawed destination layer.");

        cancel();
        var id = CadStructureWriter.Find(db, edit.Handles[0]);
        Require(Live(id), "OBJECT_NOT_FOUND", "The projection target is unavailable.");
        var body = tr.GetObject(id, OpenMode.ForRead) as Solid3d;
        Require(body != null && body.GetType() == typeof(Solid3d) && body.ObjectId == id && body.OwnerId == model &&
            body.Database?.UnmanagedObject == db.UnmanagedObject && body.UnmanagedObject != IntPtr.Zero,
            "OUT_OF_SCOPE", "Select one top-level direct Solid3d in the current Model Space.");
        CadSolidEditor.CheckSource(body, db, cancel);
        var target = new EntityRef(args.BridgeId, args.DocumentId, edit.Handles[0]);
        Require(Snapshot(body, target, cancel) == edit.TopologyToken, "STALE_TOPOLOGY",
            "Read the current target snapshot_token with inspect_solid_topology before projecting.");
        var root = CadSolidStockEditor353.RootState(body, cancel);
        var sources = new List<Source>();
        var budget = new SerializedCapacity357(cancel: cancel);
        budget.Add(root);
        foreach (var input in edit.SourceCurves)
        {
            cancel();
            var sourceId = CadStructureWriter.Find(db, input.Handle);
            Require(Live(sourceId), "OBJECT_NOT_FOUND", "A projection source is unavailable.");
            var entity = tr.GetObject(sourceId, OpenMode.ForRead) as Entity;
            Require(entity != null && entity.ObjectId == sourceId, "OUT_OF_SCOPE", "Select a resident source curve.");
            var curve = CadSolidFacePath389.CheckPath(entity, db, model, cancel, "Solid projection");
            CadRetainedSolidPath392.RequireCurrentToken(curve, input.CurveToken, cancel);
            var before = CadSolidFacePath389.Capture(curve, cancel);
            budget.Add(before);
            sources.Add(new(curve, input, before));
        }
        return new(edit, body, target, root, model, layer, sources.ToArray());
    }

    internal static void Preflight(ModifyArguments args, DocumentState state, Transaction tr, Action? cancel)
        => Resolve(args, state.Document.Database, tr, cancel ?? (() => { }));

    private static void CheckOriginals(Binding binding, Database db, Action cancel)
    {
        var body = binding.Body;
        Require(Live(body.ObjectId) && body.OwnerId == binding.Model && body.Database?.UnmanagedObject == db.UnmanagedObject &&
            ModelParameterSnapshot.Equivalent(binding.Root, CadSolidStockEditor353.RootState(body, cancel)) &&
            Snapshot(body, binding.Target, cancel) == binding.Edit.TopologyToken,
            "PROJECTION_SOURCE_CHANGED", "The retained solid's identity, root state or topology changed.");
        foreach (var source in binding.Sources)
        {
            cancel();
            var curve = CadSolidFacePath389.CheckPath(source.Curve, db, binding.Model, cancel, "Solid projection");
            var current = CadSolidFacePath389.Capture(curve, cancel);
            Require(ModelParameterSnapshot.Equivalent(source.Before.Shape, current.Shape) &&
                ModelParameterSnapshot.Equivalent(source.Before.Metadata, current.Metadata) &&
                ModelParameterSnapshot.Equivalent(source.Before.Display, current.Display), "PROJECTION_SOURCE_CHANGED",
                "A retained source curve changed its identity, observed geometry, display or metadata.");
        }
    }

    // Entity[] does not own the native wrappers. Account for the whole array
    // before checking types, budgets or cancellation so later returns cannot leak.
    private sealed class Ownership
    {
        private readonly Dictionary<IntPtr, Entity> _known = new();
        private readonly List<Entity> _owned = new();

        internal void Borrow(Entity item) => Require(_known.TryAdd(item.UnmanagedObject, item),
            "INVALID_PROJECTION_OWNERSHIP", "The projection inputs share a native object.");

        internal void Adopt(Entity? item)
        {
            Require(item != null && item.UnmanagedObject != IntPtr.Zero, "INVALID_PROJECTION_OWNERSHIP",
                "Native projection returned an empty wrapper.");
            if (_known.TryGetValue(item.UnmanagedObject, out var other))
            {
                if (!ReferenceEquals(item, other)) GC.SuppressFinalize(item);
                throw new DomainException("INVALID_PROJECTION_OWNERSHIP", "Native projection returned a source or duplicate wrapper.");
            }
            Require(item.ObjectId.IsNull && item.OwnerId.IsNull, "INVALID_PROJECTION_OWNERSHIP",
                "A native projection result is already owned. It cannot be adopted.");
            _known.Add(item.UnmanagedObject, item);
            _owned.Add(item);
        }

        internal void AdoptAll(Entity[] items)
        {
            System.Exception? failure = null;
            foreach (var item in items)
                try { Adopt(item); }
                catch (System.Exception error) { failure ??= error; }
            if (failure != null) throw failure;
        }

        internal void Release(ref System.Exception? failure)
        {
            for (int index = _owned.Count - 1; index >= 0; index--)
                try { _owned[index].Dispose(); }
                catch (System.Exception error) { failure ??= error; }
        }
    }

    private static void CheckIndependent(Curve curve)
    {
        using var links = curve.GetPersistentReactorIds();
        using var xdata = curve.XData;
        Require(!curve.HasFields && curve.ExtensionDictionary.IsNull && links.Count == 0 &&
            (xdata == null || xdata.AsArray().Length == 0), "UNSUPPORTED_PROJECTION_RESULT",
            "The native result has fields, reactor links or owned data. These cannot be silently removed.");
    }

    private static Piece[] Project(Source source, Solid3d body, Vector3d direction, ObjectId layer,
        Ownership ownership, SerializedCapacity357 budget, Action cancel, List<string> warnings)
    {
        cancel();
        var copy = (Curve)CadContourBudget344.Detached(source.Curve);
        ownership.Adopt(copy);
        CadCurveCopyGeometry417.Require(source.Before.Shape, CadRetainedSolidPath392.StableShape(copy, cancel),
            source.Curve is Spline && copy is Spline, ModelParameterSnapshot.Equivalent,
            "NATIVE_PATH_CLONE_MISMATCH", "The detached projection input changed its native geometry.",
            "solid_projection_source", cancel, warnings);
        cancel();
        var returned = body.ProjectOnToSolid(copy, direction);
        Require(returned != null && returned.Length != 0, "NO_PROJECTION_RESULT",
            "No curves were returned for a projection source. Check the source, target and WCS direction.");
        ownership.AdoptAll(returned);
        var pieces = new List<Piece>();
        foreach (var item in returned)
        {
            cancel();
            if (item is not Curve curve || !CadRetainedSolidPath392.Supported(curve))
                throw new DomainException("UNSUPPORTED_PROJECTION_RESULT", "A projected object is not an inspectable native curve.",
                    false, new { runtime_type = item.GetType().FullName });
            CheckIndependent(curve);
            curve.LayerId = layer;
            var shape = CadRetainedSolidPath392.StableShape(curve, cancel);
            Require(shape.GetProperty("end_parameter").GetDouble() > shape.GetProperty("start_parameter").GetDouble(),
                "INVALID_PROJECTION_GEOMETRY", "A projected curve has no positive parameter span.");
            budget.Add(shape);
            pieces.Add(new(curve, shape));
        }
        return pieces.ToArray();
    }

    private static Result Receipt(ModifyArguments args, Binding binding, Piece[][] groups, bool preview,
        WriteJob job, ReadContext context, List<string> warnings)
    {
        EntityRef Ref(string handle) => new(args.BridgeId, args.DocumentId, handle);
        var sources = new SolidProjectionSource[groups.Length];
        var created = new List<EntityRef>();
        for (int index = 0; index < groups.Length; index++)
        {
            job.CheckCancellation();
            var input = binding.Sources[index].Input;
            var references = groups[index].Select(piece => Ref(preview ? "FFFFFFFFFFFFFFFF" :
                Validation.NormalizeHandle(piece.Curve.Handle.ToString()))).ToArray();
            created.AddRange(references);
            sources[index] = new(Ref(input.Handle), input.CurveToken, references);
        }
        var d = binding.Edit.Direction;
        var change = new SolidProjectionChange(0, binding.Target, [d.X, d.Y, d.Z], binding.Layer.Name, sources);
        var result = Result.Ok(job.OriginalRequestId, new ModifiedEntities(args.OperationId, "committed", false,
            [], [], created.ToArray(), [], "not_guaranteed", solid_projection_changes: [change]), context, warnings.ToArray());
        SerializedCapacity357.Check(result, Wire.PayloadBudget - 16384, job.CheckCancellation);
        return result;
    }

    internal static Result Execute(ModifyArguments args, DocumentState state, WriteJob job, ReadContext context, JsonLog log)
    {
        var db = state.Document.Database;
        var warnings = new List<string> { WriteRecovery.Warning, Scope };
        var ownership = new Ownership();
        Transaction? tr = null;
        System.Exception? failure = null, cleanup = null;
        string stage = "resolve", sourceHandle = "";
        bool started = false;
        try
        {
            tr = db.TransactionManager.StartTransaction();
            var binding = Resolve(args, db, tr, job.CheckCancellation);
            ownership.Borrow(binding.Body);
            foreach (var source in binding.Sources) ownership.Borrow(source.Curve);
            stage = "detached_projection";
            var copy = (Solid3d)CadContourBudget344.Detached(binding.Body);
            ownership.Adopt(copy);
            CadSolidEditor.CheckGeometry(copy, job.CheckCancellation);
            var d = binding.Edit.Direction;
            var direction = new Vector3d(d.X, d.Y, d.Z);
            var groups = new Piece[binding.Sources.Length][];
            var budget = new SerializedCapacity357(cancel: job.CheckCancellation);
            for (int index = 0; index < groups.Length; index++)
            {
                var source = binding.Sources[index];
                sourceHandle = source.Input.Handle;
                groups[index] = Project(source, copy, direction, binding.Layer.ObjectId, ownership, budget,
                    job.CheckCancellation, warnings);
            }
            sourceHandle = "";
            stage = "before_append";
            CheckOriginals(binding, db, job.CheckCancellation);
            _ = Receipt(args, binding, groups, true, job, context, warnings);
            var space = (BlockTableRecord)tr.GetObject(binding.Model, OpenMode.ForWrite);
            var ids = new HashSet<ObjectId>();
            stage = "append";
            foreach (var group in groups)
                foreach (var piece in group)
                {
                    job.CheckCancellation();
                    started = true;
                    var curve = piece.Curve;
                    var id = space.AppendEntity(curve);
                    tr.AddNewlyCreatedDBObject(curve, true);
                    Require(Live(id) && ids.Add(id) && id == curve.ObjectId && curve.OwnerId == binding.Model &&
                        curve.Database?.UnmanagedObject == db.UnmanagedObject && curve.LayerId == binding.Layer.ObjectId,
                        "INVALID_PROJECTION_OWNERSHIP", "An appended curve has an unexpected identity, layer or owner.");
                    CheckIndependent(curve);
                    CadCurveCopyGeometry417.Require(piece.Shape, CadRetainedSolidPath392.StableShape(curve, job.CheckCancellation),
                        curve is Spline, ModelParameterSnapshot.Equivalent, "INVALID_PROJECTION_GEOMETRY",
                        "A projected curve changed its native geometry on append.", "solid_projection_result", job.CheckCancellation);
                }
            stage = "verify";
            CheckOriginals(binding, db, job.CheckCancellation);
            var result = Receipt(args, binding, groups, false, job, context, warnings);
            stage = "commit";
            job.BeginCommit();
            tr.Commit();
            job.RecordCommit(result);
        }
        catch (System.Exception error)
        {
            failure = error;
            if (error is DomainException changed && changed.Error.code == "PROJECTION_SOURCE_CHANGED") started = true;
        }
        finally
        {
            try { tr?.Dispose(); }
            catch (System.Exception error) { cleanup = error; }
            ownership.Release(ref cleanup);
        }
        if (job.CommittedResult is { } committed)
        {
            if (cleanup != null)
            {
                committed = committed with
                {
                    warnings = committed.warnings.Append(
                    "POST_COMMIT_CLEANUP_FAILED: Inspect the committed projection and original sources before further edits.").ToArray()
                };
                job.RecordCommit(committed);
            }
            return committed;
        }
        string code = failure is DomainException domain ? domain.Error.code :
            failure is OperationCanceledException ? "CANCELLED" : "NATIVE_PROJECTION_FAILED";
        bool unknown = started || cleanup != null;
        log.Write(job.Operation, job.OriginalRequestId, "write_checkpoint", transaction: stage, operationId: job.OperationId);
        return job.Error(unknown ? "WRITE_OUTCOME_UNKNOWN" : code,
            unknown ? "Projection may have changed the drawing. Inspect the target, source curves and destination layer before any further write. Do not repeat with a new operation_id." :
            failure is Teigha.Runtime.Exception && stage == "detached_projection" ?
            "The native projection failed before append. Check the source, direction and target intersection. A kernel error alone does not prove there is no hit." :
            failure?.Message ?? "Solid projection did not start.",
            unknown ? "unknown" : "not_started", context, new
            {
                cause = code,
                stage,
                source_handle = sourceHandle,
                native_error_status = failure is Teigha.Runtime.Exception native ? native.ErrorStatus.ToString() : null,
                native_details = failure is DomainException failed ? failed.Error.details : null,
                cleanup_error = cleanup?.GetType().FullName
            }) with
        { warnings = [WriteRecovery.Warning] };
    }
}
