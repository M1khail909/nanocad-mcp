using System.Text.Json;

namespace NanoCAD.Contracts;

// Internal IPC only. The public MCP tool is capture_view, whose server checks
// document/revision/camera before and after the host-side desktop capture.
public sealed record VisualCaptureBridgeArguments(string BridgeId, string CaptureId, int MaxEdge, bool InlineImage = false)
{
    public const string SavedDrawing = "saved_drawing";
    public const string CurrentDrawing = "current_drawing";
    public string SelectedSource { get; init; } = WindowSource;
    public const string WindowSource = "windows_graphics_capture";
    public bool NativeGraphics { get; init; }
    public bool ExternalPng { get; init; }
    public bool InspectionStyle { get; init; }
    public JsonElement? SolidView { get; init; }
    public const string Inspection = "inspection";
    public bool ViewportOnly { get; init; }
    public CaptureWorldBounds? Bounds { get; init; }
    public string? CameraToken { get; init; }
    public bool RequiresViewport => NativeGraphics || ViewportOnly || Bounds != null;

    public static VisualCaptureBridgeArguments Parse(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object) throw new DomainException("INVALID_ARGUMENT", "Capture request must be an object.");
        string? bridge = null, capture = null, cameraToken = null; int edge = 0; bool inline = false, viewportOnly = false;
        CaptureWorldBounds? bounds = null;
        JsonElement? solidView = null;
        bool native = false, external = false, inspection = false; string selected = WindowSource;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in input.EnumerateObject())
        {
            if (!names.Add(property.Name)) throw new DomainException("INVALID_ARGUMENT", "Duplicate capture argument.");
            switch (property.Name)
            {
                case "solid_view":
                    SolidInspectionView.Parse(property.Value);
                    solidView = property.Value.Clone();
                    break;
                case "drawing_style":
                    if (property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() != Inspection)
                        throw new DomainException("INVALID_ARGUMENT", "Unknown drawing style.");
                    inspection = true;
                    break;
                case "source":
                    if (property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() is not (SavedDrawing or CurrentDrawing or WindowSource))
                        throw new DomainException("INVALID_ARGUMENT", "Unknown capture source.");
                    selected = property.Value.GetString()!; native = selected != WindowSource;
                    break;
                case "raster_pixels":
                    if (property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() != "external_png")
                        throw new DomainException("INVALID_ARGUMENT", "Unknown raster pixel basis.");
                    external = true;
                    break;
                case "bridge_instance_id":
                    if (property.Value.ValueKind != JsonValueKind.String || !Guid.TryParseExact(property.Value.GetString(), "D", out var id) || id == Guid.Empty)
                        throw new DomainException("INVALID_ARGUMENT", "Capture requires an exact bridge instance ID.");
                    bridge = id.ToString("D"); break;
                case "capture_id":
                    if (property.Value.ValueKind != JsonValueKind.String || !Guid.TryParseExact(property.Value.GetString(), "N", out var token) || token == Guid.Empty)
                        throw new DomainException("INVALID_ARGUMENT", "Capture requires a new opaque file token.");
                    capture = token.ToString("N"); break;
                case "inline_image":
                    if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new DomainException("INVALID_ARGUMENT", "inline_image must be boolean.");
                    inline = property.Value.GetBoolean(); break;
                case "viewport_only":
                    if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new DomainException("INVALID_ARGUMENT", "viewport_only must be boolean.");
                    viewportOnly = property.Value.GetBoolean();
                    break;
                case "bounds":
                    bounds = CaptureWorldBounds.Parse(property.Value);
                    break;
                case "expected_camera_token":
                    if (property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() is not { Length: 64 } camera ||
                        camera.Any(c => !(c is >= '0' and <= '9' or >= 'A' and <= 'F')))
                        throw new DomainException("INVALID_ARGUMENT", "expected_camera_token must be an uppercase SHA-256 token.");
                    cameraToken = camera;
                    break;
                case "max_edge":
                    if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt32(out edge) || edge is < 256 or > 2048)
                        throw new DomainException("INVALID_ARGUMENT", "Capture max_edge must be256–2048.");
                    break;
                default: throw new DomainException("INVALID_ARGUMENT", "Unknown capture argument.");
            }
        }
        if (bridge == null || capture == null || edge == 0) throw new DomainException("INVALID_ARGUMENT", "Capture bridge, token and max_edge are required.");
        if (native && (!inline || bounds != null || cameraToken == null))
            throw new DomainException("INVALID_ARGUMENT", "Native graphics capture requires a current camera and an inline whole-view result.");
        if (!native && (bounds == null) != (cameraToken == null))
            throw new DomainException("INVALID_ARGUMENT", "A region capture must include bounds and its observed camera token.");
        if (external && !native) throw new DomainException("INVALID_ARGUMENT", "External raster pixels require a drawing-backed capture.");
        if (solidView != null && (!inspection || selected != CurrentDrawing || external || viewportOnly))
            throw new DomainException("INVALID_ARGUMENT", "solid_view requires current_drawing with drawing_style=inspection and no viewport crop.");
        if (inspection && (!native || external))
            throw new DomainException("INVALID_ARGUMENT", "Inspection style requires a drawing source without raster_pixels.");
        return new(bridge, capture, edge, inline) { ViewportOnly = viewportOnly, Bounds = bounds, CameraToken = cameraToken, NativeGraphics = native, SelectedSource = selected, ExternalPng = external, InspectionStyle = inspection, SolidView = solidView };
    }
}

public static class VisualWorkerReport
{
    public static string? Token(JsonElement report, string name) =>
        report.ValueKind == JsonValueKind.Object && report.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 72 } token &&
        token.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_') ? token : null;

    public static int? Number(JsonElement report, string name) =>
        report.ValueKind == JsonValueKind.Object && report.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) ? number : null;

    public static Dictionary<string, object>? Diagnostics(JsonElement report, string propertyName)
    {
        if (report.ValueKind != JsonValueKind.Object || !report.TryGetProperty(propertyName, out var details) ||
            details.ValueKind != JsonValueKind.Object) return null;
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var name in new[] { "backend", "stage", "wgc_failure", "fallback_failure" })
            if (Token(details, name) is { } token) result.Add(name, token);
        foreach (var name in new[] { "window_dpi", "item_width", "item_height", "content_width", "content_height", "surface_width",
            "surface_height", "pool_resizes", "wgc_hresult", "fallback_hresult" })
            if (Number(details, name) is { } number) result.Add(name, number);
        return result.Count == 0 ? null : result;
    }
}
