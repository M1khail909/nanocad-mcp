using System.Text.Json;
using System.Buffers.Binary;
using System.Text;
using NanoCAD.Contracts;
using NanoCAD.McpServer;

internal static class DrawingCaptureSourceTests
{
    public static async Task Run(Func<string, Func<Task>, Task> test)
    {
        var bridge = Guid.NewGuid().ToString("D");
        var document = Guid.NewGuid().ToString("D");
        string camera = new('A', 64);
        var context = Wire.Element(new { document_id = document, revision = "23", path = "part.dwg", view = new { camera_token = camera } });
        VisualCaptureArguments Args(string source) => VisualCaptureSchema.Parse(Wire.Element(new
        {
            bridge_instance_id = bridge,
            document_id = document,
            expected_revision = "23",
            source
        }));
        JsonElement Remote(string source, string? hash, long? length, string? token = null) => Wire.Element(new
        {
            offscreen_observation = new
            {
                source_kind = source,
                renderer = "native_layout_bitmap",
                document_id = document,
                revision = "23",
                drawing_path = "part.dwg",
                camera = new { camera_token = token ?? camera },
                rendered_bytes_sha256 = hash,
                rendered_bytes_length = length
            }
        });
        static void Reject(Action check)
        {
            try { check(); }
            catch (DomainException error) when (error.Error.code == "CAPTURE_CONTEXT_CHANGED") { return; }
            throw new Exception("An unverified drawing receipt was accepted.");
        }
        await test("detached GS field accepts rounding of the minor pixel axis but rejects a displaced zoom", () =>
        {
            double corrected = 765d * 960 / 439;
            if (!CaptureViewportPixels.RetainsField(960, 439, 1671, 765, corrected, 765) ||
                !CaptureViewportPixels.RetainsField(439, 960, 765, 1671, 765, corrected) ||
                CaptureViewportPixels.RetainsField(960, 439, 1671, 765, corrected + 1, 765) ||
                CaptureViewportPixels.RetainsField(960, 439, 1671, 765, corrected * 1.05, 765 * 1.05) ||
                CaptureViewportPixels.RetainsField(960, 437, 1671, 765, 765d * 960 / 437, 765))
                throw new Exception("Bitmap aspect and camera field agreement are different checks.");
            return Task.CompletedTask;
        });
        await test("drawing sources imply a viewport and maintain separate saved and current geometry provenance", () =>
        {
            foreach (var source in new[] { "saved_drawing", "current_drawing" })
            {
                var args = Args(source);
                if (!args.RequiresViewport || !args.NativeGraphics || args.ViewportOnly || args.CameraToken != null) throw new Exception();
                var receipt = source == "saved_drawing" ? Remote(source, new('b', 64), 101) : Remote(source, null, null);
                if (VisualCaptureService.ReadDrawingObservation(args, receipt, context)?.GetProperty("source_kind").GetString() != source)
                    throw new Exception("The server did not read the bridge receipt.");
                Reject(() => VisualCaptureService.ReadDrawingObservation(args, Wire.Element(new { width = 800, height = 480 }), context));
            }
            if (VisualCaptureService.ReadDrawingObservation(Args("windows_graphics_capture"), Wire.Element(new { }), context) != null)
                throw new Exception("The default window path acquired drawing provenance.");
            return Task.CompletedTask;
        });
        await test("external PNG captures require explicit native drawing and raster provenance", () =>
        {
            VisualCaptureArguments Parse(string source) => VisualCaptureSchema.Parse(Wire.Element(new
            { bridge_instance_id = bridge, document_id = document, expected_revision = "23", source, raster_pixels = "external_png" }));
            var selected = Parse("current_drawing");
            if (!selected.ExternalPng) throw new Exception("External file basis was lost.");
            try { Parse("windows_graphics_capture"); throw new Exception("Window accepted external pixels."); }
            catch (DomainException error) when (error.Error.code == "INVALID_ARGUMENT") { }
            try { VisualCaptureService.ReadDrawingObservation(selected, Remote("current_drawing", null, null), context); throw new Exception("Missing source receipt accepted."); }
            catch (DomainException error) when (error.Error.code == "CAPTURE_RASTER_PIXELS_UNAVAILABLE") { }
            var packet = System.Text.Json.Nodes.JsonNode.Parse(Remote("current_drawing", null, null).GetRawText())!;
            var observation = packet["offscreen_observation"]!;
            observation["raster_pixel_source"] = "external_png";
            observation["referenced_definitions"] = JsonSerializer.SerializeToNode(new
            {
                loaded_raster_insertions = 2,
                external_png_render = new { occurrences = 1, input_set_sha256 = new string('A', 64) }
            });
            try { VisualCaptureService.ReadDrawingObservation(selected, Wire.Element(packet), context); throw new Exception("Incomplete raster accounting accepted."); }
            catch (DomainException error) when (error.Error.code == "CAPTURE_RASTER_PIXELS_UNAVAILABLE") { }
            observation["referenced_definitions"]!["external_png_render"]!["occurrences"] = 2;
            if (!VisualCaptureService.ReadDrawingObservation(selected, Wire.Element(packet), context).HasValue) throw new Exception("External PNG receipt lost.");
            return Task.CompletedTask;
        });
        await test("drawing receipts reject cross-source frames, camera mismatches and undefined saved-file digests", () =>
        {
            var saved = Args("saved_drawing");
            Reject(() => VisualCaptureService.ReadDrawingObservation(saved, Remote("current_drawing", null, null), context));
            Reject(() => VisualCaptureService.ReadDrawingObservation(saved, Remote("saved_drawing", null, 101), context));
            Reject(() => VisualCaptureService.ReadDrawingObservation(saved, Remote("saved_drawing", new('b', 64), 0), context));
            Reject(() => VisualCaptureService.ReadDrawingObservation(saved, Remote("saved_drawing", new('b', 64), 101, new('C', 64)), context));
            Reject(() => VisualCaptureService.ReadDrawingObservation(Args("current_drawing"), Remote("current_drawing", new('b', 64), 101), context));
            return Task.CompletedTask;
        });
        await test("missing external resource pixels carry an explicit frame warning", () =>
        {
            JsonElement Status(string value) => Wire.Element(new { referenced_definitions = new { frame_completeness = value } });
            if (VisualCaptureService.IncompleteReferenceWarning(Status("incomplete_external_references")) is not { } warning ||
                !warning.Contains("CAPTURE_EXTERNAL_REFERENCES_INCOMPLETE", StringComparison.Ordinal) ||
                VisualCaptureService.IncompleteReferenceWarning(Status("placed_external_resources_resolved")) != null ||
                VisualCaptureService.IncompleteReferenceWarning(Wire.Element(new { })) != null) throw new Exception();
            return Task.CompletedTask;
        });
        await test("drawing capture forwards the placed raster orientation warning", () =>
        {
            JsonElement Status(string? warning) => Wire.Element(new { referenced_definitions = new { raster_orientation_warning = warning } });
            const string message = "Check the image against its native pixel frame.";
            if (VisualCaptureService.RasterOrientationWarning(Status(message)) != "CAPTURE_RASTER_ORIENTATION_UNVERIFIED: " + message ||
                VisualCaptureService.RasterOrientationWarning(Status(null)) != null ||
                VisualCaptureService.RasterOrientationWarning(Wire.Element(new { })) != null) throw new Exception();
            return Task.CompletedTask;
        });
        await test("external raster PNG keeps explicit color and preserves untagged pixel data after native scanline conversion", () =>
        {
            // Actual 4x2 RGBA input and GDI+ RotateNoneFlipY output, including
            // nonzero RGB at zero alpha. The encoder synthesized sRGB and gAMA.
            var source = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAQAAAACCAYAAAB/qH1jAAAAIklEQVR4nGOcqSTIwMDAwMjAwFDHwMDQwMjj8xEm8BdEAwBFqAQWle2tcwAAAABJRU5ErkJggg==");
            var transformed = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAQAAAACCAYAAAB/qH1jAAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAAAoSURBVBhXY+Dx+cjA4/ORkcfn4z8en4//GWYqCYIw40wlwfqZSoL/AcxlC9Jy25GqAAAAAElFTkSuQmCC");
            var keyed = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAABnRSTlMArQA0AE3NHizXAAAAFklEQVR4nGNYa+LLyMTMYCbNutbEFwATZQK5tZfY7gAAAABJRU5ErkJggg==");
            byte[] Chunk(string tag, byte[] data)
            {
                var chunk = new byte[data.Length + 12];
                BinaryPrimitives.WriteInt32BigEndian(chunk, data.Length);
                Encoding.ASCII.GetBytes(tag).CopyTo(chunk, 4); data.CopyTo(chunk, 8);
                uint crc = uint.MaxValue;
                foreach (byte b in chunk.AsSpan(4, data.Length + 4))
                {
                    crc ^= b;
                    for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xEDB88320U : 0U);
                }
                BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(chunk.Length - 4), ~crc);
                return chunk;
            }
            byte[] With(byte[] tags) => [.. source[..33], .. tags, .. source[33..]];
            var tags = new List<byte>();
            tags.AddRange(Chunk("sRGB", [3])); tags.AddRange(Chunk("gAMA", [0, 0, 177, 143]));
            var chroma = new byte[32];
            int[] xy = [31270, 32900, 64000, 33000, 30000, 60000, 15000, 6000];
            for (int i = 0; i < xy.Length; i++) BinaryPrimitives.WriteInt32BigEndian(chroma.AsSpan(i * 4), xy[i]);
            tags.AddRange(Chunk("cHRM", chroma));
            foreach (var originalTags in new[] { Array.Empty<byte>(), tags.ToArray() })
            {
                using var original = new MemoryStream(With(originalTags)); using var encoded = new MemoryStream(transformed); using var output = new MemoryStream();
                ExternalRasterPng.Validate(original, 4, 2, default);
                ExternalRasterPng.PreserveColorMetadata(original, encoded, output, default);
                // The GDI+ fixture's 13-byte sRGB and 16-byte gAMA follow IHDR.
                byte[] expected = [.. transformed[..33], .. originalTags, .. transformed[62..]];
                if (!output.ToArray().SequenceEqual(expected) || original.Position != 0 || encoded.Position != 0)
                    throw new Exception("The original color chunks or encoded pixels changed.");
                ExternalRasterPng.Validate(output, 4, 2, default);
            }
            void Unavailable(byte[] bytes, int width = 4)
            {
                using var input = new MemoryStream(bytes);
                try { ExternalRasterPng.Validate(input, width, 2, default); }
                catch (DomainException e) when (e.Error.code == "CAPTURE_RASTER_PIXELS_UNAVAILABLE")
                {
                    if (input.Position != 0) throw new Exception("PNG refusal left the input in the middle of a chunk.");
                    return;
                }
                throw new Exception("Expected a PNG format refusal and a rewound stream.");
            }
            using var rgb = new MemoryStream(keyed); ExternalRasterPng.Validate(rgb, 2, 2, default);
            Unavailable(source, 5); Unavailable(source[..^1]);
            var corrupt = (byte[])source.Clone(); corrupt[29] ^= 1; Unavailable(corrupt);
            var deep = source[16..29]; deep[8] = 16;
            Unavailable([.. source[..8], .. Chunk("IHDR", deep), .. source[33..]]);
            foreach (string special in new[] { "acTL", "iCCP", "eXIf", "cICP" }) Unavailable(With(Chunk(special, [0])));
            using var stopped = new MemoryStream(source);
            try { ExternalRasterPng.Validate(stopped, 4, 2, new CancellationToken(true)); throw new Exception("Cancellation was ignored."); }
            catch (OperationCanceledException) { if (stopped.Position != 0) throw new Exception("PNG cancellation did not rewind."); }
            return Task.CompletedTask;
        });
    }
}
