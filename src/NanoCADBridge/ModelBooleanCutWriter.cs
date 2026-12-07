using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Multicad;
using Multicad.DatabaseServices;
using Multicad.DatabaseServices.Constraints;
using Multicad.Mc3D;
using NanoCAD.Contracts;
using NanoCAD.Ipc;
using Db = Teigha.DatabaseServices;

namespace NanoCADBridge;

internal static class ModelBooleanCutWriter
{
    private sealed record Operand(Mc3dSolid Body, Db.ObjectId Representation, McObjectId[] History, double Volume);
    private sealed record Observation(EntityRef Result, McObjectId Owner, double Volume, EntityRef[] Modified, EntityRef[] Erased);

    private static void Need([DoesNotReturnIf(false)] bool ok, string code, string message)
    {
        if (!ok) throw new DomainException(code, message);
    }

    private static Operand ReadOperand(string handle, string anchor, DocumentState state, Db.Transaction tx, Action? cancel)
    {
        var db = state.Document.Database;
        var model = ((Db.BlockTable)tx.GetObject(db.BlockTableId, Db.OpenMode.ForRead))[Db.BlockTableRecord.ModelSpace];
        Need(db.CurrentSpaceId == model, "OUT_OF_SCOPE", "Activate Model Space before composing construction bodies.");
        var id = CadStructureWriter.Find(db, handle);
        var entity = tx.GetObject(id, Db.OpenMode.ForRead) as Db.Solid3d;
        Need(entity != null && entity.GetType() == typeof(Db.Solid3d) && !entity.IsNull && entity.OwnerId == model,
            "UNSUPPORTED_ENTITY_TYPE", "Select two nonempty top-level solid representations.");
        var layer = (Db.LayerTableRecord)tx.GetObject(entity.LayerId, Db.OpenMode.ForRead);
        Need(!layer.IsLocked && !layer.IsFrozen && !layer.IsOff && !layer.IsDependent, "LAYER_UNAVAILABLE", "An operand layer is unavailable.");
        var doc = McDocument.ActiveDocument;
        Need(doc != null && state.Document.IsNamedDrawing && !string.IsNullOrEmpty(doc.Path) &&
            string.Equals(Path.GetFullPath(doc.Path), Path.GetFullPath(state.Document.Name), StringComparison.OrdinalIgnoreCase),
            "DOCUMENT_CONTEXT_MISMATCH", "Both construction bodies must be in the active named drawing.");
        var native = McObjectId.FromHandle(id.Handle.Value, doc.ID);
        var body = native.GetObjectOfType<Mc3dSolid>();
        Need(body != null && body.ID == native && native.QueryObjectType() != typeof(Mc3dAlienSolid),
            "UNSUPPORTED_ENTITY_TYPE", "An operand must have editable native construction history.");
        Need(ModelHistoryEditGuard.CurrentRepresentation(body, state, tx, cancel) == id && body.HostBooleanFeatureID.IsNull,
            "OBJECT_IDENTITY_MISMATCH", "Select the current representation of an independent construction body.");
        Need(body.LastPartItemID.ToString().Equals(anchor, StringComparison.OrdinalIgnoreCase),
            "PRECONDITION_FAILED", "An operand's history changed. Read both current last_item_id values.");
        var history = ModelInventoryBudget.History(body, cancel).ToArray();
        Need(history.Contains(body.LastPartItemID) && body.Status.ToString() == "Ok" && !body.IsSuppressed,
            "HISTORY_UNAVAILABLE", "Both operands must have healthy editable history.");
        var followers = ModelViewFollowers.Resolve(body, history, cancel, includeStandalone: true);
        Need(!followers.HasFollowers, "MODEL_HAS_EXTERNAL_DEPENDENTS", "Combining a body with linked sheet views requires preserving their existing source.");
        return new(body, id, history, ModelFeatureOracle.Read(entity).Volume);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void Preflight(ModifyArguments args, DocumentState state, Db.Transaction tx, Action? cancel)
    {
        var spec = (ModelBooleanCutSpec)args.Operations.Single();
        var target = ReadOperand(spec.Handles[0], spec.TargetLast, state, tx, cancel);
        var tool = ReadOperand(spec.Handles[1], spec.ToolLast, state, tx, cancel);
        Need(target.Body.ID != tool.Body.ID, "INVALID_ARGUMENT", "The target and tool must be distinct construction bodies.");
    }

    internal static object? Parameters(McObjectId id)
    {
        var feature = id.GetObjectOfType<BooleanFeature>();
        if (feature == null) return null;
        return new
        {
            kind = "boolean_feature",
            operation = feature.Operation.ToString(),
            first_body_id = feature.FirstItem.ToString(),
            other_body_ids = feature.GetOtherItems()?.Select(item => item.ToString()).ToArray()
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static Result Execute(ModifyArguments args, DocumentState state, WriteJob job, ReadContext context)
    {
        var spec = (ModelBooleanCutSpec)args.Operations.Single();
        McUndoPoint? tracker = null;
        Operand? target = null, tool = null;
        BooleanFeature? feature = null;
        bool started = false;
        string stage = "resolve_operands";
        void Close()
        {
            var current = tracker; tracker = null;
            if (current == null) return;
            try { current.Stop(); } finally { current.Dispose(); }
        }
        try
        {
            using (var tx = state.Document.Database.TransactionManager.StartTransaction())
            {
                target = ReadOperand(spec.Handles[0], spec.TargetLast, state, tx, job.CheckCancellation);
                tool = ReadOperand(spec.Handles[1], spec.ToolLast, state, tx, job.CheckCancellation);
            }
            job.CheckCancellation();
            feature = new BooleanFeature();
            Need(feature.SetFirstItem(target.Body.ID, true), "OPERATION_NOT_APPLICABLE", "The native Boolean feature rejected the first operand.");
            tracker = new McUndoPoint(false);
            tracker.Start();
            started = true;
            stage = "set_first_operand";
            Need(feature.SetFirstItem(target.Body.ID, false), "MODEL_UPDATE_FAILED", "The native Boolean feature rejected the target.");
            stage = "add_tool_operand";
            Need(feature.AddOtherItem(tool.Body.ID, true) && feature.AddOtherItem(tool.Body.ID, false),
                "MODEL_UPDATE_FAILED", "The native Boolean feature rejected the cutter.");
            feature.Operation = BoolOperType.Cut;
            stage = "insert_boolean_feature";
            Need(feature.DbEntity.AddToCurrentDocument(), "MODEL_UPDATE_FAILED", "nanoCAD did not insert the Boolean feature.");
            stage = "update";
            McObjectManager.UpdateAll();
            stage = "verify_feature";
            Observation Verify()
            {
                job.CheckCancellation();
                var stored = feature.ID.GetObjectOfType<BooleanFeature>();
                Need(stored != null && stored.ID == feature.ID && !stored.IsSuppressed && stored.Status.ToString() == "Ok" &&
                    stored.Operation == BoolOperType.Cut && stored.FirstItem == target.Body.ID &&
                    stored.GetOtherItems() is { Count: 1 } others && others[0] == tool.Body.ID,
                    "MODEL_STATE_UNAVAILABLE", "The stored feature did not retain the requested cut and exact ordered operands.");
                var result = stored.HostSolidID.GetObjectOfType<Mc3dSolid>();
                Need(result != null && result.ID == stored.HostSolidID && ModelInventoryBudget.History(result, job.CheckCancellation).Contains(stored.ID),
                    "MODEL_STATE_UNAVAILABLE", "The native Boolean feature has no verified result body.");
                foreach (var operand in new[] { target, tool })
                {
                    var retained = ModelInventoryBudget.History(operand.Body, job.CheckCancellation).ToHashSet();
                    Need(operand.History.All(retained.Contains), "MODEL_STATE_UNAVAILABLE", "Original operand construction items are missing.");
                }
                using var tx = state.Document.Database.TransactionManager.StartTransaction();
                var solidId = ModelHistoryEditGuard.CurrentRepresentation(result, state, tx, job.CheckCancellation);
                var measured = ModelFeatureOracle.Read((Db.Solid3d)tx.GetObject(solidId, Db.OpenMode.ForRead));
                EntityRef Ref(Db.ObjectId entity) => new(args.BridgeId, args.DocumentId, Validation.NormalizeHandle(entity.Handle.ToString()));
                var resultRef = Ref(solidId);
                var modified = new HashSet<EntityRef> { resultRef };
                var erased = new List<EntityRef>();
                foreach (var operand in new[] { target, tool })
                {
                    var source = operand.Representation;
                    if (source.IsErased || source.IsEffectivelyErased) erased.Add(Ref(source));
                    else if (McObjectId.FromHandle(source.Handle.Value, McDocument.ActiveDocument.ID) == operand.Body.ID)
                        modified.Add(Ref(source));
                }
                return new(resultRef, result.ID, measured.Volume, modified.ToArray(), erased.ToArray());
            }
            var observed = Verify();
            job.CheckCancellation(); job.BeginCommit(); Close();
            observed = Verify();
            EntityRef Ref(string handle) => new(args.BridgeId, args.DocumentId, handle);
            var change = new ModelBooleanCutChange(Ref(spec.Handles[0]), Ref(spec.Handles[1]), observed.Result, feature.ID.ToString(),
                target.Body.ID.ToString(), tool.Body.ID.ToString(), observed.Owner.ToString(), target.Volume, observed.Volume);
            var result = new ModifiedEntities(args.OperationId, "committed", false, observed.Modified, observed.Erased, [], [], "not_guaranteed",
                model_boolean_cuts: [change]);
            var warnings = new List<string> { WriteRecovery.Warning };
            if (observed.Volume >= target.Volume) warnings.Add("MATERIAL_EFFECT_UNVERIFIED: Check the intersection and inspect the result cut before using it.");
            var receipt = Result.Ok(job.OriginalRequestId, result, context, warnings.ToArray());
            job.RecordCommit(receipt);
            return receipt;
        }
        catch (Exception error)
        {
            if (job.CommittedResult is { } committed) return committed;
            Exception? cleanup = null; try { Close(); } catch (Exception closeError) { cleanup = closeError; }
            bool unknown = started || cleanup != null;
            string cause = error is DomainException domain ? domain.Error.code : error is OperationCanceledException ? "CANCELLED" : "MODEL_BOOLEAN_FAILED";
            return job.Error(unknown ? "WRITE_OUTCOME_UNKNOWN" : cause, unknown ? "The Boolean cut could not be verified. Inspect both operand histories and the result before another write." : error.Message,
                unknown ? "unknown" : "not_started", context, new
                {
                    cause,
                    stage,
                    message = error.Message,
                    feature_id = feature?.ID.ToString(),
                    result_body_id = feature?.HostSolidID.ToString(),
                    target_body_id = target?.Body.ID.ToString(),
                    tool_body_id = tool?.Body.ID.ToString(),
                    cleanup_error = cleanup?.Message
                })
                with
            { warnings = [WriteRecovery.Warning] };
        }
    }
}
