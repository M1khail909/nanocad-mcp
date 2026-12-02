using Multicad;
using Multicad.DatabaseServices;
using Multicad.Mc3D;
using NanoCAD.Contracts;
using Db = Teigha.DatabaseServices;

namespace NanoCADBridge;

internal static class CadBodyDrawingDependencies
{
    private sealed record ViewMatch(string view_handle, string source_scope);
    private static bool Unreadable(Exception error) => error is NotSupportedException or NotImplementedException or Teigha.Runtime.Exception ||
        error is DomainException domain && domain.Error.code is not ("RESPONSE_LIMIT_EXCEEDED" or "RESPONSE_TOO_LARGE");

    internal static object Read(string handle, Db.Layout layout, Db.BlockTableRecord block, McDocument document,
        DocumentState state, Db.Transaction tr, List<(Db.Entity Entity, McObjectId Id, DrawingView View)> views,
        List<Db.ObjectId> dimensions, int scanned, string instance, Action cancel)
    {
        var db = state.Document.Database;
        var table = (Db.BlockTable)tr.GetObject(db.BlockTableId, Db.OpenMode.ForRead);
        var model = table[Db.BlockTableRecord.ModelSpace];
        var bodyId = CadStructureWriter.Find(db, handle);
        if (bodyId.IsErased || bodyId.IsEffectivelyErased || tr.GetObject(bodyId, Db.OpenMode.ForRead) is not Db.Solid3d body ||
            body.GetType() != typeof(Db.Solid3d) || body.OwnerId != model || body.Database?.UnmanagedObject != db.UnmanagedObject)
            throw new DomainException("OUT_OF_SCOPE", "source_body_handle must identify a current top-level solid in the Model space of this DWG.");
        var nativeBody = McObjectId.FromHandle(body.Handle.Value, document.ID);
        if (nativeBody.IsNull || nativeBody.Handle != body.Handle.Value)
            throw new DomainException("OBJECT_IDENTITY_MISMATCH", "The physical Model solid has no matching local MultiCAD source identity.");
        var owner = McObjectId.FromHandle(block.Handle.Value, document.ID);
        if (owner.IsNull) throw new DomainException("OBJECT_IDENTITY_MISMATCH", "The selected paper layout has no native owner identity.");
        var matches = new Dictionary<string, ViewMatch>(StringComparer.OrdinalIgnoreCase);
        var linked = new List<object>();
        var unclassifiedViews = new List<object>();
        var unclassifiedDimensions = new List<object>();
        var budget = new SerializedCapacity357(Wire.PayloadBudget - 8192, cancel);
        void Add(List<object> list, object row) { budget.Add(row); list.Add(row); }
        foreach (var (entity, id, view) in views)
        {
            cancel();
            string viewHandle = Validation.NormalizeHandle(entity.Handle.ToString());
            try
            {
                if (view.DbEntity.DocumentID != owner || view.DbEntity.Document?.ID != owner)
                    throw new DomainException("OBJECT_IDENTITY_MISMATCH", "The native view does not belong to the selected physical layout.");
                var sources = view.GetTop3dEntitiesInView();
                if (sources == null || sources.Any(value => value.IsNull) || sources.Distinct().Count() != sources.Count)
                    throw new DomainException("SOURCE_INVENTORY_UNAVAILABLE", "The view's direct source inventory is unavailable or contains invalid identities.");
                if (!sources.Contains(nativeBody)) continue;
                string scope = "multiple_sources";
                string? countReason = null;
                if (sources.Count == 1)
                {
                    // The simple top-level inventory alone cannot exclude additional complex or nested selectors.
                    scope = "source_count_unavailable";
                    try
                    {
                        var inventory = DrawingViewSources356.CaptureSelector(view, sources, cancel);
                        var complex = inventory.complex_sources;
                        string bodyWorkId = nativeBody.ToString();
                        bool Direct(DrawingViewSources356.Complex selector) => selector.simple && !selector.subentity && !selector.xref &&
                            selector.object_ids.Length == 1 && selector.object_ids[0] == bodyWorkId &&
                            selector.top_id == bodyWorkId && selector.leaf_id == bodyWorkId && selector.target_id == bodyWorkId;
                        if (complex != null && complex.Count(Direct) == 1)
                            scope = complex.Length == 1 ? "single_body" : "multiple_sources";
                        else countReason = inventory.complex_unavailable_reason ?? "The complete source inventory does not confirm the same direct selector.";
                    }
                    catch (Exception error) when (Unreadable(error)) { countReason = error.Message; }
                }
                var match = new ViewMatch(viewHandle, scope);
                budget.Add(match);
                matches.Add(id.ToString(), match);
                if (countReason != null)
                    Add(unclassifiedViews, new { view_handle = viewHandle, reason = countReason });
            }
            catch (Exception error) when (Unreadable(error))
            {
                Add(unclassifiedViews, new { view_handle = viewHandle, reason = error.Message });
            }
        }
        if (matches.Count > 0)
        {
            foreach (var dimId in dimensions)
            {
                cancel();
                var dim = (Db.Dimension)tr.GetObject(dimId, Db.OpenMode.ForRead);
                var summary = EntityAdapter.Summary(dim, model, instance, state.Id, true);
                var observation = CadProjectedDimensionAssociationReader.ReadLoaded(dim, summary, cancel, includeDesignSource: false, viewAnchorsOnly: true);
                var data = observation == null ? default : Wire.Element(observation);
                if (observation == null || !data.GetProperty("links_complete").GetBoolean())
                {
                    Add(unclassifiedDimensions, new
                    {
                        dimension_handle = summary.@ref.handle,
                        reason = observation == null ?
                        "No verified local stored view anchors." : data.GetProperty("unavailable_reason").GetString()
                    });
                    continue;
                }
                foreach (var link in data.GetProperty("links").EnumerateArray())
                {
                    string key = link.GetProperty("view_mc_id").GetString()!;
                    if (!matches.TryGetValue(key, out var match) || link.GetProperty("view_ref").GetProperty("handle").GetString() != match.view_handle) continue;
                    var slots = data.GetProperty("anchors").EnumerateArray().Where(anchor => !anchor.GetProperty("is_null").GetBoolean() &&
                        string.Equals(anchor.GetProperty("source_mc_id").GetString(), key, StringComparison.OrdinalIgnoreCase))
                        .Select(anchor => anchor.GetProperty("slot").GetInt32()).ToArray();
                    if (slots.Length > 0)
                        Add(linked, new { dimension_handle = summary.@ref.handle, match.view_handle, match.source_scope, anchor_slots = slots });
                }
            }
        }
        bool complete = unclassifiedViews.Count == 0 && unclassifiedDimensions.Count == 0;
        var result = new
        {
            layout_ref = new EntityRef(instance, state.Id, Validation.NormalizeHandle(layout.Handle.ToString())),
            layout_name = layout.LayoutName,
            space = "paper",
            identity_scope = "bridge_document_revision",
            reference_scope = "direct_body_sources_and_stored_local_view_anchors",
            coordinate_system = "native_view_planes",
            geometry_state = "stored_metadata_not_regenerated",
            selected_geometry = (object?)null,
            scanned_entities = scanned,
            complete,
            items = Array.Empty<object>(),
            body_dependencies = new
            {
                source_body_ref = new EntityRef(instance, state.Id, handle),
                views = matches.Values,
                dimensions = linked,
                unclassified_views = unclassifiedViews,
                unclassified_dimensions = unclassifiedDimensions,
                complete
            }
        };
        SerializedCapacity357.Check(result, Wire.PayloadBudget - 8192, cancel);
        return result;
    }
}
