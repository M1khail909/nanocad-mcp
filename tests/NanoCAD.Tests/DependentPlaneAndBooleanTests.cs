using System.Text.Json;
using NanoCAD.Contracts;
using NanoCAD.McpServer;
using static NanoCAD.Contracts.ModelParallelDatumGeometry;

internal static class DependentPlaneAndBooleanTests
{
    private static void Need(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    private static void Reject(Action action, string? code = null)
    {
        try { action(); }
        catch (DomainException error) when (code == null || error.Error.code == code) { return; }
        throw new Exception("Expected the invalid request or geometry to be refused.");
    }

    internal static async Task Run(Func<string, Func<Task>, Task> test)
    {
        var request = Guid.NewGuid().ToString();
        var bridge = Guid.NewGuid().ToString();
        var document = Guid.NewGuid().ToString();
        var terminal = Guid.NewGuid().ToString("B");
        var first = Guid.NewGuid().ToString("B");
        var second = Guid.NewGuid().ToString("B");
        var token = new string('a', 64);
        ModifyArguments Parse(params object[] operations) => ModifyValidation.Parse(Wire.Element(new
        {
            bridge_instance_id = bridge,
            document_id = document,
            operation_id = request,
            expected_revision = "4",
            units = "Millimeters",
            target_space = "model",
            operations
        }));
        object Plane(object definition) => new
        {
            operation = "create_model_datum_plane",
            handles = new[] { "BD" },
            expected_last_item_id = terminal,
            name = "Slot reference",
            definition
        };
        object Middle(string other) => Plane(new { kind = "middle_plane", face_token = token, face_id = first, second_face_id = other });
        object Offset(double offset) => Plane(new { kind = "face_offset", face_token = token, face_id = second, offset });
        object Boolean(string operation, string[] handles, string tool) => new
        {
            operation,
            handles,
            expected_last_item_id = terminal,
            expected_tool_last_item_id = tool
        };

        await test("Dependent construction retains both plane sources, signed offsets and write identity", () =>
        {
            var middle = Parse(Middle(second));
            var offset = Parse(Offset(-5));
            Need(middle.Operations.Single() is ModelParallelDatumCreate { Kind: "middle_plane", Offset: null } m &&
                m.FaceId == first.ToUpperInvariant() && m.SecondFaceId == second.ToUpperInvariant() &&
                m.FaceToken == token.ToUpperInvariant() && m.ExpectedLastItemId == terminal.ToUpperInvariant(), "Lost plane inputs.");
            Need(offset.Operations.Single() is ModelParallelDatumCreate { Kind: "face_offset", SecondFaceId: null, Offset: -5 } &&
                WriteRecovery.NotGuaranteed(middle) && WriteRecovery.NotGuaranteed(offset), "Signed offset or write recovery lost.");
            Need(offset.Fingerprint() != Parse(Offset(5)).Fingerprint() &&
                middle.Fingerprint() != Parse(Middle(Guid.NewGuid().ToString("B"))).Fingerprint(), "Different planes collided in the write ledger.");
            Reject(() => Parse(Middle(first.ToUpperInvariant())));
            Reject(() => Parse(Middle(Guid.Empty.ToString("B"))));
            Reject(() => Parse(Middle(second), Offset(-5)));
            Reject(() => Parse(Plane(new { kind = "middle_plane", face_token = token, face_id = first, offset = 0 })));
            Reject(() => Parse(Plane(new { kind = "face_offset", face_token = token, face_id = first, offset = "-5" })));
            Reject(() => Parse(Plane(new { kind = "face_offset", face_token = "expired", face_id = first, offset = -5 })));
            Reject(() => Parse(Plane(new { kind = "face_offset", face_token = token, face_id = first, offset = -5, second_face_id = second })));
            Reject(() => Parse(new
            {
                operation = "create_model_datum_plane",
                handles = new[] { "BD" },
                expected_last_item_id = terminal,
                name = "Unsupported",
                definition = new { kind = "face_offset", face_token = token, face_id = first, offset = -5 },
                recovery_context = new { sketch_id = first, expected_support_id = second }
            }));
            return Task.CompletedTask;
        });

        await test("Dependent construction measures the actual middle and offset positions on translated and reversed supports", () =>
        {
            static DatumSupportPlane At(double x, int direction) => new([x, x + 15, 2 * x], [direction, 0, 0]);
            var left = At(0, -1);
            foreach (double width in new[] { 40d, 52d })
            {
                var right = At(width, 1);
                VerifyDistance(Separation(left, right), -width);
                VerifyDistance(SignedDistance(left, At(width / 2, 1)), Separation(left, right) / 2);
                VerifyDistance(SignedDistance(right, At(width - 5, -1)), -5);
                Reject(() => VerifyDistance(SignedDistance(right, At(width + 5, -1)), -5), "NATIVE_DATUM_MISMATCH");
            }
            Reject(() => VerifyDistance(SignedDistance(left, At(20, 1)), Separation(left, At(52, 1)) / 2), "NATIVE_DATUM_MISMATCH");
            var oblique = new DatumSupportPlane([0, 0, 0], [0.6, 0.8, 0]);
            VerifyDistance(SignedDistance(oblique, new([3, 4, 100], [-0.6, -0.8, 0])), 5);
            Reject(() => Separation(left, At(0, 1)), "COINCIDENT_DATUM_PLANES");
            Reject(() => Separation(left, oblique), "NONPARALLEL_DATUM_PLANES");
            Reject(() => Separation(left, new([2, 0, 0], [2, 0, 0])), "INVALID_GEOMETRY");
            Reject(() => VerifyDistance(double.NaN, 5), "NATIVE_DATUM_MISMATCH");
            return Task.CompletedTask;
        });

        await test("Dependent construction allows only the exact fresh support reactor", () =>
        {
            JsonElement Metadata(string?[] reactors, string owner = "1F", string?[]? ownedLinks = null, int value = 7) => Wire.Element(new
            {
                root = new { owner_handle = owner, reactors, xdata = new[] { value } },
                owned = new[] { new { common = new { handle = "54C", owner_handle = "53A", reactors = ownedLinks ?? ["3A"] } } }
            });
            var prior = Metadata([null, "A", "A", "D"]);
            bool Retained(JsonElement current) => NanoCADBridge.ModelSketchBodyStorage364.Retained(prior, current, [], () => { }, out _, out _, ["B"]);
            Need(Retained(Metadata([null, "A", "A", "B", "D"])), "A single new resident plane may be a reactor.");
            Need(Retained(Metadata([null, "A", "A", "D"], ownedLinks: ["3A", "B"])), "A resident plane may register on an existing owned record.");
            Need(!Retained(Metadata([null, "A", "A", "D"], ownedLinks: ["B"])), "A prior owned reactor was lost.");
            Need(!Retained(Metadata([null, "A", "A", "B", "D"], value: 8)), "Existing XData changed.");
            Need(!Retained(Metadata([null, "A", "B", "D"])), "A previous duplicate was lost.");
            Need(!Retained(Metadata([null, "A", "A", "C", "D"])), "An unrelated reactor was added.");
            Need(!Retained(Metadata([null, "A", "B", "B", "D"])), "An existing reactor was replaced.");
            Need(!Retained(Metadata([null, "A", "A", "B", "D"], "20")), "Metadata changed outside the added reactor.");
            return Task.CompletedTask;
        });

        await test("Dependent construction keeps the three Boolean modes, identities and ordered anchors distinct", () =>
        {
            var cut = Parse(Boolean("add_model_boolean_cut", ["ab", "cd"], second));
            Need(cut.Operations.Single() is ModelBooleanCutSpec, "Existing Cut contract changed.");
            var hashes = new HashSet<string> { cut.Fingerprint() };
            var target = new EntityRef(bridge, document, "AB");
            var tool = new EntityRef(bridge, document, "CD");
            var receipt = new ModifiedEntities(request, "committed", false, [target], [tool], [], [], "not_guaranteed");
            var legacy = Wire.Element(receipt with
            {
                model_boolean_cuts = [new(target, tool, target, terminal, first, second, first, 24, 15)]
            });
            Need(legacy.GetProperty("model_boolean_cuts").GetArrayLength() == 1 &&
                !legacy.TryGetProperty("model_boolean_features", out _), "The existing cut result shape changed.");
            foreach (var mode in new[] { "add_model_boolean_join", "add_model_boolean_intersect" })
            {
                var op = Boolean(mode, ["ab", "cd"], second);
                var args = Parse(op);
                Need(args.Operations.Single() is ModelBooleanFeatureSpec s && s.Operation == mode &&
                    s.Handles.SequenceEqual(["AB", "CD"]) && s.TargetLast == terminal.ToUpperInvariant() &&
                    s.ToolLast == second.ToUpperInvariant() && WriteRecovery.NotGuaranteed(args), "Lost Boolean mode, order or anchors.");
                Need(hashes.Add(args.Fingerprint()) && hashes.Add(Parse(Boolean(mode, ["cd", "ab"], second)).Fingerprint()) &&
                    hashes.Add(Parse(Boolean(mode, ["ab", "cd"], first)).Fingerprint()), "Different Boolean requests collided.");
                Reject(() => Parse(Boolean(mode, ["ab", "AB"], second)));
                Reject(() => Parse(Boolean(mode, ["ab"], second)));
                Reject(() => Parse(Boolean(mode, ["ab", "cd"], Guid.Empty.ToString("B"))));
                Reject(() => Parse(op, Middle(second)));
                var effect = mode == "add_model_boolean_join" ? "Join" : "Intersect";
                var result = Wire.Element(receipt with
                {
                    model_boolean_features = [new(effect, target, tool, target, terminal, first, second, first, 24, 14, effect == "Join" ? 29 : 9)]
                });
                var change = result.GetProperty("model_boolean_features")[0];
                Need(!result.TryGetProperty("model_boolean_cuts", out _) && change.GetProperty("operation").GetString() == effect &&
                    change.GetProperty("result_body_id").GetString() == change.GetProperty("first_body_id").GetString() &&
                    change.GetProperty("tool_body_id").GetString() == second, "The result body may be the first native operand.");
            }
            return Task.CompletedTask;
        });

        await test("Dependent construction publishes exact plane choices and separate Boolean request branches", () =>
        {
            var published = ToolCatalog.Tools.Single(tool => tool.Name == "nanocad.modify_entities");
            var modify = published.InputSchema;
            var output = published.OutputSchema!.Value.GetRawText();
            Need(new[] { "model_boolean_cuts", "model_boolean_features", "parallel_relationship", "requested_offset", "signed_face_separation" }
                .All(field => output.Contains("\"" + field + "\"", StringComparison.Ordinal)), "A dependent construction result field is unpublished.");
            var choices = modify.GetProperty("properties").GetProperty("operations").GetProperty("items").GetProperty("oneOf");
            JsonElement Properties(string operation) => choices.EnumerateArray().Select(v => v.GetProperty("properties"))
                .Single(p => p.GetProperty("operation").TryGetProperty("const", out var op) && op.GetString() == operation);
            foreach (var mode in new[] { "add_model_boolean_cut", "add_model_boolean_join", "add_model_boolean_intersect" })
            {
                var h = Properties(mode).GetProperty("handles");
                Need(h.GetProperty("minItems").GetInt32() == 2 && h.GetProperty("maxItems").GetInt32() == 2 &&
                    h.GetProperty("uniqueItems").GetBoolean(), "Boolean selection is ambiguous.");
            }
            var definitions = Properties("create_model_datum_plane").GetProperty("definition").GetProperty("oneOf")
                .EnumerateArray().ToDictionary(p => p.GetProperty("properties").GetProperty("kind").GetProperty("const").GetString()!);
            Need(definitions.ContainsKey("face_angle") && definitions.ContainsKey("fixed"), "The existing plane modes disappeared.");
            foreach (var (kind, field) in new[] { ("middle_plane", "second_face_id"), ("face_offset", "offset") })
                Need(definitions[kind].GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToHashSet()
                    .SetEquals(["kind", "face_token", "face_id", field]), "A plane input is missing.");
            return Task.CompletedTask;
        });
    }
}
