using System.Text.Json.Nodes;
using NanoCAD.Contracts;
using NanoCAD.McpServer;
using static NanoCAD.Contracts.SectionCoverage;

internal static class QualityReviewTests
{
    internal static async Task Run(Func<string, Func<Task>, Task> test)
    {
        await test("Shared measurement properties reconstruct every focused mode without relaxing a closed branch", () =>
        {
            static void Normalize(JsonNode? n)
            {
                if (n is JsonArray a) foreach (var item in a) Normalize(item);
                if (n is not JsonObject obj) return;
                obj.Remove("description");
                if (obj["required"] is JsonArray names)
                    obj["required"] = new JsonArray(names.Select(x => x!.GetValue<string>()).Order().Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());
                foreach (var (_, item) in obj) Normalize(item);
            }
            var focused = JsonNode.Parse(AuditServerContractSupport.Input("analyze_geometry").GetRawText())!;
            var listed = JsonNode.Parse(ToolCatalog.Tools.Single(t => t.Name == "nanocad.analyze_geometry").InputSchema.GetRawText())!;
            var modes = listed["properties"]!["mode"]!["enum"]!.AsArray().Select(n => n!.GetValue<string>());
            if (!modes.Order().SequenceEqual(GeometryAnalysisValidation.Modes.Order()) ||
                listed["additionalProperties"]!.GetValue<bool>()) throw new Exception("Measurement mode discovery or closure changed.");
            var expected = focused["oneOf"]!.AsArray().SelectMany(b => b!["properties"] == null
                ? b["oneOf"]!.AsArray().ToArray() : [b]).ToArray();
            var compact = listed["allOf"]![0]!["oneOf"]!.AsArray();
            if (expected.Length != compact.Count) throw new Exception("Measurement branch lost.");
            for (int i = 0; i < compact.Count; i++)
            {
                var branch = compact[i]!.AsObject();
                branch["type"] = "object";
                if (branch["required"] == null) branch["required"] = new JsonArray();
                foreach (var n in listed["required"]!.AsArray()) branch["required"]!.AsArray().Add(n!.DeepClone());
                foreach (var (key, field) in branch["properties"]!.AsObject())
                {
                    if (key == "mode") continue;
                    foreach (var (name, value) in listed["properties"]![key]!.AsObject())
                        field!.AsObject().Add(name, value!.DeepClone());
                }
                Normalize(branch);
                Normalize(expected[i]);
                if (!JsonNode.DeepEquals(branch, expected[i])) throw new Exception($"Measurement branch {i} changed.");
            }
            return Task.CompletedTask;
        });
        await test("Quality requests isolate directed comparisons, traversal and paper selection", () =>
        {
            static JsonObject Request(string body)
            {
                var input = JsonNode.Parse(body)!.AsObject();
                input["bridge_instance_id"] = Guid.NewGuid().ToString();
                input["document_id"] = Guid.NewGuid().ToString();
                input["expected_revision"] = "1";
                return input;
            }
            static void Reject(Action action)
            {
                try { action(); }
                catch (DomainException) { return; }
                throw new Exception("Request accepted outside its scope.");
            }
            static GeometryAnalysisArguments Analyze(JsonObject body) => GeometryAnalysisValidation.Parse(Wire.Element(body));
            var curve = Request("""
                {"mode":"curve_continuity","handles":["bf","AA"],"reverse_handles":["aa"],
                 "expectations":[{"joint_index":0,"expected":"G2"}],"angle_tolerance_degrees":0.5,"curvature_tolerance":0.001}
                """);
            var traversal = Analyze(curve);
            if (traversal.Read.Handles![0] != "BF" || !traversal.Continuity!.ReverseHandles.Contains("AA") ||
                traversal.Continuity.Expectations[0] != "G2") throw new Exception("Traversal changed.");
            curve.Remove("curvature_tolerance");
            Reject(() => Analyze(curve));
            curve.Remove("expectations");
            curve["reverse_handles"] = new JsonArray("ab");
            Reject(() => Analyze(curve));
            curve.Remove("reverse_handles");
            curve["angle_tolerance_degrees"] = 180;
            Reject(() => Analyze(curve));
            var diff = Request("""
                {"mode":"solid_difference","handles":["bc","a"],
                 "workplane":{"origin":[2,5,8],"x_axis":[1,0,0],"y_axis":[0,0,1]}}
                """);
            if (Analyze(diff).Workplane!.Origin.Z != 8 || Analyze(diff).Read.Handles![1] != "A")
                throw new Exception("Comparison changed frame or order.");
            diff["closed"] = false;
            Reject(() => Analyze(diff));
            diff.Remove("closed");
            diff["handles"] = new JsonArray("ba", "BA");
            Reject(() => Analyze(diff));
            var paper = Request("""
                {"layout_handle":"22","section_material_check":{"view_handle":"ab","paper_hatch_handles":["f0","ef"]}}
                """);
            Arguments Read() => DrawingViewsValidation.Parse(Wire.Element(paper));
            if (Read().SectionMaterial is not { View: "AB", PaperHatches: ["F0", "EF"] })
                throw new Exception("Paper selection changed.");
            paper["geometry_view_handle"] = "AB";
            Reject(() => Read());
            paper.Remove("geometry_view_handle");
            paper["section_material_check"]!["paper_hatch_handles"] = new JsonArray("AA", "aa");
            Reject(() => Read());
            return Task.CompletedTask;
        });
        await test("Joint comparisons require connection, direction and curvature vector independently", () =>
        {
            var end = new JointQuality.End([0, 0, 0], [1, 0, 0], [0, 1, 0]);
            JointQuality.Measurement Read(JointQuality.End outgoing, string expected) =>
                JointQuality.Compare(end, outgoing, .001, .01, .0001, expected);
            var opposite = end with { Curvature = [0, -1, 0] };
            if (Read(end, "G2").status != "met" || Read(opposite, "G1").status != "met" ||
                Read(opposite, "G2") is not { status: "not_met", curvature_vector_difference: 2 } ||
                Read(end with { Tangent = [-1, 0, 0] }, "G1").status != "not_met" ||
                Read(end with { Tangent = [0, 1, 0] }, "corner").status != "met" ||
                Read(end with { Tangent = null }, "corner").status != "unavailable" ||
                Read(end with { Curvature = null }, "G2").status != "unavailable" ||
                Read(end with { Point = [0, 0, .002] }, "G0").status != "not_met")
                throw new Exception("Joint classification lost direction, gap or uncertainty.");
            return Task.CompletedTask;
        });
        await test("Section coverage identifies partial material, hatch overlap, holes and step seams", () =>
        {
            static IEnumerable<Edge> Rect(double x, double y, double w, double h, int group = -1)
            {
                Point2 a = new(x, y), b = new(x + w, y), c = new(x + w, y + h), d = new(x, y + h);
                return [new(a, b, group), new(b, c, group), new(c, d, group), new(d, a, group)];
            }
            static Report Inspect(IEnumerable<Edge> edges, double x = 0, double end = 10) =>
                Measure(edges, x, end, 1e-8, () => { }, new SerializedCapacity357(Wire.PayloadBudget, () => { }));
            var plate = Rect(210, 44, 80, 16).Concat(Rect(218, 52, 4, 8)).Concat(Rect(230, 49, 10, 11))
                .Concat(Rect(267, 54, 6, 6)).Concat(Rect(255, 44, 35, 16, 0)).Concat(Rect(267, 54, 6, 6, 0));
            var left = Inspect(plate, 210, 255);
            var right = Inspect(plate, 255, 290);
            var seam = ThroughMaterial(left.Right, right.Left, new(new(255, 42), new(255, 62)), 1e-7).Single();
            if (left.Missing != 578 || left.Material + right.Material != 1102 || right.Missing != 0 ||
                left.Excess + right.Excess != 0 || seam != new Band(44, 60))
                throw new Exception("Wrong section leg, hole or step.");
            var overlap = Inspect(Rect(0, 0, 10, 10).Concat(Rect(2, 2, 4, 3))
                .Concat(Rect(0, 0, 7, 10, 0)).Concat(Rect(5, 0, 5, 10, 1)));
            if (overlap.Material != 88 || overlap.Excess != 12 || overlap.Missing != 0)
                throw new Exception("Hatches must form a union.");
            var numericalSeam = Inspect([new(new(210, 102), new(290, 102)), new(new(290, 118), new(273, 118)),
                new(new(273, 112), new(267, 112)), new(new(266.99999999999994, 118), new(210, 118)),
                .. Rect(210, 102, 80, 16, 0), .. Rect(267, 112, 6, 6, 0)], 200, 295);
            if (Math.Abs(numericalSeam.Material - 1244) > 1e-8 || numericalSeam.Excess != 0 || numericalSeam.Missing != 0)
                throw new Exception("Native roundoff created a spurious open contour.");
            var crossing = Inspect([new(new(0, 0), new(10, 0)), new(new(10, 10), new(0, 0)), new(new(10, 0), new(10, 10)),
                new(new(0, 10), new(10, 0), 0), new(new(0, 0), new(10, 0), 0), new(new(0, 0), new(0, 10), 0)]);
            if (crossing.Material != 50 || crossing.Missing != 25 || crossing.Excess != 25)
                throw new Exception("An interior crossing needs a separate integration interval.");
            try { Inspect([new(new(0, 0), new(10, 0))]); }
            catch (DomainException e) when (e.Error.code == "SECTION_UNAVAILABLE") { return Task.CompletedTask; }
            throw new Exception("Accepted an open contour.");
        });
    }
}
