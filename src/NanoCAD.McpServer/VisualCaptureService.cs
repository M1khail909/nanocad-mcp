using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using NanoCAD.Contracts;
using NanoCAD.Ipc;

namespace NanoCAD.McpServer;

public static class VisualCaptureService
{
    public const int MaxPngBytes = 600 * 1024;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    // Only a hint about observation quality. Identical pixels after a camera
    // change cannot prove that the CAD view has rendered the new state.
    private sealed record CaptureFingerprint(string Bridge, string Document, string Camera, string Sha256, bool ViewportOnly, CaptureWorldBounds? Bounds, string Source, string? RasterInputs, bool Inspection);
    private static CaptureFingerprint? _lastCapture;
    internal static string? IncompleteReferenceWarning(JsonElement observation)
    {
        if (!observation.TryGetProperty("referenced_definitions", out var refs) || refs.ValueKind != JsonValueKind.Object ||
            !refs.TryGetProperty("frame_completeness", out var status) || status.ValueKind != JsonValueKind.String ||
            status.GetString() != "incomplete_external_references") return null;
        return "CAPTURE_EXTERNAL_REFERENCES_INCOMPLETE: A placed external drawing, raster image or underlay could not be verified. " +
            "Its outline or an empty area may appear in this frame. Inspect offscreen_observation.referenced_definitions for affected insertions.";
    }
    internal static string? RasterOrientationWarning(JsonElement observation)
    {
        if (!observation.TryGetProperty("referenced_definitions", out var refs) || refs.ValueKind != JsonValueKind.Object ||
            !refs.TryGetProperty("raster_orientation_warning", out var warning) || warning.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(warning.GetString())) return null;
        return "CAPTURE_RASTER_ORIENTATION_UNVERIFIED: " + warning.GetString();
    }
    public static void RequireContext(VisualCaptureArguments args, JsonElement data)
    {
        if (data.GetProperty("document_id").GetString() != args.DocumentId) throw new DomainException("DOCUMENT_NOT_ACTIVE", "The requested document is not active; capture was refused.");
        if (data.GetProperty("revision").GetString() != args.Revision) throw new DomainException("REVISION_MISMATCH", "Read the current document revision before requesting an image.");
        if (args.CameraToken != null && (!data.TryGetProperty("view", out var view) || view.ValueKind != JsonValueKind.Object ||
            !view.TryGetProperty("camera_token", out var token) || token.GetString() != args.CameraToken))
            throw new DomainException("CAMERA_CONTEXT_CHANGED", "The requested camera context is no longer current or cannot be verified.", true);
    }
    public static void RequireUnchanged(JsonElement before, JsonElement after)
    {
        if (!JsonElement.DeepEquals(before, after)) throw new DomainException("CAPTURE_CONTEXT_CHANGED", "The document context changed during capture; the image was discarded.", true);
    }

    public static JsonElement? ReadDrawingObservation(VisualCaptureArguments args, JsonElement remote, JsonElement beforeData)
    {
        if (!args.NativeGraphics) return null;
        static string? Text(JsonElement data, string key) =>
            data.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (!remote.TryGetProperty("offscreen_observation", out var observed) || observed.ValueKind != JsonValueKind.Object ||
            Text(observed, "source_kind") != args.SelectedSource || Text(observed, "renderer") != (args.SolidView == null ? "native_layout_bitmap" : SolidInspectionView.Renderer) || Text(observed, "document_id") != args.DocumentId ||
            Text(observed, "drawing_path") != Text(beforeData, "path") ||
            !observed.TryGetProperty("camera", out var receiptCamera) || receiptCamera.ValueKind != JsonValueKind.Object ||
            Text(receiptCamera, "camera_token") != Text(beforeData.GetProperty("view"), "camera_token") ||
            beforeData.TryGetProperty("render_camera", out var renderCamera) &&
                (!observed.TryGetProperty("render_camera", out var renderedCamera) || !JsonElement.DeepEquals(renderCamera, renderedCamera) ||
                 Text(observed, "camera_source") != (args.SolidView != null ? "solid_view" : renderCamera.ValueKind == JsonValueKind.Null ? "editor_view" : "native_model_view")) ||
            Text(observed, "revision") != args.Revision ||
            !observed.TryGetProperty("rendered_bytes_sha256", out var rendered) ||
            !observed.TryGetProperty("rendered_bytes_length", out var length) ||
            (args.SelectedSource == VisualCaptureBridgeArguments.SavedDrawing
             ? rendered.ValueKind != JsonValueKind.String || rendered.GetString() is not { Length: 64 } dwgDigest ||
               !dwgDigest.All(Uri.IsHexDigit) || length.ValueKind != JsonValueKind.Number || !length.TryGetInt64(out var size) || size <= 0
             : rendered.ValueKind != JsonValueKind.Null || length.ValueKind != JsonValueKind.Null))
            throw new DomainException("CAPTURE_CONTEXT_CHANGED", "The bridge's offscreen source, drawing, camera or saved digest differs.", true);
        if (args.SolidView is { } solid &&
            (!observed.TryGetProperty("solid_view", out var actual) || !JsonElement.DeepEquals(actual, solid) ||
             !observed.TryGetProperty("projection", out var projection) || projection.ValueKind != JsonValueKind.Object))
            throw new DomainException("CAPTURE_CONTEXT_CHANGED", "The bridge did not confirm the selected solids and projection.", true);
        if (Text(observed, "drawing_style") != (args.InspectionStyle ? VisualCaptureBridgeArguments.Inspection : null))
            throw new DomainException("CAPTURE_CONTEXT_CHANGED", "The bridge rendered a different drawing style.", true);
        if (args.ExternalPng && (Text(observed, "raster_pixel_source") != "external_png" ||
            !observed.TryGetProperty("referenced_definitions", out var references) || references.ValueKind != JsonValueKind.Object ||
            !references.TryGetProperty("external_png_render", out var pixels) || pixels.ValueKind != JsonValueKind.Object ||
            Text(pixels, "input_set_sha256") is not { Length: 64 } inputs || !inputs.All(Uri.IsHexDigit) ||
            !pixels.TryGetProperty("occurrences", out var count) || count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out int occurrences) || occurrences <= 0 ||
            !references.TryGetProperty("loaded_raster_insertions", out var loaded) || loaded.ValueKind != JsonValueKind.Number ||
            !loaded.TryGetInt32(out int resolved) || resolved != occurrences))
            throw new DomainException("CAPTURE_RASTER_PIXELS_UNAVAILABLE", "The bridge did not confirm drawing geometry with external PNG pixels.");
        return observed.Clone();
    }

    public static void RequireCaptureArea(VisualCaptureArguments args, JsonElement result, string? nativeCameraToken = null)
    {
        if (args.NativeGraphics)
        {
            if (!result.TryGetProperty("source", out var source) || source.ValueKind != JsonValueKind.String || source.GetString() != args.SelectedSource)
                throw new DomainException("NATIVE_GRAPHICS_UNAVAILABLE", "The bridge did not confirm the offscreen render of the drawing.");
            if (nativeCameraToken == null || !result.TryGetProperty("capture_camera_token", out var token) || token.ValueKind != JsonValueKind.String || token.GetString() != nativeCameraToken)
                throw new DomainException("CAPTURE_CONTEXT_CHANGED", "The native bitmap did not confirm the observed camera.", true);
        }
        bool viewportOnly = result.TryGetProperty("viewport_only", out var viewport) && viewport.ValueKind == JsonValueKind.True;
        if (viewportOnly != args.RequiresViewport)
            throw new DomainException(args.Bounds == null ? "CAPTURE_VIEWPORT_UNAVAILABLE" : "CAPTURE_BOUNDS_UNAVAILABLE",
                "The bridge did not confirm the requested capture area.");
        if (viewportOnly && (!result.TryGetProperty("capture_document_id", out var document) || document.ValueKind != JsonValueKind.String || document.GetString() != args.DocumentId ||
            !result.TryGetProperty("capture_revision", out var revision) || revision.ValueKind != JsonValueKind.String || revision.GetString() != args.Revision))
            throw new DomainException("CAPTURE_CONTEXT_CHANGED", "The observed viewport belongs to another document or revision.", true);
        bool hasBounds = result.TryGetProperty("capture_bounds", out var bounds) && bounds.ValueKind != JsonValueKind.Null;
        if (args.Bounds == null && !hasBounds) return;

        DomainException Invalid() => new("CAPTURE_BOUNDS_UNAVAILABLE", "The bridge did not confirm the requested WCS bounds and crop dimensions.");
        int Pixels(string name) => result.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out int pixels) && pixels > 0 ? pixels : throw Invalid();
        if (!hasBounds || args.Bounds == null) throw Invalid();
        CaptureWorldBounds reported;
        try { reported = CaptureWorldBounds.Parse(bounds); }
        catch (DomainException) { throw Invalid(); }
        if (reported != args.Bounds || !result.TryGetProperty("crop_pixels", out var pixels) || CapturePixelRect.Read(pixels) is not { } crop ||
            !crop.Fits(Pixels("viewport_width"), Pixels("viewport_height")) ||
            crop.right - crop.left != Pixels("source_width") || crop.bottom - crop.top != Pixels("source_height")) throw Invalid();
    }
    public static (string Frame, string Start) CaptureTiming(JsonElement frame)
    {
        bool Ticks(string name, out long ticks)
        {
            ticks = -1;
            return frame.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
                long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out ticks) && ticks >= 0;
        }
        if (!Ticks("frame_system_relative_ticks", out var captured) || !Ticks("capture_started_system_relative_ticks", out var start) || captured < start)
            throw new DomainException("CAPTURE_STALE_FRAME", "The frame timestamp is unavailable or predates this capture session.");
        return (captured.ToString(CultureInfo.InvariantCulture), start.ToString(CultureInfo.InvariantCulture));
    }
    public static void RequirePng(byte[] png, int width, int height, int maxEdge)
    {
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (png.Length < 33 || png.Length > MaxPngBytes || !png.AsSpan(0, 8).SequenceEqual(signature) || !png.AsSpan(12, 4).SequenceEqual("IHDR"u8) ||
            BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(8, 4)) != 13 ||
            BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)) != width || BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)) != height ||
            width < 1 || height < 1 || width > maxEdge || height > maxEdge || !HasCompletePngData(png))
            throw new DomainException("CAPTURE_IMAGE_LIMIT", "PNG is invalid or exceeds the image budget; request a smaller max_edge.");
    }

    private static bool HasCompletePngData(ReadOnlySpan<byte> png)
    {
        bool hasImageData = false;
        var chunks = png[33..];
        while (chunks.Length >= 12)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(chunks);
            if (length < 0 || length > chunks.Length - 12) return false;
            var type = chunks.Slice(4, 4);
            if (type.SequenceEqual("IEND"u8)) return hasImageData && length == 0 && chunks.Length == 12;
            if (type.SequenceEqual("IHDR"u8)) return false;
            if (type.SequenceEqual("IDAT"u8) && length > 0) hasImageData = true;
            chunks = chunks[(12 + length)..];
        }
        return false;
    }
    public static byte[] DecodeImage(JsonElement remote, int width, int height, int maxEdge)
    {
        if (!remote.TryGetProperty("png_base64", out var value) || value.ValueKind != JsonValueKind.String)
            throw new DomainException("CAPTURE_UNAVAILABLE", "The loaded bridge does not provide inline images. Update the bridge and restart nanoCAD after saving drawings.");
        string encoded = value.GetString()!;
        if (encoded.Length > ((MaxPngBytes + 2) / 3) * 4) throw new DomainException("CAPTURE_IMAGE_LIMIT", "Encoded image exceeds the capture budget.");
        byte[] png;
        try { png = Convert.FromBase64String(encoded); }
        catch (FormatException) { throw new DomainException("CAPTURE_FAILED", "The bridge returned an invalid image encoding."); }
        RequirePng(png, width, height, maxEdge);
        return png;
    }
    internal static (int Width, int Height, int SourceWidth, int SourceHeight) ReadFrame(
        JsonElement remote, string captureId, int processId)
    {
        if (remote.ValueKind != JsonValueKind.Object ||
            !remote.TryGetProperty("capture_id", out var token) || token.ValueKind != JsonValueKind.String ||
            !remote.TryGetProperty("process_id", out var pid) || pid.ValueKind != JsonValueKind.Number || !pid.TryGetInt32(out int reportedPid))
            throw new DomainException("PROTOCOL_MISMATCH", "The bridge capture response is missing a valid capture ID or process ID.");
        if (token.GetString() != captureId || reportedPid != processId)
            throw new DomainException("CAPTURE_FAILED", "Bridge capture token or process identity differs.");

        int Pixels(string field) =>
            remote.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out int pixels) && pixels > 0 ? pixels :
            throw new DomainException("PROTOCOL_MISMATCH", $"The bridge capture response is missing a valid '{field}' dimension.");
        return (Pixels("width"), Pixels("height"), Pixels("source_width"), Pixels("source_height"));
    }

    internal static bool IsSupportedHostProcessName(string processName) =>
        string.Equals(processName, "nCad", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(processName, "nCadS", StringComparison.OrdinalIgnoreCase);

    private static IntPtr Target(Descriptor descriptor, IntPtr expected = default)
    {
        using var p = Process.GetProcessById(descriptor.process_id);
        if (p.HasExited || p.StartTime.ToUniversalTime().Ticks != descriptor.process_start_utc_ticks || p.SessionId != descriptor.session_id ||
            !IsSupportedHostProcessName(p.ProcessName)) throw new DomainException("BRIDGE_UNAVAILABLE", "nanoCAD process identity changed.");
        var handle = p.MainWindowHandle;
        GetWindowThreadProcessId(handle, out uint owner);
        if (handle == IntPtr.Zero || !IsWindow(handle) || owner != (uint)descriptor.process_id || expected != IntPtr.Zero && handle != expected || !IsWindowVisible(handle) || IsIconic(handle))
            throw new DomainException("CAPTURE_WINDOW_UNAVAILABLE", "The expected nanoCAD main window is unavailable.");
        if (!IsWindowEnabled(handle)) throw new DomainException("HOST_BUSY", "Close the modal dialog before requesting a document image.", true);
        return handle;
    }
    internal static VisualCaptureArguments? Fallback(VisualCaptureArguments args, string? code) =>
        code == "DRAWING_CLONE_UNSAFE" && args is
        {
            FallbackToViewport: true, NativeGraphics: true, SelectedSource: VisualCaptureBridgeArguments.CurrentDrawing,
            SolidView: null, InspectionStyle: false, ExternalPng: false, Bounds: null
        }
        ? args with { SelectedSource = VisualCaptureBridgeArguments.WindowSource, NativeGraphics = false, ViewportOnly = true, FallbackToViewport = false }
        : null;

    public static async Task<(Result Result, byte[] Image)> CaptureAsync(BridgeClient client, string id, JsonElement input, CancellationToken cancellation)
    {
        var args = VisualCaptureSchema.Parse(input);
        if (!await Gate.WaitAsync(0, cancellation)) throw new DomainException("CAPTURE_IN_PROGRESS", "Another image capture is in progress.", true);
        string captureId = Guid.NewGuid().ToString("N");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation); deadline.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            var descriptor = Discovery.Choose(args.BridgeId);
            async Task<Result> Context()
            {
                var response = await client.CallAsync(descriptor, new Request(Wire.Version, Guid.NewGuid().ToString("D"), "get_document", 2000, Wire.Element(new { bridge_instance_id = args.BridgeId, include_view = true })), deadline.Token);
                if (!response.success) throw new DomainException(response.error!.code, response.error.message, response.error.retryable, response.error.details);
                return response;
            }
            var before = await Context(); var beforeData = Wire.Element(before.data!); RequireContext(args, beforeData);
            IntPtr window = IntPtr.Zero;
            try { window = Target(descriptor); }
            catch (DomainException e) when (e.Error.code == "CAPTURE_WINDOW_UNAVAILABLE")
            {
                // An isolated MCP process can share the bridge's Windows
                // session and token while still having a different desktop.
                // The bridge can launch the same WGC worker in nanoCAD's own
                // desktop; it never sends input or CAD commands.
            }
            string started = DateTime.UtcNow.ToString("O");
            // An MCP server may discover the host HWND while its own desktop
            // still cannot render the CAD graphics surface. The bridge lives
            // in nanoCAD's desktop, so use its read-only WGC worker in both
            // cases. Keep the server-side window identity check when possible.
            var workerInput = new JsonObject
            {
                ["bridge_instance_id"] = args.BridgeId,
                ["capture_id"] = captureId,
                ["max_edge"] = args.MaxEdge,
                ["inline_image"] = true
            };
            if (args.ViewportOnly) workerInput["viewport_only"] = true;
            if (args.NativeGraphics)
            {
                if (!beforeData.TryGetProperty("view", out var activeView) || activeView.ValueKind != JsonValueKind.Object ||
                    !activeView.TryGetProperty("camera_token", out var snapshotToken) || snapshotToken.ValueKind != JsonValueKind.String)
                    throw new DomainException("NATIVE_GRAPHICS_UNAVAILABLE", "The active viewport camera could not be verified.");
                workerInput["source"] = args.SelectedSource;
                if (args.InspectionStyle) workerInput["drawing_style"] = VisualCaptureBridgeArguments.Inspection;
                if (args.SolidView is { } solid) workerInput["solid_view"] = JsonNode.Parse(solid.GetRawText());
                if (args.ExternalPng) workerInput["raster_pixels"] = "external_png";
                workerInput["expected_camera_token"] = snapshotToken.GetString();
            }
            if (args.Bounds is { } bounds)
            {
                if (!beforeData.TryGetProperty("view", out var beforeCamera) || beforeCamera.ValueKind != JsonValueKind.Object ||
                    !beforeCamera.TryGetProperty("camera_token", out var observedToken) || observedToken.ValueKind != JsonValueKind.String)
                    throw new DomainException("CAPTURE_BOUNDS_UNAVAILABLE", "The current camera could not be verified for WCS bounds capture.");
                workerInput["bounds"] = JsonSerializer.SerializeToNode(bounds.ToWire(), Wire.Json);
                workerInput["expected_camera_token"] = observedToken.GetString();
            }
            var response = await client.CallAsync(descriptor, new Request(Wire.Version, Guid.NewGuid().ToString("D"), "capture_window", 9000,
                Wire.Element(workerInput)), deadline.Token);
            var fallback = Fallback(args, response.error?.code);
            if (fallback != null)
            {
                var refreshed = await Context();
                RequireUnchanged(beforeData, Wire.Element(refreshed.data!));
                args = fallback;
                captureId = Guid.NewGuid().ToString("N");
                response = await client.CallAsync(descriptor, new Request(Wire.Version, Guid.NewGuid().ToString("D"),
                    "capture_window", 9000, Wire.Element(new
                    {
                        bridge_instance_id = args.BridgeId,
                        capture_id = captureId,
                        max_edge = args.MaxEdge,
                        inline_image = true,
                        viewport_only = true
                    })), deadline.Token);
            }
            if (args.RequiresViewport && response.error is { code: "INVALID_ARGUMENT", message: "Unknown capture argument." })
                throw args.NativeGraphics ? new DomainException("NATIVE_GRAPHICS_UNAVAILABLE", "The loaded bridge does not support native graphics capture.") : args.Bounds != null
                    ? new DomainException("CAPTURE_BOUNDS_UNAVAILABLE", "The loaded bridge does not support WCS bounds capture.")
                    : new DomainException("CAPTURE_VIEWPORT_UNAVAILABLE", "The loaded bridge does not support viewport-only capture.");
            if (!response.success) throw new DomainException(response.error!.code, response.error.message, response.error.retryable, response.error.details);
            var remote = Wire.Element(response.data!);
            var (width, height, sourceWidth, sourceHeight) = ReadFrame(remote, captureId, descriptor.process_id);
            RequireCaptureArea(args, remote, args.NativeGraphics ? beforeData.GetProperty("view").GetProperty("camera_token").GetString() : null);
            var offscreenObservation = ReadDrawingObservation(args, remote, beforeData);
            var (timestamp, captureStart) = CaptureTiming(remote);
            byte[] png = DecodeImage(remote, width, height, args.MaxEdge);
            if (window != IntPtr.Zero) Target(descriptor, window);
            var after = await Context(); var afterData = Wire.Element(after.data!); RequireUnchanged(beforeData, afterData);
            if (window != IntPtr.Zero) Target(descriptor, window);
            bool cameraVerified = afterData.TryGetProperty("view", out var camera) && camera.ValueKind == JsonValueKind.Object;
            string digest = Convert.ToHexString(SHA256.HashData(png));
            string cameraToken = cameraVerified && camera.TryGetProperty("camera_token", out var token) && token.ValueKind == JsonValueKind.String
                ? token.GetString() ?? "" : "";
            var previous = _lastCapture;
            string? rasterInputs = args.ExternalPng ? offscreenObservation!.Value.GetProperty("referenced_definitions")
                .GetProperty("external_png_render").GetProperty("input_set_sha256").GetString() : null;
            bool identicalAfterCameraChange = args.SolidView == null && previous != null && previous.Inspection == args.InspectionStyle && previous.Bridge == args.BridgeId && previous.Document == args.DocumentId &&
                previous.Source == args.SelectedSource && previous.RasterInputs == rasterInputs && previous.ViewportOnly == args.RequiresViewport && previous.Bounds == args.Bounds && previous.Camera.Length > 0 && cameraToken.Length > 0 && previous.Camera != cameraToken && previous.Sha256 == digest;
            _lastCapture = args.SolidView != null ? null : new(args.BridgeId, args.DocumentId, cameraToken, digest, args.RequiresViewport, args.Bounds, args.SelectedSource, rasterInputs, args.InspectionStyle);
            string scope = args.SolidView != null ? "projected_current_solid_geometry" : args.NativeGraphics ? args.SelectedSource + "_render_with_current_camera" : args.Bounds != null ? "native_viewport_wcs_bounds_observation" :
                args.ViewportOnly ? "native_viewport_observation" : "main_window_observation";
            var diagnostics = args.NativeGraphics ? null : VisualWorkerReport.Diagnostics(remote, "capture_diagnostics");
            if (diagnostics?.GetValueOrDefault("backend") is "desktop_bitblt") scope += "_from_visible_desktop";
            var data = new
            {
                frame_id = id,
                source = args.NativeGraphics ? args.SelectedSource : VisualCaptureBridgeArguments.WindowSource,
                mime_type = "image/png",
                width,
                height,
                source_width = sourceWidth,
                source_height = sourceHeight,
                png_sha256 = digest,
                process_id = descriptor.process_id,
                process_start_utc_ticks = descriptor.process_start_utc_ticks.ToString(CultureInfo.InvariantCulture),
                started_at_utc = started,
                completed_at_utc = DateTime.UtcNow.ToString("O"),
                frame_system_relative_ticks = timestamp,
                capture_started_system_relative_ticks = captureStart,
                capture_diagnostics = diagnostics,
                document = afterData,
                document_metadata_unchanged = true,
                camera_consistency = cameraVerified ? "camera_metadata_unchanged" : "unverified",
                scope = scope + "; camera metadata comparison is not an atomic model-render synchronization barrier"
            };
            var warnings = identicalAfterCameraChange
                ? new[]{"Visual observation only: verify dimensions and write outcomes with exact APIs; separate dialogs/menus may be absent.",
                    "CAPTURE_IDENTICAL_AFTER_CAMERA_CHANGE: Pixels match the previous frame despite a different camera token. Inspect the actual image; rendering may not have updated. This does not imply a CAD write failure."}
                : new[] { "Visual observation only: verify dimensions and write outcomes with exact APIs; separate dialogs/menus may be absent." };
            if (fallback != null)
                warnings = [.. warnings, "DRAWING_CLONE_UNSAFE: captured the nanoCAD viewport instead. Editor overlays may be visible."];
            object resultData = data;
            if (offscreenObservation is { } observation)
            {
                if (args.SolidView != null)
                    warnings = warnings.Append("Explicit drawing projection. Only selected solids are shown. Edges include hidden geometry. Verify sizes in native measurements.").ToArray();
                if (IncompleteReferenceWarning(observation) is { } referenceWarning)
                    warnings = warnings.Append(referenceWarning).ToArray();
                if (RasterOrientationWarning(observation) is { } orientationWarning)
                    warnings = warnings.Append(orientationWarning).ToArray();
                var drawing = JsonSerializer.SerializeToNode(data, Wire.Json)!.AsObject();
                drawing["offscreen_observation"] = JsonNode.Parse(observation.GetRawText());
                resultData = drawing;
            }
            if (args.Bounds != null)
            {
                var regionData = JsonSerializer.SerializeToNode(data, Wire.Json)!.AsObject();
                foreach (string field in new[] { "capture_bounds", "crop_pixels", "viewport_width", "viewport_height" })
                    regionData[field] = JsonNode.Parse(remote.GetProperty(field).GetRawText());
                resultData = regionData;
            }
            return (Result.Ok(id, resultData, after.context, warnings), png);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { throw new DomainException("CAPTURE_TIMEOUT", "Capture deadline expired; only the visual worker was stopped.", true); }
        catch (InvalidOperationException) { throw new DomainException("CAPTURE_FAILED", "Window capture or its context could not be verified."); }
        finally
        {
            Gate.Release();
        }
    }
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(IntPtr window);
}
