using System.Text.Json;
using NanoCAD.Contracts;
using NanoCAD.McpServer;
using NanoCADBridge;

internal static class SolidTopologyTests
{
    public static async Task Run(Func<string, Func<Task>, Task> test)
    {
        Dictionary<string, object> Input() => new() { ["bridge_instance_id"] = Guid.NewGuid().ToString("D"), ["document_id"] = Guid.NewGuid().ToString("D"), ["expected_revision"] = "18446744073709551615", ["handle"] = "000aB" };
        void Reject(object value) { try { SolidTopologyValidation.Parse(Wire.Element(value)); } catch (DomainException) { return; } throw new Exception("Unsafe topology arguments accepted."); }
        await test("solid topology prototype requires complete current context and rejects mutation controls", () =>
        {
            var input = Input(); var args = SolidTopologyValidation.Parse(Wire.Element(input));
            if (args.Handles![0] != "AB" || args.ExpectedRevision != (string)input["expected_revision"] || args.DocumentId != (string)input["document_id"]) throw new Exception("Context or handle precision lost.");
            foreach (string field in input.Keys) { var missing = Input(); missing.Remove(field); Reject(missing); }
            foreach (string field in new[] { "regenerate", "apply", "subentity_id", "handles" }) { var extra = Input(); extra[field] = true; Reject(extra); }
            foreach (string handle in new[] { "0", "xyz", "10000000000000000" }) { var invalid = Input(); invalid["handle"] = handle; Reject(invalid); }
            return Task.CompletedTask;
        });
        await test("solid topology catalog scopes native identities and permits explicitly unavailable curved face area", () =>
        {
            var tool = ToolCatalog.Tools.Single(t => t.Name == "nanocad.inspect_solid_topology");
            if (!Wire.ReadOperations.Contains("inspect_solid_topology") || Wire.WriteOperations.Contains("inspect_solid_topology") || tool.Annotations?.ReadOnlyHint != true) throw new Exception("Wrong read-only scope.");
            var schema = tool.OutputSchema!.Value.GetRawText();
            if (!schema.Contains("area_unavailable_reason") || !schema.Contains("snapshot_token") || !schema.Contains("bounds")) throw new Exception("Incomplete topology output contract.");
            File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("NANOCAD_MCP_HOME")!, "tools-list.json"), JsonSerializer.Serialize(ToolCatalog.Tools, Wire.Json));
            return Task.CompletedTask;
        });
        await test("native model face inventory is explicit and separate from B-rep identities", () =>
        {
            var input = Input(); input["include_native_model_faces"] = true;
            var parsed = SolidTopologyValidation.Parse(Wire.Element(input));
            if (!parsed.IncludeNativeModelFaces || parsed.Handles![0] != "AB") throw new Exception("Native face option lost its exact source.");
            input["include_native_model_faces"] = "true"; Reject(input);
            var tool = ToolCatalog.Tools.Single(t => t.Name == "nanocad.inspect_solid_topology");
            if (!tool.InputSchema.GetRawText().Contains("include_native_model_faces") ||
               !tool.OutputSchema!.Value.GetRawText().Contains("model_face_id") ||
               !tool.OutputSchema!.Value.GetRawText().Contains("face_token"))
                throw new Exception("Native and B-rep face identities were conflated in the contract.");
            return Task.CompletedTask;
        });
        await test("sleeve end planes are distinct from stepped bore shoulders", () =>
        {
            var sleeve = new BoreTraversal("inside");
            if (sleeve.Next() != "inside" ||
                sleeve.Connect("top", "outside", true) != BoreConnection.EndPlane ||
                sleeve.Connect("bottom", "outside", true) != BoreConnection.EndPlane ||
                sleeve.Next() != null || sleeve.ShoulderIds.Length != 0)
                throw new Exception("An external wall was followed or a sleeve end was counted as a shoulder.");
            var step = new BoreTraversal("narrow");
            if (step.Next() != "narrow" || step.Connect("seat", "wide", false) != BoreConnection.Shoulder ||
                step.Next() != "wide" || step.Connect("seat", "narrow", false) != BoreConnection.Shoulder ||
                step.Next() != null || !step.ShoulderIds.SequenceEqual(["seat"]))
                throw new Exception("The reverse incidence must retain one shoulder and visit each stage once.");
            if (step.Connect("other", "unknown", null) != BoreConnection.Unresolved ||
                step.Next() != null || !step.ShoulderIds.SequenceEqual(["seat"]))
                throw new Exception("An unobserved material side was interpreted as a known connection.");
            if (BoreTraversal.Form(["opening", "opening"], false) != "through" ||
                BoreTraversal.Form(["flat_bottom", "opening"], false) != "blind" ||
                BoreTraversal.Form(["flat_bottom", "flat_bottom"], false) != "enclosed" ||
                BoreTraversal.Form(["unresolved", "opening"], false) != "partial" ||
                BoreTraversal.Form(["opening", "opening"], true) != "partial")
                throw new Exception("Bore classification must require two known ends and a resolved traversal.");
            return Task.CompletedTask;
        });
        await test("bore recognition binds its seed to the selected solid snapshot", () =>
        {
            var input = Input();
            string token = new('F', 64);
            input["bore_query"] = new { face_id = "12", snapshot_token = token };
            if (SolidTopologyValidation.Parse(Wire.Element(input)).BoreQuery != new BoreQuery("12", token))
                throw new Exception("Bore selection lost its face or body snapshot.");
            input["face_query"] = new { identity_space = "brep", surface = "cylinder" };
            Reject(input);
            input.Remove("face_query");
            foreach (var invalid in new object[] { new { face_id = "12" }, new { face_id = "012", snapshot_token = token },
                new { face_id = "12", snapshot_token = token.ToLowerInvariant() }, new { face_id = Guid.NewGuid(), snapshot_token = token } })
            {
                input["bore_query"] = invalid;
                Reject(input);
            }
            return Task.CompletedTask;
        });
        await test("direct boundary query binds a canonical B-rep face to its body snapshot without accepting model identities", () =>
        {
            var input = Input();
            string token = new string('A', 64), model = Guid.NewGuid().ToString("B");
            input["edge_query"] = new { snapshot_token = token, boundary_of_face_id = "19", curve = "circular_arc", identity_space = "brep" };
            var direct = SolidTopologyValidation.Parse(Wire.Element(input)).EdgeQuery!;
            if (!direct.DirectBrep || direct.BoundaryOfFaceId != "19" || direct.Curve != "circular_arc" || direct.SnapshotToken != token)
                throw new Exception("Direct selection lost face, curve classification or token.");
            foreach (var bad in new[] { "019", "0", "-1", "9223372036854775808", model })
            {
                input["edge_query"] = new { identity_space = "brep", boundary_of_face_id = bad, snapshot_token = token };
                Reject(input);
            }
            foreach (object bad in new object[] { new { identity_space = "brep", boundary_of_face_id = "19" },
                new { identity_space = "brep", boundary_of_face_id = "19", snapshot_token = token.ToLowerInvariant() },
                new { identity_space = "model", boundary_of_face_id = model, snapshot_token = token },
                new { identity_space = "unknown", boundary_of_face_id = model } })
            {
                input["edge_query"] = bad;
                Reject(input);
            }
            return Task.CompletedTask;
        });
        await test("native boundary edge query requires a current face and advertises feature edge identities", () =>
        {
            string id = Guid.NewGuid().ToString("B").ToUpperInvariant();
            var input = Input();
            input["edge_query"] = new { boundary_of_face_id = id.ToLowerInvariant(), curve = "circle", start_index = 1, page_size = 1 };
            var read = SolidTopologyValidation.Parse(Wire.Element(input));
            if (read.EdgeQuery != new ModelEdgeQuery(id, "circle", 1, 1) || read.Handles![0] != "AB" ||
                read.ExpectedRevision != (string)input["expected_revision"]) throw new Exception("Edge page lost its scope.");
            foreach (var other in new[] { "include_native_model_edges", "include_native_model_faces", "face_query" })
            {
                input[other] = other == "face_query" ? new { surface = "plane" } : true;
                Reject(input);
                input.Remove(other);
            }
            foreach (object value in new object[] { new { boundary_of_face_id = "5" }, new { curve = "circle" },
                new { boundary_of_face_id = id, curve = "surface" }, new { boundary_of_face_id = id, page_size = 0 },
                new { boundary_of_face_id = id, start_index = -1 }, new { boundary_of_face_id = id, model_edge_id = id } })
            {
                input["edge_query"] = value;
                Reject(input);
            }
            input["edge_query"] = new { boundary_of_face_id = id };
            if (SolidTopologyValidation.Parse(Wire.Element(input)).EdgeQuery != new ModelEdgeQuery(id, null, 0, 30))
                throw new Exception("An unfiltered boundary must admit edges of all native types.");
            var tool = ToolCatalog.Tools.Single(t => t.Name == "nanocad.inspect_solid_topology");
            var schema = tool.InputSchema.GetProperty("properties").GetProperty("edge_query");
            var output = tool.OutputSchema!.Value.GetRawText();
            if (schema.GetProperty("required")[0].GetString() != "boundary_of_face_id" ||
                !output.Contains("unavailable_curve_classifications") || !output.Contains("model_edge_id") || !output.Contains("edge_token"))
                throw new Exception("Missing scoped model edge contract.");
            return Task.CompletedTask;
        });
    }
}
