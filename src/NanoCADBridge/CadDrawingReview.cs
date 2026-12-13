using System.Text.Json;
using NanoCAD.Contracts;
using Teigha.DatabaseServices;

namespace NanoCADBridge;

internal static class CadDrawingReview
{
    internal static bool Visible(Entity entity, Transaction tx)
    {
        var layer = (LayerTableRecord)tx.GetObject(entity.LayerId, OpenMode.ForRead);
        return entity.Visible && !layer.IsOff && !layer.IsFrozen;
    }

    internal static object Read(DrawingReviewRequest request, List<DrawingReviewView> views, List<ObjectId> dimensions,
        Layout layout, Transaction tx, string instance, string document, int room, Action cancel)
    {
        var blockTable = (BlockTable)tx.GetObject(layout.Database.BlockTableId, OpenMode.ForRead);
        var model = blockTable[BlockTableRecord.ModelSpace];
        var rows = new List<DrawingReviewDimension>();
        foreach (var id in dimensions)
        {
            cancel();
            var d = (Dimension)tx.GetObject(id, OpenMode.ForRead);
            var handle = Validation.NormalizeHandle(d.Handle.ToString());
            bool visible = Visible(d, tx);
            try
            {
                rows.Add(Observe(d, handle, visible, model, instance, document, cancel));
            }
            catch (DomainException e) when (e.Error.code is not ("CANCELLED" or "RESPONSE_LIMIT_EXCEEDED"))
            {
                cancel();
                rows.Add(new(handle, visible, "unverified", Issue: e.Error.code));
            }
            catch (Teigha.Runtime.Exception e) when (!e.ErrorStatus.ToString().Contains("Lock", StringComparison.OrdinalIgnoreCase))
            {
                cancel();
                rows.Add(new(handle, visible, "unverified", Issue: e.ErrorStatus.ToString()));
            }
        }
        return DrawingReview.Read(views, rows, request, room, cancel);
    }

    static DrawingReviewDimension Observe(Dimension d, string handle, bool visible, ObjectId model,
        string instance, string document, Action cancel)
    {
        var summary = EntityAdapter.Summary(d, model, instance, document, true);
        var observation = CadProjectedDimensionAssociationReader.ReadLoaded(d, summary, cancel,
            includeDesignSource: false, reportMissingAnchors: true);
        if (observation == null) return new(handle, visible, "unverified", Issue: "no_verified_view_link");
        var stored = Wire.Element(observation);
        if (stored.GetProperty("classification").GetString() == "no_stored_view_anchors")
            return new(handle, visible, "independent");
        if (stored.GetProperty("native_associative").ValueKind == JsonValueKind.False)
            return new(handle, visible, "inactive");
        if (stored.GetProperty("native_associative").ValueKind != JsonValueKind.True ||
            !stored.GetProperty("links_complete").GetBoolean())
            return new(handle, visible, "unverified", Issue: stored.GetProperty("unavailable_reason").GetString());
        if (stored.GetProperty("links").GetArrayLength() != 1)
            return new(handle, visible, "unverified", Issue: "not_a_single_view_link");
        var link = stored.GetProperty("links")[0];
        string? view = link.GetProperty("view_ref").GetProperty("handle").GetString();
        if (!string.Equals(stored.GetProperty("drawing_view_mc_id").GetString(), link.GetProperty("view_mc_id").GetString(),
            StringComparison.OrdinalIgnoreCase))
            return new(handle, visible, "inconsistent", view, "view_identity_differs");
        if (!link.GetProperty("healthy").GetBoolean() || !link.GetProperty("auto_update_enabled").GetBoolean())
            return new(handle, visible, "unverified", view, "view_health_or_update");
        if (link.GetProperty("source_mc_ids").GetArrayLength() != 1 || link.GetProperty("source_refs").GetArrayLength() != 1)
            return new(handle, visible, "unverified", view, "not_a_single_local_source");
        var snapshot = ModelParameterDimensionBinding.Read(handle, Validation.NormalizeHandle(d.OwnerId.Handle.ToString()), stored);
        if (snapshot.Anchors.Any(a => a.Parameter == null || a.Data == null))
            return new(handle, visible, "unverified", view, "missing_anchor_parameters");
        var reading = snapshot.Reading;
        string? exact = null;
        if (d is RotatedDimension or AlignedDimension or DiametricDimension or RadialDimension)
        {
            // Opposite endpoint order can represent the same observed span.
            // Preserve every marker parameter and the native measurement kind.
            exact = JsonSerializer.Serialize(new
            {
                snapshot.ViewId,
                snapshot.BodyId,
                kind = d.GetType().Name,
                rotation = d is RotatedDimension r ? r.Rotation : (double?)null,
                anchors = snapshot.Anchors.Select(a => new { a.Source, a.Marker, a.Parameter, a.Data })
                    .OrderBy(a => a.Marker).ThenBy(a => a.Parameter).ThenBy(a => a.Data, StringComparer.Ordinal)
            }, Wire.Json);
        }
        var display = DimensionCoverageDisplay.Check(reading.text_mode, d.DimensionText,
            stored.GetProperty("measurement").GetProperty("native_text").GetString(), reading.native_nominal_length);
        return new(handle, visible, "linked", snapshot.ViewHandle, reading.sheet_length_unavailable_reason, exact,
            reading.native_nominal_length, reading.projected_model_length, reading.nominal_vs_projected_model,
            reading.factor_vs_view_scale, display);
    }
}
