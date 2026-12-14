using System.Text.Json;
using NanoCAD.Contracts;
using NanoCAD.McpServer;
using NanoCADBridge;

internal static class FieldDraftingTests
{
    static void Check(bool condition, string reason)
    {
        if (!condition) throw new Exception(reason);
    }

    static void Poll() { }

    public static async Task Run(Func<string, Func<Task>, Task> test)
    {
        await test("Reopened count increase retains prior overlapping inserts and unique added positions", () =>
        {
            static double[] At(double x) => [1, 0, 0, x, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
            static ArrayPlacement.Run Prior() => new(2, "AA", new() { [0] = 1, [1] = 2 },
                new() { ["B"] = At(7), ["A"] = At(0), ["C"] = At(7) });
            static ArrayPlacement.Run Added() => new(3, "AA", new() { [2] = 1, [1] = 2, [0] = 1 },
                new() { ["D"] = At(14), ["A"] = At(0), ["C"] = At(7), ["B"] = At(7) });
            bool Accepted(ArrayPlacement.Run after) => after.RetainsPriorDuplicates(Prior(), Poll);
            Check(Accepted(Added()), "Unchanged native repeats should be disclosed separately.");
            Check(!Accepted(Prior()) && !Accepted(Added() with { Owner = "AB" }), "Missing growth or replaced source.");
            var moved = Added();
            moved.Inserts["A"] = At(1);
            Check(!Accepted(moved), "Original placement changed.");
            var swapped = Added();
            swapped.Inserts.Remove("B");
            swapped.Inserts["E"] = At(7);
            Check(!Accepted(swapped), "A replacement at the same position lost the original ID.");
            var stale = Added();
            stale.Inserts["D"] = At(7);
            Check(!Accepted(stale), "New insert at old position accepted.");
            var rotated = Added();
            rotated.Inserts["B"][0] = -1;
            Check(!Accepted(rotated), "Changed orientation accepted.");
            var bad = Added();
            bad.Locators[1] = 1; bad.Locators[2] = 2;
            Check(!Accepted(bad), "New duplicate locator accepted.");
            var invalid = Added();
            invalid.Inserts["D"] = At(double.NaN);
            Check(!Accepted(invalid), "Invalid placement accepted.");
            return Task.CompletedTask;
        });

        await test("Measure verifies physical stations independently of the stored count and pitch", () =>
        {
            (double, double)[] observed = [(64, 0), (0, 0), (48, 0), (32, 0), (16, 0)];
            var original = ArrayPlacement.Measure(observed, 5, 16, 82, Poll);
            Check(original is { state: "matches", minimum_spacing: 16, maximum_spacing: 16, reason: null } &&
                ArrayPlacement.PitchWarning(original, true) == null, "Unordered native insertions were rejected.");
            var stale = ArrayPlacement.Measure(observed, 5, 19, 82, Poll);
            Check(stale is { state: "mismatch", stored_spacing: 19, minimum_spacing: 16, maximum_spacing: 16 } &&
                ArrayPlacement.PitchWarning(stale, true)?.StartsWith("NATIVE_ARRAY_ITEM_REGENERATION_MISMATCH:") == true,
                "Old 16 mm spacing was accepted after a 19 mm edit.");
            var missing = ArrayPlacement.Measure(observed, 6, 16, 82, Poll);
            Check(missing is { state: "unavailable", minimum_spacing: null, maximum_spacing: null } &&
                ArrayPlacement.PitchWarning(missing, true) != null, "Missing insertion was not detected.");
            (double, double)[] moved = [(76, 0), (19, 0), (38, 0), (57, 0), (0, 0)];
            Check(ArrayPlacement.Measure(moved, 5, 19, 82, Poll).state == "matches", "Correct new placement was rejected.");
            Check(ArrayPlacement.Measure(moved.Select(p => (82 - p.Item1, 0d)).ToArray(), 5, 19, 82, Poll).state == "matches",
                "A reversed path direction was rejected.");
            Check(ArrayPlacement.Measure(moved, 5, 19, 75, Poll).state == "unavailable", "Path overrun was accepted.");
            Check(ArrayPlacement.Measure(moved.Select(p => (p.Item1 + 3, 0d)).ToArray(), 5, 19, 82, Poll).state == "unavailable",
                "A translated whole set matched the path start.");
            moved[2] = (39, 0);
            Check(ArrayPlacement.Measure(moved, 5, 19, 82, Poll) is { state: "mismatch", minimum_spacing: 18, maximum_spacing: 20 },
                "An average gap hid an uneven physical pitch.");
            foreach (var wrong in new[] { (38d, .01), (57d, 0d), (double.NaN, 0d), (38d, double.NaN) })
            {
                moved[2] = wrong;
                Check(ArrayPlacement.Measure(moved, 5, 19, 82, Poll).state != "matches", "An invalid physical station was accepted.");
            }
            return Task.CompletedTask;
        });

        await test("Published path observation distinguishes an actual pitch mismatch from unavailable geometry", () =>
        {
            var schema = ToolCatalog.Tools.Single(t => t.Name == "nanocad.inspect_objects").OutputSchema!.Value;
            var fields = schema.GetProperty("$defs").GetProperty("block_reference").GetProperty("properties")
                .GetProperty("associative_array").GetProperty("oneOf").EnumerateArray()
                .Select(o => o.GetProperty("properties")).Single(p => p.GetProperty("kind").GetProperty("const").GetString() == "path");
            var items = fields.GetProperty("item_geometry_observation").GetProperty("anyOf")[0].GetProperty("properties");
            var pitch = items.GetProperty("pitch_observation");
            var states = pitch.GetProperty("properties").GetProperty("state").GetProperty("enum").EnumerateArray()
                .Select(e => e.GetString()).ToHashSet();
            Check(states.SetEquals(["matches", "mismatch", "unavailable"]), "Unexpected pitch states.");
            var stored = Wire.Element(ArrayPlacement.Measure([(0, 0), (16, 0)], 2, 19, 82, Poll));
            Check(pitch.GetProperty("required").EnumerateArray().Select(s => s.GetString()).ToHashSet()
                .SetEquals(stored.EnumerateObject().Select(p => p.Name)), "The published pitch observation and readback differ.");
            return Task.CompletedTask;
        });

        await test("Polar verifies actual anchor positions around an offset center and preserves signed partial steps", () =>
        {
            var center = new Point2(155, 50);
            static Point2 OnRing(double degrees) => new(155 + 30 * Math.Cos(degrees * Math.PI / 180),
                50 + 30 * Math.Sin(degrees * Math.PI / 180));
            var ring = Enumerable.Range(0, 6).Select(i => OnRing(i * 60)).Reverse().ToArray();
            bool Match() => ArrayPlacement.Polar(ring, center, 6, 30, 0, 60, Poll);
            Check(Match(), "The requested offset ring was rejected.");
            ring[^1] = new Point2(370, 100);
            Check(!Match(), "A world-space seed offset was applied twice.");
            ring[^1] = ring[0];
            Check(!Match(), "Repeated holes replaced a missing station.");
            Point2[] partial = [OnRing(-75), OnRing(15), OnRing(-30)];
            Check(ArrayPlacement.Polar(partial, center, 3, 30, 375, -45, Poll), "Signed wraparound was not handled.");
            Check(!ArrayPlacement.Polar(partial, center, 3, 30, 15, 45, Poll), "Reversed partial arc was accepted.");
            return Task.CompletedTask;
        });

        await test("Frame XData accepts only requested typed overrides and preserves foreign apps, reactors and dimvars", () =>
        {
            var requested = Wire.Element(new { codes = "TWIN GAUGE", text_height = 3.0 });
            static object Tag(int code, object value) => new { code, value };
            static JsonElement Data(int key, object height, string note = "A", string reactor = "A3", int scale = 2,
                bool duplicate = false)
            {
                var values = new List<object>
                {
                    Tag(1001, "APP"), Tag(1000, note), Tag(1001, "ACAD"), Tag(1000, "DSTYLE"), Tag(1002, "{"),
                    Tag(1070, 40), Tag(1040, NativeMetadataValues.Real(scale)), Tag(1070, key), Tag(1040, height)
                };
                if (duplicate) { values.Add(Tag(1070, key)); values.Add(Tag(1040, height)); }
                values.Add(Tag(1002, "}"));
                return Wire.Element(new { reactors = new[] { reactor }, xdata = values });
            }
            var old = Data(140, NativeMetadataValues.Real(2.5));
            var real = new { native_type = "double", bits = "4008000000000000" };
            bool Accept(JsonElement data) => CadDimensionDStyleXData349.FrameMetadataPreserved(old, data, requested, Poll);
            Check(Accept(Data(140, real)), "Valid DIMTXT override rejected.");
            Check(!Accept(Data(147, real)) && !Accept(Data(140, 3d)) &&
                !Accept(Data(140, NativeMetadataValues.Real(Math.BitIncrement(3.0)))), "Unrequested or inexact value accepted.");
            Check(!Accept(Data(140, real, note: "B")) && !Accept(Data(140, real, reactor: "A4")) &&
                !Accept(Data(140, real, scale: 3)) && !Accept(Data(140, real, duplicate: true)),
                "Unrelated metadata drift was ignored.");
            Check(!CadDimensionDStyleXData349.FrameMetadataPreserved(old, Data(140, real), Wire.Element(new { codes = "ONLY" }), Poll),
                "A codes-only edit accepted a dimension style change.");
            return Task.CompletedTask;
        });

        await test("Retained table fields need an exclusive, reciprocal, unchanged native dictionary chain", () =>
        {
            const string dictionaryType = "Teigha.DatabaseServices.DBDictionary";
            const string fieldType = "Teigha.DatabaseServices.Field";
            const string carrier = "55A", field = "57B";
            static object Common(string handle, string owner, string type, string[] reactors, object? data = null) =>
                new { runtime_type = type, handle, owner_handle = owner, extension_handle = (string?)null, xdata = data, reactors };
            static JsonElement Container(string handle, string owner, string child, string key, string type,
                string[] reactors, object? data = null, bool hard = true, bool extra = false)
            {
                var entry = new { name = key, handle = child, owner_handle = handle, runtime_type = type, owned = true };
                return Wire.Element(new
                {
                    common = Common(handle, owner, dictionaryType, reactors, data),
                    dictionary_hard_owned = hard,
                    entries = extra ? new[] { entry, entry } : new[] { entry }
                });
            }
            static Dictionary<string, JsonElement> Records(string a, string b) => new()
            {
                [a] = Container(a, carrier, b, "ACAD_FIELD", dictionaryType, []),
                [b] = Container(b, a, field, "TEXT", fieldType, [a]),
                [field] = Wire.Element(new
                {
                    common = Common(field, b, fieldType, [b]),
                    table_formula_field = new { handle = field, owner_handle = b, field_code = "B3*C3" }
                })
            };
            var before = Records("57F", "580");
            var after = Records("587", "588");
            var left = CadTableFieldStorageChain.Chain(carrier, "57F", field, before, Poll)!;
            bool Match()
            {
                var right = CadTableFieldStorageChain.Chain(carrier, "587", field, after, Poll);
                return right != null && CadTableFieldStorageChain.CompareContainers(left, right, before, after, Poll)?.Count == 2;
            }
            Check(Match(), "Equivalent native dictionary replacement was rejected.");
            foreach (var invalid in new[]
            {
                Container("588", "587", field, "OTHER", fieldType, ["587"]),
                Container("588", "587", field, "TEXT", fieldType, ["587", "F3"]),
                Container("588", "587", field, "TEXT", fieldType, ["587"], data: "FOREIGN"),
                Container("588", "587", field, "TEXT", fieldType, ["587"], hard: false),
                Container("588", "587", field, "TEXT", fieldType, ["587"], extra: true),
                Container("588", "F2", field, "TEXT", fieldType, ["F2"])
            })
            {
                after["588"] = invalid;
                Check(!Match(), "A different dictionary role, owner, or independent metadata was ignored.");
            }
            after = Records("587", "588");
            after.Add("57F", before["57F"]);
            Check(!Match(), "A still-live former dictionary was aliased to new storage.");
            return Task.CompletedTask;
        });

        await test("Native table minima and clamped readback identify the exact dimension", () =>
        {
            var row = new TableSizeEdit(1, 19.096, 14);
            foreach (var minimum in new[] { 0d, double.NaN, 13d, Math.BitIncrement(14d) })
                TableSizeVerification.CheckMinimum(row, true, minimum);
            static JsonElement Failure(Action action, string code)
            {
                try { action(); }
                catch (DomainException e) when (e.Error.code == code) { return Wire.Element(e.Error.details!); }
                throw new Exception("An invalid native layout was accepted.");
            }
            var refused = Failure(() => TableSizeVerification.CheckMinimum(row, true, 19.096), "TABLE_SIZE_BELOW_MINIMUM");
            Check(refused.GetProperty("dimension").GetString() == "row_heights" && refused.GetProperty("index").GetInt32() == 1 &&
                refused.GetProperty("minimum_size").GetDouble() == 19.096, "Missing native row minimum.");
            var expected = Wire.Element(new { row_heights = new[] { 12d, 14d }, column_widths = new[] { 48d } });
            var clamped = Wire.Element(new { row_heights = new[] { 12d, 19.096 }, column_widths = new[] { 48d } });
            var error = Failure(() => TableSizeVerification.Verify(expected, clamped), "NATIVE_TABLE_MISMATCH");
            Check(error.GetProperty("index").GetInt32() == 1 && error.GetProperty("expected_size").GetDouble() == 14 &&
                error.GetProperty("observed_size").GetDouble() == 19.096, "Clamped native height was not identified.");
            return Task.CompletedTask;
        });

        await test("Inspection describes DBPoint orientation and legacy 2D polyline editing metadata", () =>
        {
            var defs = ToolCatalog.Tools.Single(tool => tool.Name == "nanocad.inspect_objects").OutputSchema!.Value.GetProperty("$defs");
            var point = defs.GetProperty("point").GetProperty("properties");
            Check(point.GetProperty("coordinate_frame").GetProperty("const").GetString() == "WCS" &&
                point.GetProperty("ecs_rotation").GetProperty("type").GetString() == "number", "Missing point placement.");
            var polyline = defs.GetProperty("polyline2d").GetProperty("properties");
            foreach (var name in new[] { "default_start_width", "default_end_width" })
                Check(polyline.GetProperty(name).GetProperty("type").GetString() == "number", "Missing default vertex width.");
            var options = polyline.GetProperty("editing").GetProperty("anyOf").EnumerateArray().ToArray();
            Check(options.Any(s => s.GetProperty("type").GetString() == "null"), "Editing may be unavailable.");
            var properties = options.Single(s => s.GetProperty("type").GetString() == "object").GetProperty("properties");
            foreach (var name in new[] { "polyline_token", "editable", "unavailable_reason", "coordinate_frame", "scope" })
                Check(properties.TryGetProperty(name, out _), "Missing legacy editing field " + name);
            return Task.CompletedTask;
        });
    }
}
