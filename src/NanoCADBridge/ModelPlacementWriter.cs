using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Multicad;
using Multicad.DatabaseServices;
using Multicad.DatabaseServices.Constraints;
using Multicad.DatabaseServices.StandardObjects;
using Multicad.Mc3D;
using NanoCAD.Contracts;
using NanoCAD.Ipc;
using Db = Teigha.DatabaseServices;
using G = Multicad.Geometry;

namespace NanoCADBridge;

internal static class ModelPlacementWriter
{
    private static void Need(bool ok, string code, string message) { if (!ok) throw new DomainException(code, message); }
    internal static bool Handles(ModifyArguments args) => args.Operations.Any(e => e is ModelPlacementEdit);
    private sealed record Binding(Mc3dSolid Body, Db.ObjectId Source, McObjectId[] Contents, ModelParameterArguments SnapshotArgs, JsonElement Before, ModelPlacement? Previous,
        ModelScaleHistory.State? PreviousScale, ModelPlacement Target, ProjectedHistorySources.Source? FormerAnchor, Point3? ExpectedScaleCenter);
    internal static void Preflight(ModifyArguments args, DocumentState state, Db.Transaction tx, Action? cancel = null)
    {
        var loaded = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Need(loaded.Contains("mapimgd") && loaded.Contains("MapiBaseTypes"), "CAPABILITY_UNAVAILABLE", "MultiCAD must already be loaded.");
        Need(args.Operations.Length == 1 && args.Operations[0] is ModelPlacementEdit, "INVALID_ARGUMENT", "One placement must be the sole operation.");
        Resolve(args, state, tx, cancel);
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Binding Resolve(ModifyArguments args, DocumentState state, Db.Transaction tx, Action? cancel = null)
    {
        var edit = (ModelPlacementEdit)args.Operations.Single(); var db = state.Document.Database; var model = ((Db.BlockTable)tx.GetObject(db.BlockTableId, Db.OpenMode.ForRead))[Db.BlockTableRecord.ModelSpace];
        Need(db.CurrentSpaceId == model, "OUT_OF_SCOPE", "Activate Model Space."); var active = McDocument.ActiveDocument;
        Need(active != null && state.Document.IsNamedDrawing && !string.IsNullOrEmpty(active.Path) && string.Equals(Path.GetFullPath(active.Path), Path.GetFullPath(state.Document.Name), StringComparison.OrdinalIgnoreCase), "DOCUMENT_CONTEXT_MISMATCH", "Use the matching named native document.");
        var source = CadStructureWriter.Find(db, edit.Handles[0]); var solid = tx.GetObject(source, Db.OpenMode.ForRead) as Db.Solid3d;
        Need(solid != null && solid.GetType() == typeof(Db.Solid3d) && solid.OwnerId == model, "OUT_OF_SCOPE", "Select an exact top-level native model representation.");
        var layer = (Db.LayerTableRecord)tx.GetObject(solid!.LayerId, Db.OpenMode.ForRead); Need(!layer.IsLocked && !layer.IsFrozen && !layer.IsOff && !layer.IsDependent, "LAYER_UNAVAILABLE", "Body layer unavailable.");
        var id = McObjectId.FromHandle(source.Handle.Value, active!.ID); var body = id.GetObjectOfType<Mc3dSolid>(); Need(body != null && body.ID == id, "OBJECT_IDENTITY_MISMATCH", "Native model identity unavailable.");
        Need(body!.LastPartItemID.ToString().Equals(edit.ExpectedLastItemId, StringComparison.OrdinalIgnoreCase), "PRECONDITION_FAILED", "Refresh current last_item_id.");
        var contents = ModelInventoryBudget.History(body, cancel); Need(contents.Count > 0, "HISTORY_UNAVAILABLE", "Native history is empty."); var ids = contents.ToArray();
        var external = ProjectedHistorySources.Read(body, ids, state, tx, cancel); ProjectedHistorySources.Healthy(ids, external);
        var placements = ModelPlacementHistory.Ids(ids); bool change = edit.ExpectedPlacement != null;
        var externalIds = external.Select(s => s.id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Need(ids.All(i => i == body.ID || externalIds.Contains(i.ToString()) || i.GetObjectOfType<PlanarSketch>() != null || i.GetObjectOfType<SketchProfile>() != null || i.GetObjectOfType<ProjectionSketchEnt>() != null || i.GetObjectOfType<ExtrudeFeature>() != null || i.GetObjectOfType<RevolveFeature>() != null || ModelPlacementHistory.IsPlacement(i)), "OUT_OF_SCOPE", "Placement currently covers sketch-based extrusion/revolution histories; other feature kinds require their own rebuild verification.");
        ModelPlacement? previous = null;
        ModelScaleHistory.State? previousScale = null;
        ProjectedHistorySources.Source? formerAnchor = null;
        var target = edit.Placement;
        foreach (var p in placements) { cancel?.Invoke(); ModelPlacementHistory.Read(p); }
        if (change)
        {
            Need(placements.Contains(body.LastPartItemID), "OUT_OF_SCOPE", "Only the final associative placement can be edited; append for an additional transform.");
            previous = ModelPlacementHistory.Read(body.LastPartItemID);
            if (edit is ModelScaleEdit scaleEdit)
            {
                var scale = body.LastPartItemID.GetObjectOfType<AssocScaleFeature>();
                Need(scale != null && scale.HostSolidID == body.ID, "PRECONDITION_FAILED", "The final feature must be the selected body's current scale.");
                previousScale = ModelScaleHistory.Read(scale!);
                ModelScaleHistory.CheckExpected(scaleEdit, previousScale);
                if (!scaleEdit.ReplaceCenter) target = target with { Center = previous.Center };
                if (target.Center != previous.Center && !previousScale.Anchor.IsNull)
                {
                    formerAnchor = external.SingleOrDefault(s => s.id == previousScale.AnchorId);
                    Need(formerAnchor?.scale_anchor_ids is [var sole] && sole == scale!.ID.ToString() && formerAnchor.rotation_anchor_ids == null,
                        "OUT_OF_SCOPE", "A shared or unverified scale point cannot be rebound.");
                }
            }
            else Need(ModelPlacementHistory.Same(previous, edit.ExpectedPlacement!), "PRECONDITION_FAILED", "Expected final placement changed.");
            using var manager = body.DbEntity.Document.GetDocumentVariablesManager(Constraint2dNetType.MCS); Need(manager != null, "CAPABILITY_UNAVAILABLE", "Variable manager unavailable.");
            foreach (var variable in ModelPlacementHistory.Variables(body.LastPartItemID))
            {
                var info = manager!.GetVariableInfo(variable); var dependents = manager.GetDependentOnVariables(variable); var consumers = manager.GetDependentOn3dObjects(variable);
                Need(!variable.IsNull && info != null && double.TryParse(info.Expression, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) && dependents != null && dependents.Count == 0 && consumers != null && consumers.All(c => c == body.LastPartItemID), "OUT_OF_SCOPE", "Placement parameters driven by formulas or shared consumers are protected.");
                if (previousScale != null)
                    Need(manager.GetVariableHostObjectId(variable) == body.LastPartItemID && manager.GetVariableValue(variable, out var current) &&
                        ModelParameterSnapshot.Near(current, previousScale.Factor), "PRECONDITION_FAILED", "Scale control or native value differs from the current feature.");
            }
        }
        var snapshotArgs = new ModelParameterArguments(args.BridgeId, args.DocumentId, args.ExpectedRevision, args.OperationId, args.Units, edit.Handles[0], "", "", 0);
        var before = ModelParameterSnapshot.Capture(snapshotArgs, state, cancel); ModelParameterSnapshot.Healthy(before); ModelPlacementHistory.Sequence(before, cancel);
        var expectedScaleCenter = edit is ModelScaleEdit request
            ? ModelScaleHistory.CheckRepresentable(request, before.GetProperty("native"), previousScale) : null;
        return new(body, source, ids, snapshotArgs, before, previous, previousScale, target, formerAnchor, expectedScaleCenter);
    }
    internal static Result Execute(ModifyArguments args, DocumentState state, WriteJob job, ReadContext context, JsonLog log)
    {
        McUndoPoint? tracker = null; bool started = false; string stage = "preparation"; McObjectId featureId = McObjectId.Null, anchorId = McObjectId.Null;
        void Trace(string s) { stage = s; log.Write(job.Operation, job.OriginalRequestId, "model_placement_checkpoint", transaction: s, operationId: job.OperationId); }
        void Close() { var t = tracker; tracker = null; if (t == null) return; try { t.Stop(); } finally { t.Dispose(); } }
        try
        {
            var edit = (ModelPlacementEdit)args.Operations.Single(); Binding b; string layer;
            using (var tx = state.Document.Database.TransactionManager.StartTransaction())
            {
                b = Resolve(args, state, tx, job.CheckCancellation); var source = (Db.Solid3d)tx.GetObject(b.Source, Db.OpenMode.ForRead); layer = source.Layer;
                ModelFeatureOracle.Read(source);
            }
            Trace("source_verified"); job.CheckCancellation(); tracker = new McUndoPoint(false); tracker.Start(); var v = b.Target.Vector;
            McGeomParam FixedAnchor(Point3 c)
            {
                var point = new WorkPoint();
                McObjectManager.Add2Document(point.DbObject); anchorId = point.ID;
                Need(point.SetFixedDefinition(new G.Point3d(c.X, c.Y, c.Z)), "MODEL_UPDATE_FAILED", "Fixed WorkPoint definition rejected.");
                // McGeomParam.Init requires an object visible in the viewport
                // (SDK Init documentation). Bind before hiding the anchor.
                point.DbEntity.Layer = layer; point.DbEntity.Visibility = 1; point.DbEntity.Update(); McObjectManager.UpdateAll();
                var param = new McGeomParam(); bool snapped = param.Init(point.ID, point.Position, McObjectId.Null, GeomParamCoordSys.ModelSpace);
                // A fixed WorkPoint has one point. The public ID-reference form
                // also used by SDK vertex examples needs no viewport snapping.
                // Accept it only if the SDK resolves the exact requested point.
                if (!snapped) param = new McGeomParam { ID = point.ID };
                var resolved = G.Point3d.Origin;
                Need(param.CalculatePoint(ref resolved) && Math.Abs(resolved.X - c.X) < 1e-7 && Math.Abs(resolved.Y - c.Y) < 1e-7 && Math.Abs(resolved.Z - c.Z) < 1e-7, "MODEL_UPDATE_FAILED", "Explicit WorkPoint reference did not resolve to the requested center.");
                Trace(snapped ? "anchor_snap_verified" : "anchor_identity_point_verified");
                point.DbEntity.Visibility = 0; point.DbEntity.Update();
                return param;
            }
            McGeomParam ScalePivot() => b.Target.Center == null ? new McGeomParam() : FixedAnchor(b.Target.Center);
            if (b.Previous == null)
            {
                started = true; Trace("append_before"); HistoryItem feature;
                if (edit is ModelScaleEdit) feature = b.Body.addAssocScaleFeature(v.X, ScalePivot());
                else if (edit.Placement.Kind == "move") feature = b.Body.addAssocMoveFeature(new G.Vector3d(v.X, v.Y, v.Z), false);
                else
                {
                    var rotation = b.Body.addAssocRotateFeature(FixedAnchor(edit.Placement.Center!)); Need(rotation != null, "MODEL_UPDATE_FAILED", "Native rotation creation failed.");
                    rotation!.RotateX = v.X; rotation.RotateY = v.Y; rotation.RotateZ = v.Z; feature = rotation;
                }
                Need(feature != null, "MODEL_UPDATE_FAILED", "Native placement creation failed."); featureId = feature!.ID;
                var previous = b.Contents.Single(i => i.ToString().Equals(edit.ExpectedLastItemId, StringComparison.OrdinalIgnoreCase));
                if (feature.OrderObjBefore != previous) Need(feature.SetOrderObjBefore(previous, false), "MODEL_UPDATE_FAILED", "Placement predecessor was rejected.");
                Need(feature.OrderObjBefore == previous, "MODEL_UPDATE_FAILED", "Placement order was not retained.");
            }
            else
            {
                featureId = b.Body.LastPartItemID; started = true; Trace("parameter_set_before");
                if (edit is ModelScaleEdit)
                {
                    var scale = featureId.GetObjectOfType<AssocScaleFeature>()!;
                    if (b.Target.Center != b.Previous.Center)
                    {
                        var pivot = ScalePivot();
                        Trace("scale_rebind_before");
                        Need(scale.SetBasePointParam(pivot).IsSuccess(), "MODEL_UPDATE_FAILED", "The native scale point change was rejected.");
                    }
                    if (v.X != b.Previous.Vector.X) scale.AssocScale = v.X;
                    scale.DbEntity.Update();
                }
                else if (edit.Placement.Kind == "move") featureId.GetObjectOfType<AssocMoveFeature>()!.AssocOffset = new(v.X, v.Y, v.Z);
                else { var rotation = featureId.GetObjectOfType<AssocRotateFeature>()!; rotation.RotateX = v.X; rotation.RotateY = v.Y; rotation.RotateZ = v.Z; }
            }
            Trace("update_before"); McObjectManager.UpdateAll(); Trace("update_returned");
            void Verify()
            {
                job.CheckCancellation(); Need(b.Body.LastPartItemID == featureId && featureId.GetObjectOfType<HistoryItem>()!.HostSolidID == b.Body.ID, "MODEL_STATE_UNAVAILABLE", "Placement identity or ownership changed.");
                Need(ModelPlacementHistory.Same(ModelPlacementHistory.Read(featureId), b.Target), "MODEL_UPDATE_FAILED", "Placement parameters or fixed pivot differ from request.");
                var after = ModelParameterSnapshot.Capture(b.SnapshotArgs, state, job.CheckCancellation); ModelParameterSnapshot.Healthy(after); var variables = ModelPlacementHistory.Variables(featureId).Select(i => i.ToString()).ToHashSet();
                Need(variables.Count == (edit is ModelScaleEdit ? 1 : 3) && !ModelPlacementHistory.Variables(featureId).Any(i => i.IsNull), "MODEL_STATE_UNAVAILABLE", "Native placement variables are missing or aliased.");
                if (edit is ModelScaleEdit)
                {
                    var current = ModelScaleHistory.Read(featureId.GetObjectOfType<AssocScaleFeature>()!);
                    var expectedAnchor = b.Target.Center == null ? McObjectId.Null :
                        !anchorId.IsNull ? anchorId : b.PreviousScale!.Anchor;
                    Need(current.Anchor == expectedAnchor && (b.PreviousScale == null || b.PreviousScale.Variable == current.Variable),
                        "OBJECT_IDENTITY_MISMATCH", "The native scale anchor or factor variable changed unexpectedly.");
                    var pivot = b.ExpectedScaleCenter!;
                    Need(ModelScaleHistory.SamePoint(new(pivot.X, pivot.Y, pivot.Z),
                        new(current.Center.X, current.Center.Y, current.Center.Z)),
                        "MODEL_UPDATE_FAILED", "The resolved native scale center differs from the expected WCS point.");
                    ModelScaleHistory.VerifyControl(after, featureId, current);
                }
                JsonElement Filter(JsonElement s, string field, Func<JsonElement, bool> keep) => Wire.Element(s.GetProperty(field).EnumerateArray().Where(keep).ToArray());
                foreach (string field in new[] { "owner", "body" }) Need(ModelParameterSnapshot.Equivalent(b.Before.GetProperty(field), after.GetProperty(field)), "MODEL_STATE_UNAVAILABLE", "Placement changed " + field + ".");
                Need(ModelParameterSnapshot.Equivalent(Filter(b.Before, "variables", e => !variables.Contains(e.GetProperty("mc_id").GetString()!)), Filter(after, "variables", e => !variables.Contains(e.GetProperty("mc_id").GetString()!))), "MODEL_STATE_UNAVAILABLE", "Unrelated parameter values/expressions changed.");
                var anchor = anchorId.IsNull ? null : anchorId.ToString();
                var former = b.FormerAnchor?.id;
                Need(ModelParameterSnapshot.Equivalent(Filter(b.Before, "external_sources", e => e.GetProperty("id").GetString() != former), Filter(after, "external_sources", e => e.GetProperty("id").GetString() != anchor)), "MODEL_STATE_UNAVAILABLE", "Prior source geometry or bindings changed.");
                var priorNodes = b.Before.GetProperty("nodes").EnumerateArray().Where(n => n.GetProperty("mc_id").GetString() != featureId.ToString() && n.GetProperty("mc_id").GetString() != former && n.GetProperty("mc_id").GetString() != b.Body.ID.ToString()).ToArray();
                var laterNodes = after.GetProperty("nodes").EnumerateArray().Where(n => n.GetProperty("mc_id").GetString() != featureId.ToString() && n.GetProperty("mc_id").GetString() != anchor && n.GetProperty("mc_id").GetString() != b.Body.ID.ToString()).ToArray();
                // nanoCAD may insert a retained WorkPoint into the predecessor
                // links during later rebuilds. Preserve the actual feature order,
                // while allowing only these semantically equivalent raw links.
                var sequence = ModelPlacementHistory.Sequence(b.Before);
                var expectedOrder = b.Previous == null ? sequence.Append(featureId.ToString()).ToArray() : sequence;
                Need(expectedOrder.SequenceEqual(ModelPlacementHistory.Sequence(after), StringComparer.OrdinalIgnoreCase), "MODEL_STATE_UNAVAILABLE", "Placement changed the ordered feature chain.");
                Need(ModelParameterSnapshot.Equivalent(ModelPlacementHistory.WithoutOrderLinks(priorNodes), ModelPlacementHistory.WithoutOrderLinks(laterNodes)), "MODEL_STATE_UNAVAILABLE", "Placement changed earlier history parameters, dependencies, ownership or status.");
                // Only a new, proven fixed WorkPoint may augment the inventory.
                var inventory = after.GetProperty("handles");
                if (!anchorId.IsNull)
                {
                    var actualAnchor = edit is ModelScaleEdit
                        ? featureId.GetObjectOfType<AssocScaleFeature>()?.BasePointParam?.ID
                        : featureId.GetObjectOfType<AssocRotateFeature>()?.BasePointParam?.ID;
                    Need(actualAnchor == anchorId, "OBJECT_IDENTITY_MISMATCH", "The placement did not retain the newly created fixed WorkPoint.");
                    using var anchorTx = state.Document.Database.TransactionManager.StartTransaction();
                    var newPoint = ModelPlacementHistory.SourceId(state, anchorTx, anchorId);
                    var table = (Db.BlockTable)anchorTx.GetObject(state.Document.Database.BlockTableId, Db.OpenMode.ForRead);
                    var model = (Db.BlockTableRecord)anchorTx.GetObject(table[Db.BlockTableRecord.ModelSpace], Db.OpenMode.ForRead);
                    inventory = Wire.Element(DocumentInventory.Fingerprint(model, newPoint));
                }
                Need(ModelParameterSnapshot.Equivalent(b.Before.GetProperty("handles"), inventory),
                    "MODEL_STATE_UNAVAILABLE", "Unexpected native entity inventory change.");
                using var tx = state.Document.Database.TransactionManager.StartTransaction(); var solid = (Db.Solid3d)tx.GetObject(b.Source, Db.OpenMode.ForRead); var actual = ModelFeatureOracle.Read(solid);
                if (b.FormerAnchor != null)
                    ModelScaleHistory.VerifyFormerPoint(state, tx, b.FormerAnchor, b.PreviousScale!.Anchor);
                Need(solid.Layer == layer, "MODEL_STATE_UNAVAILABLE", "Native placement changed the model layer.");
            }
            Verify(); Trace("placement_and_history_verified"); job.BeginCommit(); Close(); Verify(); var reference = new EntityRef(args.BridgeId, args.DocumentId, edit.Handles[0]);
            using var anchorRead = state.Document.Database.TransactionManager.StartTransaction();
            var anchorRef = anchorId.IsNull ? null : new EntityRef(args.BridgeId, args.DocumentId, ModelPlacementHistory.SourceId(state, anchorRead, anchorId).Handle.ToString());
            if (edit is ModelScaleEdit)
            {
                var current = ModelScaleHistory.Read(featureId.GetObjectOfType<AssocScaleFeature>()!);
                var anchor = current.Anchor.IsNull ? null : new EntityRef(args.BridgeId, args.DocumentId, ModelPlacementHistory.SourceId(state, anchorRead, current.Anchor).Handle.ToString());
                var former = b.FormerAnchor == null ? null : new EntityRef(args.BridgeId, args.DocumentId, b.FormerAnchor.handle);
                var change = new ModelScaleChange(reference, featureId.ToString(), current.Factor, current.Variable.ToString(),
                    current.Mode, current.Coordinates, current.AnchorId, anchor, former);
                var scaleResult = Result.Ok(job.OriginalRequestId, new ModifiedEntities(args.OperationId, "committed", false, [reference], [], anchorRef == null ? [] : [anchorRef], [], "not_guaranteed",
                    model_scale_changes: [change]), context, WriteRecovery.Warning,
                    "MODEL_SCALE_CHANGED: Refresh the native part, geometry and views. Source sketches keep their original frame. Retain any bound WorkPoint." +
                    (current.Anchor.IsNull ? " In bounds_center mode the next factor change uses the then-current bounds midpoint and can shift the pivot." : "") +
                    (former == null ? "" : " The former point remains in the drawing."));
                job.RecordCommit(scaleResult);
                return scaleResult;
            }
            var result = Result.Ok(job.OriginalRequestId, new ModifiedEntities(args.OperationId, "committed", false, [reference], [], anchorRef == null ? [] : [anchorRef], [], "not_guaranteed", model_placement_changes: [new(reference, featureId.ToString(), edit.Placement.Kind, ModelPlacementHistory.Variables(featureId).Select(i => i.ToString()).ToArray(), anchorRef)]), context, WriteRecovery.Warning, "MODEL_PLACEMENT_CHANGED: Native history retained. Rotation uses a hidden fixed WorkPoint anchor; keep it with the model. Source sketches stay in their original frame. Refresh history/topology/views and inspect the placed group visually.");
            job.RecordCommit(result); return result;
        }
        catch (Exception error)
        {
            if (job.CommittedResult is { } committed) return committed; Exception? cleanup = null; try { Close(); } catch (Exception e) { cleanup = e; }
            bool unknown = started || cleanup != null; string code = error is DomainException d ? d.Error.code : error is OperationCanceledException ? "CANCELLED" : "MODEL_PLACEMENT_FAILED";
            return job.Error(unknown ? "WRITE_OUTCOME_UNKNOWN" : code, unknown ? "Placement result is unverified; inspect this model and refresh its history before another dependent edit." : "Placement did not start.", unknown ? "unknown" : "not_started", context, new { cause = code, stage, message = error.Message, verification_details = (error as DomainException)?.Error.details, feature_id = featureId.ToString(), anchor_id = anchorId.ToString(), cleanup_error = cleanup?.Message }) with { warnings = [WriteRecovery.Warning] };
        }
    }
}
