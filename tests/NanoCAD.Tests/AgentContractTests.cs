using System.Text.Json;
using System.Text.Json.Nodes;
using NanoCAD.Contracts;
using NanoCAD.McpServer;

internal static partial class ReadPreparation433Tests
{
    private static JsonElement WriteInput(string tool, JsonElement item, string space = "model")
    {
        var request = new Dictionary<string, object>
        {
            ["bridge_instance_id"] = Bridge,
            ["document_id"] = Document,
            ["expected_revision"] = "17",
            ["operation_id"] = "55555555-5555-4555-8555-555555555555",
            ["units"] = "Millimeters",
            ["target_space"] = space,
            [tool == "create_entities" ? "entities" : "operations"] = new[] { item }
        };
        return Element(request);
    }

    private static async Task CheckAgentContracts(Func<string, Func<Task>, Task> test)
    {
        await test("Agent contracts: every selectable write prepares from a document and alternatives have parser fixtures", () =>
        {
            using var file = typeof(ReadPreparation433Tests).Assembly.GetManifestResourceStream("WriteAlternatives.json")!;
            using var fixtures = JsonDocument.Parse(file);
            var remaining = fixtures.RootElement.EnumerateObject().Select(x => x.Name).ToHashSet();
            var source = Result.Ok("doc", new { }, Context());
            foreach (string operation in Wire.WriteOperations)
            {
                if (operation is not ("create_entities" or "modify_entities" or "modify_structure"))
                {
                    var write = Select("get_document", operation);
                    CheckSources(ReadPreparation433.Build("get_document", write, source), source, write);
                    continue;
                }
                using var index = JsonDocument.Parse(GuidanceCatalog.ReadSchema(operation, null));
                foreach (var value in index.RootElement.GetProperty("variants").EnumerateArray())
                {
                    string variant = value.GetString()!;
                    if (variant == "transform_point_cloud") continue;
                    string key = operation + "/" + variant;
                    var selected = Select("get_document", operation, variant);
                    var prepared = ReadPreparation433.Build("get_document", selected, source);
                    Check(prepared["status"]!.GetValue<string>() == "observed", key);
                    CheckSources(prepared, source, selected);
                    if (!selected.Branch.TryGetProperty("oneOf", out var options)) continue;
                    Check(remaining.Remove(key), "Missing fixtures for " + key);
                    var cases = fixtures.RootElement.GetProperty(key);
                    Check(cases.GetArrayLength() == options.GetArrayLength(), "Alternative count changed for " + key);
                    if (selected.Branch.TryGetProperty("properties", out _))
                    {
                        var choices = prepared["input_choices"]!.AsArray();
                        Check(choices.Count == options.GetArrayLength(), "Lost conditional alternatives for " + key);
                        foreach (var choice in choices)
                            At(selected.Schema, choice!["schema_pointer"]!.GetValue<string>()[7..]);
                    }
                    int position = 0;
                    foreach (var row in cases.EnumerateArray())
                    {
                        var input = WriteInput(operation, row.GetProperty("item"), row.GetProperty("space").GetString()!);
                        try { ToolService.ValidateInput(operation, input); }
                        catch (Exception error) { throw new Exception($"{key} alternative {position} rejected: {error.Message}", error); }
                        position++;
                    }
                }
            }
            Check(remaining.Count == 0, "Obsolete fixture " + string.Join(", ", remaining));
            return Task.CompletedTask;
        });

        await test("Agent contracts: action-specific fields never bind the active document to new or open", () =>
        {
            var source = Result.Ok("doc", new { }, Context());
            var select = Select("get_document", "manage_document");
            var prepared = ReadPreparation433.Build("get_document", select, source);
            CheckSources(prepared, source, select);
            var groups = prepared["input_fields"]!.AsArray().OfType<JsonObject>().GroupBy(x => x["alternative"]!.GetValue<string>()).ToArray();
            Check(groups.Length == 6 && Binding(prepared, "bridge_instance_id") != null, "Document actions or common bridge lost.");
            Check(Binding(prepared, "document_id") == null && Binding(prepared, "expected_revision") == null, "Conflicting document scope.");
            foreach (var group in groups)
            {
                string action = group.Single(x => x["argument"]!.GetValue<string>() == "/action")["const"]!.GetValue<string>();
                bool existing = action is not ("new" or "open");
                foreach (string field in new[] { "/document_id", "/expected_revision" })
                    Check(group.Any(x => x["argument"]!.GetValue<string>() == field) == existing, action + field);
                foreach (var x in group) At(select.Schema, x["schema_pointer"]!.GetValue<string>()[7..]);
            }
            return Task.CompletedTask;
        });

        await test("Agent contracts: model scale only prepares the current owner and terminal anchor", () =>
        {
            const string owner = "{66666666-6666-4666-8666-666666666666}";
            var selected = Select("inspect_model_history", "modify_entities", "set_model_scale");
            foreach (var anchor in new string?[] { null, Sketch })
            {
                var parameters = new { kind = "associative_scale", center_mode = anchor == null ? "bounds_center" : "fixed", factor = 1.25, anchor_object_id = anchor };
                var source = Result.Ok("read", new
                {
                    items = new[] { new { @ref = Ref(), mc_id = owner, last_item_id = Variable, nodes = new[] {
                        new { mc_id = Variable, host_solid_id = owner, parameters },
                        new { mc_id = Sketch, host_solid_id = owner, parameters },
                        new { mc_id = Variable, host_solid_id = Sketch, parameters },
                        new { mc_id = Variable, host_solid_id = owner, parameters = new { kind = "associative_scale", center_mode = "unavailable", factor = 1.25, anchor_object_id = anchor } }
                    } } }
                }, Context());
                var prep = ReadPreparation433.Build("inspect_model_history", selected, source);
                CheckSources(prep, source, selected);
                Check(prep["candidate_count"]!.GetValue<int>() == 1 && Binding(prep, "expected_factor")!["value"]!.GetValue<double>() == 1.25, "Scale selected a wrong owner or feature.");
                var binding = Binding(prep, "expected_anchor_id");
                Check(binding != null && binding["value"]?.GetValue<string>() == anchor, "Lost the anchor precondition.");
                Check(Binding(prep, "center") == null && Binding(prep, "factor") == null, "Agent must choose the new scale and center.");
            }
            return Task.CompletedTask;
        });

        await test("Agent contracts: projection keeps every source distinct and normalizes the WCS direction", () =>
        {
            const string variant = "project_curves_to_solid";
            var source = new string('B', 64);
            JsonElement Input(string other, double[] direction, string layer = "0") =>
                WriteInput("modify_entities", Element(new
                {
                    operation = variant,
                    handles = new[] { "AE" },
                    topology_token = new string('A', 64),
                    source_curves = new[] { new { handle = "A1", curve_token = source }, new { handle = other, curve_token = source } },
                    direction,
                    layer
                }));
            var parsed = ModifyValidation.Parse(Input("A2", [0, 0, -1e200]));
            Check(parsed.Operations.Single() is SolidProjectionEdit { Direction.Z: -1, SourceCurves.Length: 2, Layer: "0" }, "Projected input was lost.");
            foreach (var invalid in new[] { Input("A1", [0, 0, 1]), Input("ae", [0, 0, 1]), Input("A2", [0, 0, 0]),
                         Input("A2", [1, 0]), Input("A2", [0, 0, 1], "external|reference") })
            {
                try { ModifyValidation.Parse(invalid); }
                catch (DomainException) { continue; }
                throw new Exception("Invalid projection input was accepted.");
            }
            return Task.CompletedTask;
        });

        await test("Agent contracts: inspected curve inputs remain distinct from direct solid targets", () =>
        {
            foreach (var variant in new[] { "imprint_solid", "project_curves_to_solid" })
            {
                var selected = Select("inspect_objects", "modify_entities", variant);
                var token = new string('A', 64);
                var source = Result.Ok("read", new
                {
                    items = new object[]
                    {
                        new { success = true, entity = new { @ref = Ref("A2"), type = "Line", geometry = new { native_curve = new { curve_token = token } } } },
                        new { success = true, entity = new { @ref = Ref("A3"), type = "Solid3d", geometry = new { } } },
                        new { success = true, entity = new { @ref = Ref("A4"), type = "Arc", geometry = new { } } }
                    }
                }, Context());
                var prep = ReadPreparation433.Build("inspect_objects", selected, source);
                CheckSources(prep, source, selected);
                Check(Binding(prep, "source_curves/0/handle")?["value"]?.GetValue<string>() == "A2" &&
                      Binding(prep, "source_curves/0/curve_token")?["value"]?.GetValue<string>() == token &&
                      Binding(prep, "handles/0") == null, "Keep each source token with its curve.");
                Check(prep["next_reads"]!["inspect_objects"]!.ToString().Contains("source_curves") &&
                      prep["next_reads"]!["inspect_solid_topology"] != null, "The two inputs need separate readers.");
            }
            return Task.CompletedTask;
        });

        await test("Agent contracts: editor targets and profile tuples retain native ownership and source pointers", () =>
        {
            const string owner = "{66666666-6666-4666-8666-666666666666}";
            foreach (var kind in new[] { "hole", "loft", "sweep", "thread", "mirror", "circular_pattern", "extrusion" })
            {
                string operation = kind == "extrusion" ? "set_model_extrusion_extent" : "set_model_" + kind;
                var target = Select("inspect_model_history", "modify_entities", operation);
                var source = Result.Ok("read", new
                {
                    items = new[] { new { @ref = Ref(), mc_id = owner, last_item_id = Sketch, nodes = new[] {
                        new { mc_id = Variable, host_solid_id = owner, parameters = new { kind, loft_type = "Regular" } }
                    } } },
                    extrusion_extents = new[] { new { feature_id = Variable, profile_id = owner, parent_sketch_id = Sketch, extent_token = Token } }
                }, Context());
                var prep = ReadPreparation433.Build("inspect_model_history", target, source);
                CheckSources(prep, source, target);
                Check(Binding(prep, "feature_id") != null && Binding(prep, "expected_last_item_id") != null &&
                    Binding(prep, "handles/0") != null && Binding(prep, "definition") == null, operation);
                var first = prep["candidates"]![0]!.AsObject();
                Check(!first["unbound_required"]!.AsArray().Any(x => x!["argument"]!.GetValue<string>().EndsWith("/handles", StringComparison.Ordinal)), "A single selected handle was lost.");
                if (kind == "extrusion")
                {
                    Check(Binding(first, "expected_extent_token") == null, "Generic extrusion mixed in a guarded token.");
                    var specific = prep["candidates"]![1]!.AsObject();
                    Check(Binding(specific, "expected_extent_token") != null && specific["alternative"] != null, "Guarded extent lost its token.");
                }
            }
            object Profile(string host, bool reusable) => new
            {
                mc_id = Variable,
                host_solid_id = owner,
                parameters = new
                {
                    kind = "profile",
                    profile_id = Variable,
                    parent_sketch_id = Sketch,
                    ownership = new { profile_host_solid_id = owner, sketch_host_solid_id = host },
                    profile_editing = new { reusable, profile_token = Token }
                }
            };
            var history = Result.Ok("profiles", new
            {
                items = new[] { new { @ref = Ref(), mc_id = owner, last_item_id = Sketch,
                nodes = new object[] { Profile(owner, true), Profile(Variable, true), Profile(owner, false),
                    new { mc_id = Sketch, host_solid_id = owner, parameters = new { kind = "loft", loft_type = "WithRails" } },
                    new { mc_id = Variable, host_solid_id = Sketch, parameters = new { kind = "loft", loft_type = "Regular" } } } } }
            }, Context());
            var loft = Select("inspect_model_history", "modify_entities", "add_model_loft_from_profiles");
            var prepared = ReadPreparation433.Build("inspect_model_history", loft, history);
            CheckSources(prepared, history, loft);
            var section = prepared["candidates"]!.AsArray().OfType<JsonObject>().Single(x => Binding(x, "profiles/0/profile_id") != null);
            Check(Binding(section, "profiles/0/expected_sketch_id") != null && Binding(section, "profiles/0/expected_profile_token") != null, "Incomplete section tuple.");
            Check(section["unbound_required"]!.AsArray().Any(x => x!["argument"]!.GetValue<string>().EndsWith("/profiles", StringComparison.Ordinal)), "One section was presented as a complete loft.");
            var regular = Select("inspect_model_history", "modify_entities", "set_model_loft");
            Check(ReadPreparation433.Build("inspect_model_history", regular, history)["candidate_count"]!.GetValue<int>() == 0, "Guided or foreign loft offered as regular.");
            var mirror = Select("inspect_model_history", "modify_entities", "add_model_mirror");
            Check(Binding(ReadPreparation433.Build("inspect_model_history", mirror, history), "handles/0") != null, "Mirror lost shared target.");
            return Task.CompletedTask;
        });

        await test("Agent contracts: omitted layer and path agree with the create parser, missing edits point to a field", () =>
        {
            object Section(double z) => new
            {
                plane = new { origin = new[] { 0, 0, z }, x_axis = new[] { 1, 0, 0 }, y_axis = new[] { 0, 1, 0 } },
                profile = new { kind = "circle", center = new[] { 0, 0 }, radius = 4 + z / 2 }
            };
            void Optional(string key, object item, string field)
            {
                var branch = Select("get_document", "create_entities", key).Branch;
                Check(branch.GetProperty("properties").TryGetProperty(field, out _) &&
                    !branch.GetProperty("required").EnumerateArray().Any(x => x.ValueEquals(field)), key + " requires " + field);
                ToolService.ValidateInput("create_entities", WriteInput("create_entities", Element(item)));
            }
            Optional("Helix", new
            {
                type = "Helix",
                axis_origin = new[] { 0, 0, 0 },
                axis_direction = new[] { 0, 0, 1 },
                radial_direction = new[] { 1, 0, 0 },
                base_radius = 4,
                top_radius = 4,
                height = 25,
                turns = 3,
                right_handed = true
            }, "layer");
            Optional("Region", new { type = "Region", boundary_handles = new[] { "A2" }, subtract_boundaries = Array.Empty<string[]>() }, "layer");
            Optional("model_loft", new
            {
                type = "Solid3d",
                kind = "model_loft",
                sections = new[] { Section(0), Section(4) },
                guide_handles = Array.Empty<string>()
            }, "path_handle");
            var incomplete = WriteInput("modify_entities", Element(new { operation = "move", handles = new[] { "A1" } }));
            try
            {
                ToolService.ValidateInput("modify_entities", incomplete);
                throw new Exception("Incomplete move accepted.");
            }
            catch (DomainException error)
            {
                Check(error.Message.Contains("$.operations[0].displacement") && error.Message.Contains("variant=move"), error.Message);
            }
            return Task.CompletedTask;
        });

        await test("Agent contracts: object tokens and alternatives remain specific to the observed target", () =>
        {
            var source = Result.Ok("read", new
            {
                items = new object[]
            {
                new { success = true, entity = new { @ref = Ref(), type = "Hatch", geometry = new
                {
                    editing = new { hatch_token = Token }, fill_editing = new { fill_token = new string('F', 64) }
                } } },
                new { success = true, entity = new { @ref = Ref("A2"), type = "Underlay", geometry = new
                {
                    reference_kind = "pdf", reference_token = Token
                } } },
                new { success = true, entity = new { @ref = Ref("A3"), type = "Underlay", geometry = new
                {
                    reference_kind = "unknown", reference_token = Token
                } } }
            }
            }, Context());
            foreach (var (tool, variant, field, value) in new[]
            {
                ("modify_entities", "set_hatch_fill", "fill_token", new string('F', 64)),
                ("modify_entities", "set_hatch_association", "hatch_token", Token),
                ("modify_structure", "set_reference_placement", "reference_token", Token)
            })
            {
                var selected = Select("inspect_objects", tool, variant);
                var prep = ReadPreparation433.Build("inspect_objects", selected, source);
                CheckSources(prep, source, selected);
                Check(prep["candidate_count"]!.GetValue<int>() == 1 && Binding(prep, field)!["value"]!.GetValue<string>() == value, variant);
                var candidate = prep["candidates"]![0]!;
                if (tool == "modify_structure")
                {
                    Check(Binding(prep, "reference_kind")!["value"]!.GetValue<string>() == "pdf", "Wrong reference type.");
                    var missing = candidate["unbound_required"]!.AsArray().Where(x => x!["argument"]!.GetValue<string>().StartsWith("/operations/")).ToArray();
                    Check(missing.Length == 1 && missing[0]!["argument"]!.GetValue<string>() == "/operations/0/properties", "Mixed reference forms.");
                }
            }
            foreach (var variant in new[] { "remove_faces", "transform_faces", "imprint_solid", "extrude_faces_along_path" })
            {
                var selection = Select("get_document", "modify_entities", variant);
                var prep = ReadPreparation433.Build("get_document", selection, Result.Ok("doc", new { }, Context()));
                Check(prep["host_limit"]!.GetValue<string>() == NativeOperationLimits.Warning(variant), "Host warning missing for " + variant);
            }
            return Task.CompletedTask;
        });

        await test("Agent contracts: retained datum requires exact metadata and a single proved mirror link", () =>
        {
            JsonElement Datum(bool visible, params string[] links) => Element(new
            {
                handle = "AF",
                properties = new { visible },
                metadata = new { reactors = links, owner = "B1" }
            });
            var old = Datum(true, "C1");
            bool Allowed(JsonElement next, string? proof) => NanoCADBridge.RetainedDatumMetadata.Matches(old, next, proof);
            Check(Allowed(old, null) && Allowed(Datum(true, "C1", "C2"), "C2"), "Expected link lost.");
            Check(!Allowed(Datum(true, "C1", "C2"), null) && !Allowed(Datum(true, "C1", "D2"), "C2") &&
                !Allowed(Datum(true, "C2"), "C2") && !Allowed(Datum(true, "C2", "C2"), "C2") &&
                !Allowed(Datum(false, "C1", "C2"), "C2") && !Allowed(Datum(true, "C1", "C2", "D1"), "C2"),
                "Unproved link, removed reactor, unrelated data change or duplicate was accepted.");
            return Task.CompletedTask;
        });

        await test("Agent contracts: match array tokens to the current reference and kind", () =>
        {
            foreach (var kind in new[] { "path", "polar", "rectangular" })
            {
                var selection = Select("inspect_objects", "modify_entities", "set_associative_" + kind + "_array");
                var source = Result.Ok("array", new
                {
                    items = new[] { "path", "polar", "rectangular" }.Select((type, i) =>
                    new
                    {
                        success = true,
                        entity = new
                        {
                            @ref = Ref("A" + (i + 1)),
                            type = "BlockReference",
                            geometry = new { associative_array = new { kind = type, array_token = type == kind ? Token : new string('F', 64) } }
                        }
                    }).ToArray()
                }, Context());
                var prep = ReadPreparation433.Build("inspect_objects", selection, source);
                CheckSources(prep, source, selection);
                Check(prep["candidate_count"]!.GetValue<int>() == 1 && Binding(prep, "array_token")!["value"]!.GetValue<string>() == Token, "Incorrect " + kind + " token.");
            }
            return Task.CompletedTask;
        });
    }
}
