using System.Text.Json;

namespace NanoCAD.Contracts;

public sealed record GeometryAnalysisArguments(Arguments Read, string Mode, double[]? Point, SketchPlaneSpec? Workplane = null)
{
    public BoundaryTrace408? BoundaryTrace { get; init; }
    public SolidMeasurement409? SolidMeasurement { get; init; }
    public SolidSectionRequest? Section { get; init; }
    public CurveStations? Stations { get; init; }
    public CurveContinuityRequest? Continuity { get; init; }
    public InspectionPlan? Inspection { get; init; }
    public DraftingHygieneRequest? DraftingHygiene { get; init; }
    public bool IncludeComponents { get; init; }
    public bool PrepareHatchBoundary { get; init; }
    public string? GuideHandle { get; init; }
    public string[]? GuideHandles { get; init; }
}

public static class GeometryAnalysisValidation
{
    public static IReadOnlyList<string> CurveModes { get; } = Array.AsReadOnly<string>(["metrics", "intersections", "distance", "relations", "containment"]);
    public const string TraceBoundaryMode = "trace_boundary";
    public static IReadOnlyList<string> Modes { get; } = CurveModes.Concat(SolidGeometryAnalysisValidation.Modes)
        .Append(TraceBoundaryMode).Concat(SolidMeasurementValidation409.Modes)
        .Concat([SolidSectionAnalysis.Section, SolidSectionAnalysis.Intervals, SelectedContours.Mode, LoftGuideContacts.Mode, CurveStations.Mode,
            GeometryReview.Continuity, GeometryReview.Difference, InspectionPlan.Wall, InspectionPlan.Passage, InspectionPlan.Helix, SectionScan.Mode, DraftingHygiene.Mode]).ToArray();
    public static GeometryAnalysisArguments Parse(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object) throw new DomainException("INVALID_ARGUMENT", "Arguments must be an object.");
        if (input.TryGetProperty("mode", out var hygiene) && hygiene.ValueKind == JsonValueKind.String && hygiene.GetString() == DraftingHygiene.Mode)
            return DraftingHygiene.Parse(input);
        if (input.TryGetProperty("mode", out var inspection) && inspection.ValueKind == JsonValueKind.String &&
            inspection.GetString() is InspectionPlan.Wall or InspectionPlan.Passage or InspectionPlan.Helix or SectionScan.Mode)
            return InspectionPlan.Parse(input, inspection.GetString()!);
        if (input.TryGetProperty("mode", out var review) && review.ValueKind == JsonValueKind.String &&
            review.GetString() is GeometryReview.Continuity or GeometryReview.Difference)
            return GeometryReview.Parse(input, review.GetString()!);
        if (input.TryGetProperty("mode", out var stationMode) && stationMode.ValueKind == JsonValueKind.String && stationMode.GetString() == CurveStations.Mode)
            return CurveStations.Parse(input);
        if (input.TryGetProperty("mode", out var guideMode) && guideMode.ValueKind == JsonValueKind.String && guideMode.GetString() == LoftGuideContacts.Mode)
            return LoftGuideContacts.Parse(input);
        if (input.TryGetProperty("mode", out var section) && section.ValueKind == JsonValueKind.String && SolidSectionAnalysis.Handles(section.GetString()))
            return SolidSectionAnalysis.Parse(input);
        if (input.TryGetProperty("mode", out var boundaryMode) && boundaryMode.ValueKind == JsonValueKind.String && boundaryMode.GetString() == TraceBoundaryMode)
            return BoundaryTraceValidation408.Parse(input);
        if (input.TryGetProperty("mode", out var measurementMode) && measurementMode.ValueKind == JsonValueKind.String && SolidMeasurementValidation409.Handles(measurementMode.GetString()))
            return SolidMeasurementValidation409.Parse(input);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var read = new Dictionary<string, JsonElement>();
        foreach (var p in input.EnumerateObject())
        {
            if (!names.Add(p.Name)) throw new DomainException("INVALID_ARGUMENT", "Duplicate argument: " + p.Name);
            if (p.Name is not ("mode" or "point" or "workplane") &&
                !(p.Name == "consumer" && input.TryGetProperty("mode", out var contourMode) && contourMode.ValueKind == JsonValueKind.String && contourMode.GetString() == SelectedContours.Mode))
                read.Add(p.Name, p.Value);
        }
        var args = Validation.Parse("inspect_objects", Wire.Element(read));
        if (args.BridgeId == null || args.ExpectedRevision == null)
            throw new DomainException("INVALID_ARGUMENT", "Geometry analysis requires explicit bridge_instance_id and expected_revision.");
        if (input.TryGetProperty("mode", out var selected) && selected.ValueKind == JsonValueKind.String && selected.GetString() == SelectedContours.Mode)
        {
            if (args.DocumentId == null || args.Handles is not { Length: > 0 } || names.Except(
                ["bridge_instance_id", "document_id", "expected_revision", "mode", "handles", "workplane", "consumer"]).Any())
                throw new DomainException("INVALID_ARGUMENT", "selected_contours requires current handles, bridge, document and expected revision. Optional fields are workplane and consumer.");
            bool prepareHatch = input.TryGetProperty("consumer", out var consumer);
            if (prepareHatch && (consumer.ValueKind != JsonValueKind.String || consumer.GetString() != "hatch"))
                throw new DomainException("INVALID_ARGUMENT", "The supported selected_contours consumer is hatch.");
            return new(args, SelectedContours.Mode, null, input.TryGetProperty("workplane", out var selectedFrame)
                ? DrawingWorkplane.Parse(selectedFrame) : DrawingWorkplane.XY)
            { PrepareHatchBoundary = prepareHatch };
        }
        if (input.TryGetProperty("mode", out var solidMode) && solidMode.ValueKind == JsonValueKind.String && SolidGeometryAnalysisValidation.Handles(solidMode.GetString()))
            return SolidGeometryAnalysisValidation.Parse(args, solidMode.GetString()!, input);
        if (!input.TryGetProperty("mode", out var mode) || mode.ValueKind != JsonValueKind.String || !CurveModes.Contains(mode.GetString()))
            throw new DomainException("INVALID_ARGUMENT", "Unknown geometry mode. Supported modes: " + string.Join(", ", Modes) + ".");
        if (mode.GetString() is "intersections" or "distance" or "relations" && args.Handles is not { Length: 2 })
            throw new DomainException("INVALID_ARGUMENT", "Pair analysis requires exactly two distinct handles; metrics accepts a nonempty handle set.");
        double[]? point = null;
        if (input.TryGetProperty("point", out var location))
        {
            if (mode.GetString() is not ("metrics" or "containment") || location.ValueKind != JsonValueKind.Array || location.GetArrayLength() != 3)
                throw new DomainException("INVALID_ARGUMENT", "point is a WCS three-coordinate array available only in metrics or containment mode.");
            point = location.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Number && x.TryGetDouble(out var n) && double.IsFinite(n) && Math.Abs(n) <= 1e12
                ? n : throw new DomainException("INVALID_ARGUMENT", "Point coordinates must be finite numbers within ±1e12 drawing units.")).ToArray();
        }
        var frame = input.TryGetProperty("workplane", out var plane) ? DrawingWorkplane.Parse(plane) : null;
        if (frame != null && mode.GetString() is not ("relations" or "containment"))
            throw new DomainException("INVALID_ARGUMENT", "workplane applies to relations and containment; other analysis modes retain their existing WCS semantics.");
        if (mode.GetString() == "containment" && (args.Handles!.Length != 1 || point == null || frame == null && point[2] != 0))
            throw new DomainException("INVALID_ARGUMENT", "Containment requires exactly one handle and one WCS XY/Z0 point.");
        if (frame != null && point != null) DrawingWorkplane.Local(frame, new(point[0], point[1], point[2]));
        return new(args, mode.GetString()!, point, frame);
    }
}
