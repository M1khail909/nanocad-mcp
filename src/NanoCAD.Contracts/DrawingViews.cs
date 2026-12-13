using System.Text.Json;

namespace NanoCAD.Contracts;

public sealed record MarkerDimensionPage(int StartIndex, int PageSize);

public static class DrawingViewsValidation
{
    public static Arguments Parse(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object) throw new DomainException("INVALID_ARGUMENT", "Expected object.");
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var p in input.EnumerateObject())
            if (!values.TryAdd(p.Name, p.Value)) throw new DomainException("INVALID_ARGUMENT", "Duplicate argument: " + p.Name);
        if (values.Remove("drawing_review", out var review))
        {
            if (values.Keys.Any(k => k is not ("bridge_instance_id" or "document_id" or "expected_revision" or "layout_handle")) ||
                !values.Remove("layout_handle", out var sheet))
                throw new DomainException("INVALID_ARGUMENT", "Request drawing_review separately on one paper layout.");
            values.Add("handle", sheet);
            return ModelVariablesValidation.Parse(Wire.Element(values)) with { DrawingReview = DrawingReviewRequest.Parse(review) };
        }
        if (values.Remove("dimension_crossings", out var crossings))
        {
            if (values.Keys.Any(k => k is not ("bridge_instance_id" or "document_id" or "expected_revision" or "layout_handle")) ||
                !values.Remove("layout_handle", out var sheet) || crossings.ValueKind != JsonValueKind.Object ||
                crossings.EnumerateObject().Count() != 1 || !crossings.TryGetProperty("dimension_handles", out var selectedDimensions) ||
                selectedDimensions.ValueKind != JsonValueKind.Array || selectedDimensions.GetArrayLength() == 0)
                throw new DomainException("INVALID_ARGUMENT", "Use dimension_crossings with one paper layout, explicit dimension_handles and no other view selection.");
            var handles = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in selectedDimensions.EnumerateArray())
                if (item.ValueKind != JsonValueKind.String || !handles.Add(Validation.NormalizeHandle(item.GetString()!)))
                    throw new DomainException("INVALID_ARGUMENT", "Select distinct paper dimension handles.");
            values.Add("handle", sheet);
            return ModelVariablesValidation.Parse(Wire.Element(values)) with { DimensionCrossings = handles.ToArray() };
        }
        if (values.Remove("section_material_check", out var material))
        {
            if (values.Keys.Any(k => k is not ("bridge_instance_id" or "document_id" or "expected_revision" or "layout_handle")) ||
                !values.Remove("layout_handle", out var sheet))
                throw new DomainException("INVALID_ARGUMENT", "Use section_material_check with one layout and no other view selection.");
            values.Add("handle", sheet);
            return ModelVariablesValidation.Parse(Wire.Element(values)) with { SectionMaterial = SectionMaterialRequest.Parse(material) };
        }
        if (values.Remove("dimension_coverage", out var coverage))
        {
            if (values.Keys.Any(k => k is not ("bridge_instance_id" or "document_id" or "expected_revision" or "layout_handle" or "geometry_view_handle")) ||
                !values.Remove("layout_handle", out var sheet) || !values.Remove("geometry_view_handle", out var view) ||
                view.ValueKind != JsonValueKind.String)
                throw new DomainException("INVALID_ARGUMENT", "Use dimension_coverage with one layout and geometry_view_handle separately from other view options.");
            values.Add("handle", sheet);
            return ModelVariablesValidation.Parse(Wire.Element(values)) with
            {
                GeometryViewHandle = Validation.NormalizeHandle(view.GetString()!),
                DimensionCoverage = DimensionCoverageRequest.Parse(coverage)
            };
        }
        string? sourceBody = null;
        if (values.Remove("source_body_handle", out var body))
        {
            if (body.ValueKind != JsonValueKind.String || values.Keys.Any(key => key is not ("layout_handle" or "bridge_instance_id" or "document_id" or "expected_revision")))
                throw new DomainException("INVALID_ARGUMENT", "Supply one source_body_handle and one paper layout without placement or projected geometry options.");
            sourceBody = Validation.NormalizeHandle(body.GetString()!);
        }
        var placement = values.Remove("sheet_placement", out var plan) ? SheetPlacementRequest.Parse(plan) : null;
        if (placement != null && (values.ContainsKey("source_identity_view_handle") || values.ContainsKey("geometry_view_handle")))
            throw new DomainException("INVALID_ARGUMENT", "Request sheet placement as a separate read from projection detail or source identity.");
        string? geometryViewHandle = null;
        if (values.Remove("geometry_view_handle", out var selected))
        {
            if (selected.ValueKind != JsonValueKind.String)
                throw new DomainException("INVALID_ARGUMENT", "geometry_view_handle must be a view handle from this layout.");
            geometryViewHandle = Validation.NormalizeHandle(selected.GetString()!);
        }
        string? sourceIdentityHandle = null;
        if (values.Remove("source_identity_view_handle", out var sourceIdentity))
        {
            if (sourceIdentity.ValueKind != JsonValueKind.String) throw new DomainException("INVALID_ARGUMENT", "source_identity_view_handle must be one current view handle from the selected layout.");
            sourceIdentityHandle = Validation.NormalizeHandle(sourceIdentity.GetString()!);
        }
        int PageValue(string name, int fallback, int minimum, int maximum)
        {
            if (!values.Remove(name, out var value)) return fallback;
            if (geometryViewHandle == null || value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int number) || number < minimum || number > maximum)
                throw new DomainException("INVALID_ARGUMENT", name + " requires a selected geometry_view_handle and an integer in its published page range.");
            return number;
        }
        int? marker = null;
        if (values.Remove("geometry_source_marker", out var markerValue))
        {
            if (geometryViewHandle == null || markerValue.ValueKind != JsonValueKind.Number ||
                !markerValue.TryGetInt32(out int value) || value < 0 || values.ContainsKey("geometry_start_index") ||
                values.ContainsKey("geometry_page_size") || values.ContainsKey("include_geometry_sources"))
                throw new DomainException("INVALID_ARGUMENT", "geometry_source_marker requires one view and a nonnegative marker, without geometry pagination or include_geometry_sources.");
            marker = value;
        }
        bool readContour = values.ContainsKey("hatch_contour_index");
        if (readContour && (marker != null || !values.ContainsKey("geometry_start_index")))
            throw new DomainException("INVALID_ARGUMENT", "hatch_contour_index requires geometry_start_index for one projected hatch.");
        int start = PageValue("geometry_start_index", 0, 0, int.MaxValue);
        int size = PageValue("geometry_page_size", readContour ? 1 : 100, 1, readContour ? 1 : int.MaxValue);
        int? contour = readContour ? PageValue("hatch_contour_index", 0, 0, int.MaxValue) : null;
        MarkerDimensionPage? dimensions = null;
        if (values.Remove("marker_dimensions", out var options))
        {
            if (marker == null || sourceIdentityHandle != null || options.ValueKind != JsonValueKind.Object)
                throw new DomainException("INVALID_ARGUMENT", "marker_dimensions requires a selected view and geometry_source_marker in its own marker read.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int first = 0, count = 100;
            foreach (var property in options.EnumerateObject())
            {
                if (!seen.Add(property.Name) || property.Name is not ("start_index" or "page_size") ||
                    property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt32(out int value) ||
                    value < (property.Name == "start_index" ? 0 : 1))
                    throw new DomainException("INVALID_ARGUMENT", "Invalid marker_dimensions page option: " + property.Name);
                if (property.Name == "start_index") first = value;
                else count = value;
            }
            dimensions = new(first, count);
        }
        bool geometrySources = false;
        if (values.Remove("include_geometry_sources", out var sourceOption))
        {
            if (geometryViewHandle == null || sourceOption.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new DomainException("INVALID_ARGUMENT", "include_geometry_sources requires a selected geometry_view_handle and a boolean value.");
            geometrySources = sourceOption.GetBoolean();
        }
        if (!values.Remove("layout_handle", out var layout) || values.ContainsKey("handle"))
            throw new DomainException("INVALID_ARGUMENT", "Explicit layout_handle from get_structure layouts is required.");
        values.Add("handle", layout);
        return ModelVariablesValidation.Parse(Wire.Element(values)) with { GeometryViewHandle = geometryViewHandle, GeometryStartIndex = start, GeometryPageSize = size, HatchContourIndex = contour, DrawingViewSourceIdentityHandle = sourceIdentityHandle, IncludeGeometrySources = geometrySources, GeometrySourceMarker = marker, MarkerDimensions = dimensions, SheetPlacement = placement, DrawingViewSourceBody = sourceBody };
    }
}
