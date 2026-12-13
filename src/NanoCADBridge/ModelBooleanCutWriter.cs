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
    private sealed record Operand(Mc3dSolid Body, Db.ObjectId Representation, McObjectId[] History, ModelFeatureOracle.Metrics Shape)
    {
        internal double Volume => Shape.Volume;
    }
    private sealed record Observation(EntityRef Result, McObjectId Owner, double Volume, EntityRef[] Modified, EntityRef[] Erased);

    private static void Need([DoesNotReturnIf(false)] bool ok, string code, string message)
    {
        if (!ok) throw new DomainException(code, message);
    }

    private static BoolOperType Mode(ModelBooleanFeatureSpec spec) => spec.Operation switch
    {
        "add_model_boolean_cut" => BoolOperType.Cut,
        "add_model_boolean_join" => BoolOperType.Join,
        "add_model_boolean_intersect" => BoolOperType.Intersect,
        _ => throw new DomainException("INVALID_ARGUMENT", "Unknown native Boolean operation.")
    };

    private static (Mc3dSolid Body, Db.Solid3d Entity) ResolveOperand(
        string handle, string anchor, DocumentState state, Db.Transaction tx, Action? cancel)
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
        return (body, entity);
    }

    private static Operand Inspect(Mc3dSolid body, Db.Solid3d entity, Action? cancel)
    {
        var history = ModelInventoryBudget.History(body, cancel).ToArray();
        Need(history.Contains(body.LastPartItemID) && body.Status.ToString() == "Ok" && !body.IsSuppressed,
            "HISTORY_UNAVAILABLE", "Both operands must have healthy editable history.");
        var followers = ModelViewFollowers.Resolve(body, history, cancel);
        Need(!followers.HasFollowers, "MODEL_HAS_EXTERNAL_DEPENDENTS", "Combining a body with linked sheet views requires preserving their existing source.");
        return new(body, entity.ObjectId, history, ModelFeatureOracle.Read(entity));
    }

    private static (Operand Target, Operand Tool) InspectPair(ModelBooleanFeatureSpec spec, DocumentState state,
        Db.Transaction tx, Action? cancel, Action<string>? warn)
    {
        var target = ResolveOperand(spec.Handles[0], spec.TargetLast, state, tx, cancel);
        var tool = ResolveOperand(spec.Handles[1], spec.ToolLast, state, tx, cancel);
        Need(target.Body.ID != tool.Body.ID, "INVALID_ARGUMENT", "The target and tool must be distinct construction bodies.");
        var first = Inspect(target.Body, target.Entity, cancel);
        var second = Inspect(tool.Body, tool.Entity, cancel);
        if (Mode(spec) != BoolOperType.Cut)
        {
            // Contact alone cannot produce an intersection solid. A union can
            // still be valid when there is no shared volume.
            var a = first.Shape;
            var b = second.Shape;
            bool possible = a.Min.X < b.Max.X && a.Max.X > b.Min.X &&
                a.Min.Y < b.Max.Y && a.Max.Y > b.Min.Y && a.Min.Z < b.Max.Z && a.Max.Z > b.Min.Z;
            cancel?.Invoke();
            if (Mode(spec) == BoolOperType.Intersect)
                Need(possible && target.Entity.CheckInterference(tool.Entity), "EMPTY_SOLID_RESULT",
                    "The selected bodies have no observed common solid material. Touching faces alone do not form an intersection solid.");
            else if (!possible)
                warn?.Invoke("JOIN_CONNECTIVITY_UNVERIFIED: The operand bounds have no common volume. Inspect contact and connected regions after the join.");
        }
        var membership = ModelStandaloneViewFollowers353.CheckSources(first.Body, second.Body, tx, cancel ?? (() => { }));
        Need(membership != ViewMembership.Present, "MODEL_HAS_EXTERNAL_DEPENDENTS",
            "Combining a body with linked sheet views requires preserving their existing source.");
        if (membership == ViewMembership.Unknown) warn?.Invoke(ModelStandaloneViewFollowers353.SelectorWarning);
        return (first, second);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void Preflight(ModifyArguments args, DocumentState state, Db.Transaction tx, Action? cancel,
        bool admissionOnly, Action<string>? warn)
    {
        var spec = (ModelBooleanFeatureSpec)args.Operations.Single();
        if (!admissionOnly) { InspectPair(spec, state, tx, cancel, warn); return; }
        var target = ResolveOperand(spec.Handles[0], spec.TargetLast, state, tx, cancel);
        var tool = ResolveOperand(spec.Handles[1], spec.ToolLast, state, tx, cancel);
        Need(target.Body.ID != tool.Body.ID, "INVALID_ARGUMENT", "The target and tool must be distinct construction bodies.");
    }

    internal static object? Parameters(McObjectId id, bool inspectOperands, Action cancel)
    {
        var feature = id.GetObjectOfType<BooleanFeature>();
        if (feature == null) return null;
        var first = feature.FirstItem;
        var others = feature.GetOtherItems()?.ToArray();
        if (inspectOperands && others != null)
        {
            // GetPartContents(false) on the result excludes the input bodies.
            // Follow actual Boolean links only on an explicit focused read.
            object InspectHistory(McObjectId operand)
            {
                cancel();
                var body = operand.GetObjectOfType<Mc3dSolid>();
                if (body == null || body.ID != operand)
                    return new { body_id = operand.ToString(), unavailable_reason = "operand_body_unavailable" };
                var items = body.GetPartContents(false);
                if (items == null) return new { body_id = operand.ToString(), unavailable_reason = "operand_history_unavailable" };
                ModelInventoryBudget.Ids(items, cancel);
                return new
                {
                    body_id = operand.ToString(),
                    status = body.Status.ToString(),
                    host_boolean_feature_id = ModelDatumPlaneState353.Id(body.HostBooleanFeatureID),
                    last_item_id = ModelDatumPlaneState353.Id(body.LastPartItemID),
                    item_ids = items.Select(item => item.ToString()).ToArray()
                };
            }
            return new
            {
                kind = "boolean_feature",
                operation = feature.Operation.ToString(),
                first_body_id = first.ToString(),
                other_body_ids = others.Select(item => item.ToString()).ToArray(),
                operand_histories = others.Prepend(first).Select(InspectHistory).ToArray()
            };
        }
        return new
        {
            kind = "boolean_feature",
            operation = feature.Operation.ToString(),
            first_body_id = first.ToString(),
            other_body_ids = others?.Select(item => item.ToString()).ToArray()
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static Result Execute(ModifyArguments args, DocumentState state, WriteJob job, ReadContext context)
    {
        var spec = (ModelBooleanFeatureSpec)args.Operations.Single();
        McUndoPoint? tracker = null;
        var mode = Mode(spec);
        Operand? target = null, tool = null;
        BooleanFeature? feature = null;
        bool started = false;
        string stage = "resolve_operands";
        var warnings = new List<string> { WriteRecovery.Warning };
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
                (target, tool) = InspectPair(spec, state, tx, job.CheckCancellation, warnings.Add);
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
                "MODEL_UPDATE_FAILED", "The native Boolean feature rejected the second operand.");
            feature.Operation = mode;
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
                    stored.Operation == mode && stored.FirstItem == target.Body.ID &&
                    stored.GetOtherItems() is { Count: 1 } others && others[0] == tool.Body.ID,
                    "MODEL_STATE_UNAVAILABLE", "The stored feature did not retain the requested Boolean operation and exact ordered operands.");
                var result = stored.HostSolidID.GetObjectOfType<Mc3dSolid>();
                Need(result != null && result.ID == stored.HostSolidID && result.Status.ToString() == "Ok" && !result.IsSuppressed &&
                    ModelInventoryBudget.History(result, job.CheckCancellation).Contains(stored.ID),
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
            var result = new ModifiedEntities(args.OperationId, "committed", false, observed.Modified, observed.Erased, [], [], "not_guaranteed");
            if (mode == BoolOperType.Cut)
            {
                result = result with
                {
                    model_boolean_cuts = [new(Ref(spec.Handles[0]), Ref(spec.Handles[1]), observed.Result, feature.ID.ToString(),
                    target.Body.ID.ToString(), tool.Body.ID.ToString(), observed.Owner.ToString(), target.Volume, observed.Volume)]
                };
                if (observed.Volume >= target.Volume) warnings.Add("MATERIAL_EFFECT_UNVERIFIED: Check the intersection and inspect the result cut before using it.");
            }
            else
            {
                result = result with
                {
                    model_boolean_features = [new(mode.ToString(), Ref(spec.Handles[0]), Ref(spec.Handles[1]), observed.Result,
                    feature.ID.ToString(), target.Body.ID.ToString(), tool.Body.ID.ToString(), observed.Owner.ToString(), target.Volume, tool.Volume, observed.Volume)]
                };
                if (mode == BoolOperType.Join
                    ? observed.Volume < Math.Max(target.Volume, tool.Volume) || observed.Volume > target.Volume + tool.Volume
                    : observed.Volume > Math.Min(target.Volume, tool.Volume))
                    warnings.Add("MATERIAL_EFFECT_UNVERIFIED: Measured volumes disagree with the Boolean bounds. Inspect the material in sections before using the result.");
            }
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
            return job.Error(unknown ? "WRITE_OUTCOME_UNKNOWN" : cause, unknown ? "The Boolean feature could not be verified. Inspect both operand histories and the result before another write." : error.Message,
                unknown ? "unknown" : "not_started", context, new
                {
                    cause,
                    operation = mode.ToString(),
                    stage,
                    message = error.Message,
                    feature_id = feature?.ID.ToString(),
                    result_body_id = feature?.HostSolidID.ToString(),
                    target_body_id = target?.Body.ID.ToString(),
                    tool_body_id = tool?.Body.ID.ToString(),
                    cleanup_error = cleanup?.Message
                })
                with
            { warnings = warnings.ToArray() };
        }
    }
}
