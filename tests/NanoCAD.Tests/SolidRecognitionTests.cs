using NanoCAD.Contracts;
using NanoCAD.McpServer;
using P = NanoCAD.Contracts.RecognitionPoint;

internal static class SolidRecognitionTests
{
    private static readonly P Z = new(0, 0, 1);
    private static readonly P O = new(1e6, -2e6, 3e6);
    private static readonly string Token = new('A', 64);
    private static readonly EntityRef Body = new(Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), "AB");
    private static void Need(bool value, string message) { if (!value) throw new Exception(message); }
    private static void Reject(Action action, string code)
    {
        try { action(); }
        catch (DomainException ex) when (ex.Error.code == code) { return; }
        throw new Exception("Expected " + code);
    }
    private static SolidRecognition Make(IEnumerable<RecognitionFace> faces, IEnumerable<RecognitionEdge> edges) =>
        new(faces, edges, 1e-6, 1e-9, () => { });
    private static RecognitionEdge Line(string id, P a, P b) => new(id, "line", (b - a).Length, a, b);
    private static SolidRecognition Feature(bool rounded = false, bool raised = false, bool through = false, bool broken = false)
    {
        var edges = new List<RecognitionEdge>(); var faces = new List<RecognitionFace>();
        var shift = Z * (raised || through ? -4 : 4);
        P[] Vertices(P c, double x, double y) => [c + new P(-x, -y, 0), c + new P(x, -y, 0), c + new P(x, y, 0), c + new P(-x, y, 0)];
        string[] Loop(string id, P center, bool outer)
        {
            var v = Vertices(center, outer ? 20 : 6, outer ? 16 : 2); var keys = new string[4];
            for (int i = 0; i < 4; i++)
            {
                var key = keys[i] = id + i; int j = (i + 1) % 4;
                if (!outer && rounded && (i == 1 || i == 3))
                {
                    var c = center + new P(i == 1 ? 6 : -6, 0, 0);
                    edges.Add(new(key, "arc", 2 * Math.PI, v[i], v[j], c, 2, c + new P(i == 1 ? 2 : -2, 0, 0), Z));
                }
                else edges.Add(i == 0 ? Line(key, v[j], v[i]) : Line(key, v[i], v[j]));
            }
            return keys;
        }
        string[] a = Loop("a", O, false), b = Loop("b", O + shift, false);
        faces.Add(new("1", "plane", O, Z, 0, through ? [Loop("c", O, true), a] : [a]));
        faces.Add(new("2", "plane", O + shift, through ? Z * (-1) : Z, 0, [Loop("d", O + shift, true), b]));
        var vertices = Vertices(O, 6, 2);
        for (int i = 0; i < 4; i++) edges.Add(Line("v" + i, vertices[i], vertices[i] + shift));
        for (int i = 0; i < 4; i++)
        {
            if (broken && i == 3) continue;
            string[] boundary = [a[i], "v" + (i + 1) % 4, b[i], "v" + i];
            bool curved = rounded && (i == 1 || i == 3);
            var normal = (vertices[(i + 1) % 4] - vertices[i]).Cross(Z).Unit * (raised ? 1 : -1);
            faces.Add(new((3 + i).ToString(), curved ? "cylinder" : "plane", curved ? O + new P(i == 1 ? 6 : -6, 0, 0) : vertices[i],
                curved ? Z : normal, curved ? 2 : 0, [boundary]));
        }
        return Make(faces, edges);
    }
    private static SolidRecognition Bands(P[] centers)
    {
        var edges = new List<RecognitionEdge>(); var faces = new List<RecognitionFace>();
        for (int i = 0; i < centers.Length; i++)
        {
            string id = (i + 1).ToString();
            var start = centers[i]; var n = i % 2 == 0 ? Z : Z * (-1);
            edges.Add(new("a" + id, "circle", 4 * Math.PI, Center: start, Radius: 2, Axis: n));
            edges.Add(new("b" + id, "circle", 4 * Math.PI, Center: start + Z * 8, Radius: 2, Axis: n));
            faces.Add(new(id, "cylinder", start, n, 2, [["a" + id], ["b" + id]]));
        }
        return Make(faces, edges);
    }

    internal static async Task Run(Func<string, Func<Task>, Task> test)
    {
        await test("recognition uses one pinned B-rep query and publishes evidence and thresholds", () =>
        {
            var args = new Dictionary<string, object>
            {
                ["bridge_instance_id"] = Body.bridge_instance_id,
                ["document_id"] = Body.document_id,
                ["handle"] = Body.handle,
                ["expected_revision"] = "14",
                ["recognition_query"] = new { category = "walls", face_id = "1", snapshot_token = Token, minimum_wall = 2.5 }
            };
            Need(SolidTopologyValidation.Parse(Wire.Element(args)).RecognitionQuery is { FaceId: "1", MinimumWall: 2.5 }, "Recognition selection was lost.");
            args["include_native_model_faces"] = true;
            Reject(() => SolidTopologyValidation.Parse(Wire.Element(args)), "INVALID_ARGUMENT");
            foreach (object invalid in new object[] { new { start_index=1 }, new { face_id="1" }, new { face_id="01",snapshot_token=Token },
                new { category="slots",minimum_wall=1 }, new { minimum_edge_length=0 }, new { minimum_face_area=-1 }, new { category="alloy" } })
                Reject(() => SolidRecognitionQuery.Parse(Wire.Element(invalid)), "INVALID_ARGUMENT");
            var input = SolidTopologySchema.Input().GetProperty("properties").GetProperty("recognition_query");
            var output = OutputSchemas.FocusedResult("inspect_solid_topology", "brep.recognition_query")!.Value.GetRawText();
            Need(input.GetProperty("properties").TryGetProperty("minimum_edge_length", out _) && output.Contains("face_ids") &&
                output.Contains("non_pair_edges") && output.Contains("points_wcs"), "Recognition schema omits the result witnesses.");
            var sample = Wire.Element(Feature().Page(new("pockets"), Body, Token, "Millimeters", x => x));
            var schemas = OutputSchemas.For("inspect_solid_topology").GetProperty("properties").GetProperty("data")
                .GetProperty("anyOf")[0].GetProperty("oneOf").EnumerateArray().ToArray();
            var compatible = schemas.Where(schema => schema.GetProperty("required").EnumerateArray()
                .All(field => sample.TryGetProperty(field.GetString()!, out _))).ToArray();
            Need(compatible.Length == 1 && compatible[0].GetProperty("properties").TryGetProperty("recognition_category", out _) &&
                sample.EnumerateObject().All(field => compatible[0].GetProperty("properties").TryGetProperty(field.Name, out _)),
                "A recognition result can match another canonical oneOf branch or has unsupported properties.");
            return Task.CompletedTask;
        });
        await test("translated trimmed profiles distinguish a recessed pocket, a raised rib and a missing side", () =>
        {
            var body = Feature(); var pocket = body.Findings(new("pockets")).Single();
            Need(pocket.kind == "rectangular_pocket" && pocket.measurements["depth"] == 4 && pocket.measurements["width"] == 4 &&
                pocket.face_ids.Length == 6 && pocket.edge_ids.Length == 8, "Incomplete pocket dimensions or evidence.");
            Need(body.Findings(new("steps")).Count() == 4 && !body.Findings(new("ribs")).Any(), "A recess acquired an external rib.");
            var rib = Feature(raised: true);
            Need(rib.Findings(new("ribs")).Single().kind == "raised_rib" && !rib.Findings(new("pockets")).Any(), "A standing feature was confused with a recess.");
            Need(!Feature(broken: true).Findings(new("pockets")).Any(), "A missing side was completed from bounds.");
            return Task.CompletedTask;
        });
        await test("arc trims prove obround width, area, blind versus through ends and tangent generators", () =>
        {
            var body = Feature(rounded: true);
            var slot = body.Findings(new("slots")).Single();
            Need(slot.kind == "blind_obround_slot" && slot.measurements["length"] == 16 &&
                Math.Abs(slot.measurements["profile_area"] - (48 + 4 * Math.PI)) < 1e-6, "Arc segments were replaced by their chords.");
            var through = Feature(rounded: true, through: true);
            Need(through.Findings(new("slots")).Single().kind == "through_obround_slot" && !through.Findings(new("pockets")).Any(),
                "Two rims were confused with a closed floor.");
            Need(body.Findings(new("adjacency")).Count(x => x.kind == "tangent_generator") == 4, "A tangent transition lacked the shared generator.");
            var host = body.Findings(new("datums")).First();
            Need(host.face_ids[0] == "2" && Math.Abs(host.measurements["area"] - (1280 - 48 - 4 * Math.PI)) < 1e-6, "The net support area filled an inner loop.");
            return Task.CompletedTask;
        });
        await test("axis, spacing and symmetry checks use the complete measured band group", () =>
        {
            var x = new P(1, 0, 0); var y = new P(0, 1, 0);
            var body = Bands([O + x * 12, O - x * 12, O + y * 12, O - y * 12]);
            var repeat = body.Findings(new("repetitions")).Single();
            Need(repeat.kind == "uniform_circular_group" && repeat.measurements["pitch_radius"] == 12 && repeat.measurements["step_degrees"] == 90,
                "Uniform polar positions were not measured.");
            Need(body.Findings(new("symmetry")).Any(item => item.measurements["matched_pairs"] == 1), "No bijective mirror witness.");
            var irregular = Bands([O, O + x * 12, O + x * 30]);
            Need(irregular.Findings(new("repetitions")).Single().kind == "repeated_cylindrical_bands" && !irregular.Findings(new("symmetry")).Any(),
                "Irregular spacing acquired a pattern or symmetry.");
            Need(Bands([O, O + Z * 20]).Findings(new("axes")).Count(row => row.kind == "common_axis") == 1, "Antiparallel coaxial surfaces were missed.");
            return Task.CompletedTask;
        });
        await test("split circular rims must tile an exact ring before supporting annular land and radial wall probes", () =>
        {
            SolidRecognition Tube(bool overlap)
            {
                var edge = new List<RecognitionEdge>(); var face = new List<RecognitionFace>();
                foreach (int radius in new[] { 4, 7 })
                {
                    foreach (string side in new[] { "a", "b" })
                    {
                        var c = side == "a" ? O : O + Z * 10;
                        foreach (int part in new[] { -1, 1 })
                        {
                            int sign = overlap ? 1 : part;
                            var p = new P(sign * radius, 0, 0);
                            edge.Add(new(side + radius + part, "arc", Math.PI * radius, c + p, c - p, c, radius, c + new P(0, radius * sign, 0), Z));
                        }
                    }
                    face.Add(new(radius.ToString(), "cylinder", O, Z, radius, [["a" + radius + "1", "a" + radius + "-1"], ["b" + radius + "1", "b" + radius + "-1"]]));
                }
                face.Add(new("9", "plane", O, Z * (-1), 0, [["a41", "a4-1"], ["a71", "a7-1"]]));
                return Make(face, edge);
            }
            var tube = Tube(false);
            var radial = tube.Findings(new("walls")).Single();
            Need(radial.kind == "coaxial_supports" && radial.measurements["separation"] == 3 &&
                radial.points_wcs.All(p => p[2] == O.Z + 5) && !radial.measurements.ContainsKey("thickness"), "A radial probe was not scoped to the shared axial interval.");
            Need(tube.Findings(new("datums")).Single(x => x.kind == "annular_support").measurements["radial_width"] == 3,
                "Concentric split rims were not measured.");
            Need(!Tube(true).Findings(new("walls")).Any(), "Repeated half-arcs closed a fictitious ring.");
            return Task.CompletedTask;
        });
        await test("section walls require material and both void transitions and reject internal gaps", () =>
        {
            var edges = new[] {new RecognitionEdge("a","circle",10*Math.PI,Center:O,Radius:5,Axis:Z),
                new RecognitionEdge("b","circle",10*Math.PI,Center:O+Z*3,Radius:5,Axis:Z)};
            var body = Make([new("1", "plane", O, Z * (-1), 0, [["a"]]), new("2", "plane", O + Z * 3, Z, 0, [["b"]])], edges);
            var probe = body.Findings(new("walls")).Single();
            var thin = SolidRecognition.WallEvidence(probe, [new("void", 0, 3), new("material", 3, 6), new("void", 6, 9)], 3, 6, 1e-6, 3.1);
            Need(thin.kind == "below_minimum_wall" && thin.measurements["thickness"] == 3, "Verified chord or threshold changed.");
            var interrupted = SolidRecognition.WallEvidence(probe, [new("void",0,3),new("material",3,4),new("void",4,5),
                new("material",5,6),new("void",6,9)], 3, 6, 1e-6, 4);
            Need(interrupted.confidence == "unresolved" && !interrupted.measurements.ContainsKey("thickness"), "A support gap became thickness.");
            return Task.CompletedTask;
        });
        await test("quality filters report only explicit thresholds and native tolerance, with stable page scopes", () =>
        {
            var body = Feature();
            Need(!body.Findings(new("quality")).Any(row => row.kind is "short_edge" or "small_face"), "A manufacturing threshold was invented.");
            var query = new SolidRecognitionQuery("quality", MinimumEdgeLength: 5, MinimumFaceArea: 49);
            Need(body.Findings(query).Any(x => x.kind == "short_edge") && body.Findings(query).Any(x => x.kind == "small_face"), "Small features were lost.");
            var first = Wire.Element(body.Page(query with { PageSize = 1 }, Body, Token, "Millimeters", x => x));
            Need(first.GetProperty("next_index").GetInt32() == 1 && !first.GetProperty("complete").GetBoolean(), "The page boundary is incorrect.");
            Reject(() => body.Page(query with { SnapshotToken = new('B', 64) }, Body, Token, "Millimeters", x => x), "STALE_TOPOLOGY");
            Reject(() => body.Findings(query with { FaceId = "99" }).ToArray(), "SUBENTITY_NOT_FOUND");
            Need(Make([], [Line("e", O, O)]).Findings(new("quality")).Any(x => x.kind == "edge_at_tolerance"), "A degenerate edge was missed.");
            return Task.CompletedTask;
        });
    }
}
