using System.Text.Json;
using NanoCAD.Contracts;
using NanoCAD.McpServer;

internal static class SpdsDimensionTests
{
    internal static async Task Run(Func<string, Func<Task>, Task> test)
    {
        await test("SPDS native creation, endpoints and explicit erase enforce shape, scope and freshness", () =>
        {
            ModifyArguments Parse(params object[] operations) => ModifyValidation.Parse(Wire.Element(new
            {
                bridge_instance_id = Guid.NewGuid(),
                document_id = Guid.NewGuid(),
                operation_id = Guid.NewGuid(),
                expected_revision = "1",
                units = "Millimeters",
                target_space = "model",
                operations
            }));
            void Reject(params object[] operations)
            {
                try { Parse(operations); }
                catch (DomainException) { return; }
                throw new Exception("Invalid native operation accepted.");
            }
            var wall = new
            {
                operation = SpdsLifecycle.CreateWall,
                handles = Array.Empty<string>(),
                start = new[] { 0, 0 },
                end = new[] { 1000, 0 },
                height = 3000,
                thickness = 350,
                material = "brick"
            };
            string[] handles = ["ab"];
            string expected_spds_token = new('a', 64);
            var opening = new
            {
                operation = SpdsLifecycle.CreateOpening,
                handles,
                expected_spds_token,
                opening_kind = "window",
                width = 900,
                height = 1320,
                start_station = 50,
                sill_height = 800
            };
            var endpoints = new
            {
                operation = SpdsLifecycle.Endpoints,
                handles,
                expected_spds_token,
                start = new[] { 8.55, 0 },
                end = new[] { 8.55, 8000 }
            };
            var erase = new { operation = SpdsLifecycle.Erase, handles, expected_spds_token };
            if (Parse(wall).Operations.Single() is not SpdsNewWall { Thickness: 350 } ||
                Parse(opening).Operations.Single() is not SpdsNewOpening { Handle: "AB", Sill: 800 } ||
                Parse(endpoints).Operations.Single() is not SpdsEndpoints { Start.X: 8.55 } ||
                Parse(erase).Operations.Single() is not SpdsErase { Handle: "AB" }) throw new Exception("Lost native parameters.");
            Reject(wall with { handles = handles }); Reject(wall with { end = wall.start }); Reject(wall with { thickness = 0 });
            Reject(opening with { opening_kind = "door" }); Reject(opening with { start_station = -1 });
            Reject(endpoints with { end = endpoints.start }); Reject(erase with { expected_spds_token = "" });
            var note = new { operation = SpdsLifecycle.Note, handles, expected_spds_token, parameter = "displacement", value = new[] { 10, -5 } };
            if (Parse(note).Operations.Single() is not SpdsNoteEdit { Shift.Y: -5 }) throw new Exception("Lost displacement.");
            Reject(note with { value = [0, 0] }); Reject(note with { parameter = "knot" });
            Reject(erase with { handles = [] }); Reject(wall, opening); Reject(endpoints, erase);
            return Task.CompletedTask;
        });
        await test("SPDS opening copy requires two distinct targets, fresh tokens and a Model displacement", () =>
        {
            var item = new
            {
                operation = SpdsOpeningCopy.Operation,
                handles = new[] { "ab", "cd" },
                expected_spds_token = new string('a', 64),
                expected_wall_token = new string('b', 64),
                displacement = new[] { -12.5, 4000 }
            };
            ModifyArguments Parse(string space, params object[] operations) => ModifyValidation.Parse(Wire.Element(new
            {
                bridge_instance_id = Guid.NewGuid(),
                document_id = Guid.NewGuid(),
                operation_id = Guid.NewGuid(),
                expected_revision = "1",
                units = "Millimeters",
                target_space = space,
                operations
            }));
            void Reject(string space, params object[] operations)
            {
                try { Parse(space, operations); }
                catch (DomainException) { return; }
                throw new Exception("Invalid SPDS copy accepted.");
            }
            if (Parse("model", item).Operations.Single() is not SpdsOpeningCopyEdit
                { Source: "AB", Target: "CD", Dx: -12.5, Dy: 4000, WindowAngleDegrees: null } copy ||
                copy.SourceToken != new string('A', 64) || copy.TargetToken != new string('B', 64))
                throw new Exception("Lost source, destination or translation.");
            Reject("paper", item);
            Reject("model", item, item);
            Reject("model", item with { handles = ["AB"] });
            Reject("model", item with { handles = ["ab", "AB"] });
            Reject("model", item with { expected_wall_token = "invalid" });
            Reject("model", item with { expected_spds_token = "" });
            Reject("model", item with { displacement = [0, 0] });
            Reject("model", item with { displacement = [1] });
            Reject("model", item with { displacement = [1, 2, 3] });
            Reject("model", item with { displacement = [1e10, 0] });
            object Window(object? angle) => new
            {
                item.operation,
                item.handles,
                item.expected_spds_token,
                item.expected_wall_token,
                item.displacement,
                window_angle_degrees = angle
            };
            foreach (double angle in new[] { 0, 45, 135, 225, 270, 359.5 })
                if (Parse("model", Window(angle)).Operations.Single() is not SpdsOpeningCopyEdit window ||
                    window.WindowAngleDegrees != angle)
                    throw new Exception("Lost the absolute window angle.");
            Reject("model", Window(-1));
            Reject("model", Window(360));
            Reject("model", Window("90"));
            Reject("model", Window(null));
            var schema = ToolCatalog.Tools.Single(tool => tool.Name == "nanocad.modify_entities").InputSchema;
            var branch = schema.GetProperty("properties").GetProperty("operations").GetProperty("items").GetProperty("oneOf")
                .EnumerateArray().Single(b => b.GetProperty("properties").GetProperty("operation").TryGetProperty("const", out var value)
                    && value.GetString() == SpdsOpeningCopy.Operation);
            if (branch.GetProperty("required").GetArrayLength() != 5 ||
                branch.GetProperty("properties").GetProperty("window_angle_degrees").GetProperty("exclusiveMaximum").GetInt32() != 360)
                throw new Exception("The published SPDS copy schema is incomplete.");
            return Task.CompletedTask;
        });

        await test("SPDS jambs use degrees and retain a real 100 mm diagonal gap while rejecting overlap", () =>
        {
            double u = Math.Sqrt(0.5);
            var first = SpdsOpeningCopy.JambInterval(1400, u, u, 45, 1120);
            var second = SpdsOpeningCopy.JambInterval(3740, u, u, 225, 1120);
            if (first != (1400d, 2520d) || second != (2620d, 3740d) ||
                SpdsOpeningCopy.JambInterval(1500, 0, 1, 270, 1900) != (-400d, 1500d) ||
                SpdsOpeningCopy.JambInterval(1500, 0, 1, Math.PI / 2, 900) != null ||
                SpdsOpeningCopy.JambInterval(0, 1, 0, double.NaN, 900) != null)
                throw new Exception("Incorrect opening angle or insertion direction.");
            SpdsOpeningCopy.CheckOverlap(1400, 2520, 2620, 3740, "A");
            SpdsOpeningCopy.CheckOverlap(1400, 2620, 2620, 3740, "A");
            try { SpdsOpeningCopy.CheckOverlap(1400, 2621, 2620, 3740, "A"); }
            catch (DomainException error) when (error.Error.code == "SPDS_OPENING_STATION_OVERLAP") { return Task.CompletedTask; }
            throw new Exception("A real 1 mm overlap was accepted.");
        });

        await test("SPDS window copy keeps the jamb interval distinct from the rotated WCS envelope", () =>
        {
            double u = Math.Sqrt(0.5);
            var forward = SpdsOpeningCopy.WindowFootprint(0, 0, 200, u, u, 45, 920, 640);
            var reverse = SpdsOpeningCopy.WindowFootprint(920 * u, 920 * u, 1120, u, u, 225, 920, 640);
            foreach (var (start, end, bounds) in new[] { forward, reverse })
                if (start != 200 || end != 1120 || Math.Abs(bounds.MinX + 320 * u) > 1e-8 ||
                    Math.Abs(bounds.MaxY - 1240 * u) > 1e-8)
                    throw new Exception("Wrong diagonal opening footprint.");
            foreach (double degrees in new[] { 45, 135, 225, 315 })
            {
                double dx = Math.Cos(degrees * Math.PI / 180), dy = Math.Sin(degrees * Math.PI / 180);
                var (start, end, bounds) = SpdsOpeningCopy.WindowFootprint(0, 0, 100, dx, dy, degrees, 920, 640, 65, 120);
                if (start != 100 || end != 1020 || Math.Abs(bounds.MaxX - bounds.MinX - 1495 * u) > 1e-8 ||
                    Math.Abs(bounds.MaxY - bounds.MinY - 1495 * u) > 1e-8 ||
                    Math.Abs(bounds.MaxX + bounds.MinX - (920 * dx + 65 * dy)) > 1e-8 ||
                    Math.Abs(bounds.MaxY + bounds.MinY - (920 * dy - 65 * dx)) > 1e-8)
                    throw new Exception("Wrong rebated window outline.");
            }
            var vertical = SpdsOpeningCopy.WindowFootprint(5000, 4000, 4000, 0, 1, 270, 1120, 640);
            if (vertical.Start != 2880 || vertical.End != 4000 || Math.Abs(vertical.Bounds.MinX - 4680) > 1e-8)
                throw new Exception("Wrong reverse window footprint.");
            try { SpdsOpeningCopy.WindowFootprint(0, 0, 0, u, u, 90, 920, 640); }
            catch (DomainException e) when (e.Error.code == "SPDS_COPY_ALIGNMENT") { return Task.CompletedTask; }
            throw new Exception("A window across the wall was accepted.");
        });

        await test("SPDS opening catalog edits retain literal field types and reject unverified writes", () =>
        {
            var token = new string('A', 64);
            object Item(string parameter, object before, object after, string? expectedToken = null) => new
            {
                operation = SpdsOpeningCatalog.Operation,
                handles = new[] { "40FD" },
                expected_catalog_token = expectedToken ?? token,
                parameter,
                expected_value = before,
                value = after
            };
            ModifyArguments Parse(string space, params object[] operations) => ModifyValidation.Parse(Wire.Element(new
            {
                bridge_instance_id = Guid.NewGuid(),
                document_id = Guid.NewGuid(),
                operation_id = Guid.NewGuid(),
                expected_revision = "1",
                units = "Millimeters",
                target_space = space,
                operations
            }));
            void Reject(string space, params object[] operations)
            {
                try { Parse(space, operations); }
                catch (DomainException) { return; }
                throw new Exception("The invalid opening catalog edit was accepted.");
            }
            if (((SpdsOpeningCatalogEdit)Parse("model", Item("position", "\u041E\u041A1", "\u041E\u041A2")).Operations.Single()).Value is not "\u041E\u041A2" ||
                ((SpdsOpeningCatalogEdit)Parse("model", Item("frame_thickness", 95, 105)).Operations.Single()).Value is not 105d ||
                ((SpdsOpeningCatalogEdit)Parse("model", Item("second_leaf_width", 370, 400)).Operations.Single()).Value is not 400d ||
                ((SpdsOpeningCatalogEdit)Parse("model", Item("template_name", "\u041E\u043A\u043D\u043E", "\u041E\u043A\u043D\u043E \u0441 \u0447\u0435\u0442\u0432\u0435\u0440\u0442\u044C\u044E")).Operations.Single()).Value is not "\u041E\u043A\u043D\u043E \u0441 \u0447\u0435\u0442\u0432\u0435\u0440\u0442\u044C\u044E" ||
                ((SpdsOpeningCatalogEdit)Parse("model", Item("show_swing_radius", false, true)).Operations.Single()).Value is not true)
                throw new Exception("Typed opening catalog values did not round-trip.");
            Reject("model", Item("area", 1.21, 2));
            Reject("model", Item("opening_angle", "30", 60));
            Reject("model", Item("opening_angle", "30", "181"));
            Reject("model", Item("frame_thickness", 95, 0));
            Reject("model", Item("quarter_width", 120, 0));
            Reject("model", Item("second_leaf_width", 370, 0));
            Reject("model", Item("leaf_type", "\u0413\u043B\u0443\u0445\u043E\u0435", "\u041E\u0441\u0442\u0435\u043A\u043B\u0451\u043D\u043D\u043E\u0435"));
            Reject("model", Item("number", "1", "7", "bad-token"));
            Reject("model", Item("note", "", "\u0441\u0442\u0440\u043E\u043A\u0430\n\u0441\u0442\u0440\u043E\u043A\u0430"));
            Reject("model", Item("number", "1", "7"), Item("name", "", "\u041E\u043A\u043D\u043E"));
            Reject("paper", Item("number", "1", "7"));

            var schema = ToolCatalog.Tools.Single(tool => tool.Name == "nanocad.modify_entities").InputSchema;
            if (!schema.GetProperty("properties").GetProperty("operations").GetProperty("items").GetProperty("oneOf").EnumerateArray()
                .Any(branch => branch.GetProperty("properties").GetProperty("operation").TryGetProperty("const", out var value) &&
                    value.GetString() == SpdsOpeningCatalog.Operation))
                throw new Exception("The native SPDS catalog variant is missing from MCP's published input.");
            return Task.CompletedTask;
        });

        await test("SPDS opening properties use exact native value types and Model Space", () =>
        {
            object Item(string parameter, object previous, object value) => new
            {
                operation = SpdsOpeningProperties.Operation,
                handles = new[] { "40FF" },
                expected_spds_token = new string('C', 64),
                parameter,
                expected_value = previous,
                value
            };
            ModifyArguments Parse(string space, params object[] operations) => ModifyValidation.Parse(Wire.Element(new
            {
                bridge_instance_id = Guid.NewGuid(),
                document_id = Guid.NewGuid(),
                operation_id = Guid.NewGuid(),
                expected_revision = "1",
                units = "Millimeters",
                target_space = space,
                operations
            }));
            void Reject(string space, params object[] operations)
            {
                try { Parse(space, operations); }
                catch (DomainException) { return; }
                throw new Exception("The invalid opening property edit was accepted.");
            }
            if (((SpdsOpeningPropertyEdit)Parse("model", Item("mirror_y", false, true)).Operations.Single()).Value is not true ||
                ((SpdsOpeningPropertyEdit)Parse("model", Item("representation", "Full", "Simple")).Operations.Single()).Value is not "Simple" ||
                ((SpdsOpeningPropertyEdit)Parse("model", Item("panel_position", 25, -25)).Operations.Single()).Value is not -25d ||
                ((SpdsOpeningPropertyEdit)Parse("model", Item("station_from_wall_start", 0, 900)).Operations.Single()).Value is not 900d)
                throw new Exception("The exact opening property values did not round-trip.");
            Reject("model", Item("mirror_x", false, "true"));
            Reject("model", Item("panel_position", 0, "25"));
            Reject("model", Item("station_from_wall_start", 0, -1));
            Reject("model", Item("representation", "Full", "full"));
            Reject("model", Item("mirror_x", false, true), Item("mirror_y", false, true));
            Reject("paper", Item("mirror_y", false, true));
            return Task.CompletedTask;
        });

        await test("SPDS wall dimensions require one current dimensional edit in Model Space", () =>
        {
            var token = new string('A', 64);
            object Item(string parameter = "height", double value = 3200, object? allowTemplateDetach = null) => new
            {
                operation = SpdsDimensions.WallOperation,
                handles = new[] { "636" },
                expected_spds_token = token,
                parameter,
                expected_value = 3000,
                value,
                allow_template_detach = allowTemplateDetach ?? false
            };
            ModifyArguments Parse(string space, params object[] operations) => ModifyValidation.Parse(Wire.Element(new
            {
                bridge_instance_id = Guid.NewGuid(),
                document_id = Guid.NewGuid(),
                operation_id = Guid.NewGuid(),
                expected_revision = "1",
                units = "Millimeters",
                target_space = space,
                operations
            }));
            static void Reject(Action action, string? code = null)
            {
                try { action(); }
                catch (DomainException error) when (code == null || error.Error.code == code) { return; }
                throw new Exception("The invalid wall edit was accepted.");
            }
            var edit = (SpdsDimensionEdit)Parse("model", Item()).Operations.Single();
            if (edit.Handle != "636" || edit.ExpectedSpdsToken != token || edit.ExpectedValue != 3000 || edit.Value != 3200 || edit.AllowTemplateDetach)
                throw new Exception("The guarded native dimensions did not round-trip.");
            if (!((SpdsDimensionEdit)Parse("model", Item(allowTemplateDetach: true)).Operations.Single()).AllowTemplateDetach)
                throw new Exception("Explicit template detach permission was discarded.");
            Reject(() => Parse("model", Item(allowTemplateDetach: "true")));
            if (((SpdsDimensionEdit)Parse("model", Item("length", 6300)).Operations.Single()).Value != 6300)
                throw new Exception("The requested wall length was discarded.");
            Reject(() => Parse("model", Item("baseline")));
            Reject(() => Parse("model", Item("layer_thickness", 130)));
            object Layer(object index, string parameter = "layer_thickness") => new
            {
                operation = SpdsDimensions.WallOperation,
                handles = new[] { "636" },
                expected_spds_token = token,
                parameter,
                expected_value = 100,
                value = 130,
                layer_index = index
            };
            if (((SpdsDimensionEdit)Parse("model", Layer(1)).Operations.Single()).LayerIndex != 1)
                throw new Exception("The layer index was lost.");
            Reject(() => Parse("model", Layer(-1)));
            Reject(() => Parse("model", Layer("1")));
            Reject(() => Parse("model", Layer(1, "thickness")));
            Reject(() => Parse("model", Item(value: 0)));
            Reject(() => Parse("model", Item(value: SpdsDimensions.Maximum + 1)));
            Reject(() => Parse("model", Item(), Item("thickness", 300)), "INVALID_OPERATION_ORDER");
            Reject(() => Parse("paper", Item()), "OUT_OF_SCOPE");

            var tool = ToolCatalog.Tools.Single(tool => tool.Name == "nanocad.modify_entities");
            var schema = tool.InputSchema.GetProperty("properties").GetProperty("operations").GetProperty("items").GetProperty("oneOf");
            if (!schema.EnumerateArray().Any(branch => branch.GetProperty("properties").GetProperty("operation") is JsonElement operation &&
                    operation.TryGetProperty("const", out var name) && name.GetString() == SpdsDimensions.WallOperation))
                throw new Exception("Missing published native wall operation.");
            return Task.CompletedTask;
        });

        await test("SPDS wall property edits validate alignment, composition and template consent", () =>
        {
            object Item(string parameter, object before, object after) => new
            {
                operation = SpdsWallProperties.Operation,
                handles = new[] { "636" },
                expected_spds_token = new string('A', 64),
                parameter,
                expected_value = before,
                value = after
            };
            ModifyArguments Parse(string space, object operation) => ModifyValidation.Parse(Wire.Element(new
            {
                bridge_instance_id = Guid.NewGuid(),
                document_id = Guid.NewGuid(),
                operation_id = Guid.NewGuid(),
                expected_revision = "1",
                units = "Millimeters",
                target_space = space,
                operations = new[] { operation }
            }));
            void Reject(string space, object operation)
            {
                try { Parse(space, operation); }
                catch (DomainException) { return; }
                throw new Exception("Unverified wall alignment or category was accepted.");
            }
            if (((SpdsWallPropertyEdit)Parse("model", Item("baseline_offset", 90, -60)).Operations.Single()).Value is not -60d ||
                ((SpdsWallPropertyEdit)Parse("model", Item("justification", "Center", "FromBaseLine")).Operations.Single()).Value
                    is not "FromBaseLine")
                throw new Exception("The requested wall property did not round-trip.");
            Reject("model", Item("wall_type", "Main", "Partition"));
            Reject("model", Item("wall_type", "Main", "DblPartition"));
            Reject("model", Item("baseline_offset", 0, "90"));
            Reject("paper", Item("representation", "Full", "Contour"));

            Dictionary<string, object?> Layer(string parameter, object? previous, object value) => new()
            {
                ["operation"] = SpdsWallProperties.Operation,
                ["handles"] = new[] { "636" },
                ["expected_spds_token"] = new string('A', 64),
                ["parameter"] = parameter,
                ["expected_value"] = previous,
                ["value"] = value,
                ["layer_index"] = 1
            };
            var material = Layer("layer_material", null, "\u0411\u0435\u0442\u043E\u043D");
            material["allow_template_detach"] = true;
            if (Parse("model", material).Operations.Single() is not SpdsWallPropertyEdit
                { LayerIndex: 1, ExpectedValue: null, Value: "\u0411\u0435\u0442\u043E\u043D", AllowTemplateDetach: true } ||
                Parse("model", Layer("layer_position", 1, 0)).Operations.Single() is not SpdsWallPropertyEdit
                { LayerIndex: 1, ExpectedValue: 1, Value: 0 } ||
                Parse("model", Layer("layer_priority", -1, 30)).Operations.Single() is not SpdsWallPropertyEdit
                { ExpectedValue: -1, Value: 30 } ||
                Parse("model", Item("components_are_reversed", false, true)).Operations.Single() is not SpdsWallPropertyEdit
                { ExpectedValue: false, Value: true })
                throw new Exception("The layer operations lost a typed value or their source index.");
            Reject("model", Item("layer_material", "\u041A\u0438\u0440\u043F\u0438\u0447", "\u0411\u0435\u0442\u043E\u043D"));
            Reject("model", Layer("layer_material", "\u041A\u0438\u0440\u043F\u0438\u0447", "\r\n"));
            Reject("model", Layer("layer_position", 1, -1));
            Reject("model", Layer("layer_priority", 10, 4.5));
            Reject("model", Layer("components_are_reversed", false, true));
            Reject("model", Layer("wall_type", "Main", "Internal"));
            var inserted = Layer("layer_insert", 3, new { material = "\u0411\u0435\u0442\u043E\u043D", thickness = 62.5 });
            var removed = Layer("layer_remove", 3, false);
            removed["value"] = null;
            if (Parse("model", inserted).Operations.Single() is not SpdsWallPropertyEdit
                { LayerIndex: 1, ExpectedValue: 3, Value: SpdsWallLayerAddition { Material: "\u0411\u0435\u0442\u043E\u043D", Thickness: 62.5 } } ||
                Parse("model", removed).Operations.Single() is not SpdsWallPropertyEdit { LayerIndex: 1, ExpectedValue: 3, Value: null })
                throw new Exception("Wall composition edits lost their index, layer count or material definition.");
            Reject("model", Layer("layer_insert", 3, new { material = "\u0411\u0435\u0442\u043E\u043D", thickness = 0 }));
            Reject("model", Layer("layer_insert", 3, new { material = "\u0411\u0435\u0442\u043E\u043D", thickness = 75, priority = 10 }));
            Reject("model", Layer("layer_insert", 0, new { material = "\u0411\u0435\u0442\u043E\u043D", thickness = 75 }));
            Reject("model", Layer("layer_remove", 3, 1));
            removed.Remove("value");
            Reject("model", removed);
            var oldHatch = new { type = "custom", pattern = "\u041A\u0438\u0440\u043F\u0438\u0447", scale = 0.2, angle = 0 };
            if (Parse("model", Layer("layer_hatch", oldHatch, new { type = "predefined", pattern = "ANSI31", scale = 0.65, angle = Math.PI / 6 }))
                    .Operations.Single() is not SpdsWallPropertyEdit
                    {
                        LayerIndex: 1,
                        ExpectedValue: SpdsWallHatchSpec { type: "custom", pattern: "\u041A\u0438\u0440\u043F\u0438\u0447", scale: 0.2 },
                        Value: SpdsWallHatchSpec { type: "predefined", pattern: "ANSI31", scale: 0.65, angle: not null }
                    } ||
                Parse("model", Layer("layer_hatch", oldHatch, new { type = "lines", spacing = 0.4, angle = 0 })).Operations.Single()
                    is not SpdsWallPropertyEdit { Value: SpdsWallHatchSpec { type: "lines", spacing: 0.4 } })
                throw new Exception("Wall hatch edits lost the type, pattern, scale, angle or line spacing.");
            Reject("model", Layer("layer_hatch", oldHatch, new { type = "predefined", pattern = "ANSI31", scale = 0, angle = 0 }));
            Reject("model", Layer("layer_hatch", oldHatch, new { type = "custom", pattern = @"C:\ANSI31", scale = 1, angle = 0 }));
            Reject("model", Layer("layer_hatch", oldHatch, new { type = "lines", scale = 1, angle = 0 }));
            Reject("model", Layer("layer_hatch", oldHatch, new { type = "solid", angle = 0 }));
            return Task.CompletedTask;
        });

        await test("SPDS stair dimensions accept width and tread depth, with zero permitted only for rise", () =>
        {
            ModifyArguments Parse(string parameter, double value) => ModifyValidation.Parse(Wire.Element(new
            {
                bridge_instance_id = Guid.NewGuid(),
                document_id = Guid.NewGuid(),
                operation_id = Guid.NewGuid(),
                expected_revision = "1",
                units = "Millimeters",
                target_space = "model",
                operations = new[] { new { operation = SpdsDimensions.StairOperation, handles = new[] { "12EB" },
                    expected_spds_token = new string('B', 64), parameter, expected_value = parameter == "step_count" ? 11 : 1200, value } }
            }));
            var edit = (SpdsDimensionEdit)Parse("height", 0).Operations.Single();
            if (edit.OperationName != SpdsDimensions.StairOperation || edit.Parameter != "height" || edit.Value != 0 ||
                ((SpdsDimensionEdit)Parse("width", 1250).Operations.Single()).Value != 1250 ||
                ((SpdsDimensionEdit)Parse("step_depth", 320).Operations.Single()).Value != 320 ||
                ((SpdsDimensionEdit)Parse("step_count", 12).Operations.Single()).Value != 12 ||
                ((SpdsDimensionEdit)Parse("run", 3600).Operations.Single()).Value != 3600 ||
                ((SpdsDimensionEdit)Parse("first_step_offset", 75).Operations.Single()).Value != 75 ||
                ((SpdsDimensionEdit)Parse("last_step_offset", 0).Operations.Single()).Value != 0 ||
                ((SpdsDimensionEdit)Parse("start_left", 50).Operations.Single()).Value != 50)
                throw new Exception("The stair writer lost the requested dimension.");
            foreach (var incorrect in new[] { ("thickness", 1250d), ("width", 0d), ("height", -1d), ("step_depth", 0d), ("step_count", 12.5d),
                ("run", 0d), ("first_step_offset", -1d), ("last_step_offset", -1d) })
            {
                try { Parse(incorrect.Item1, incorrect.Item2); }
                catch (DomainException) { continue; }
                throw new Exception("An invalid stair operation was accepted.");
            }
            return Task.CompletedTask;
        });

        await test("SPDS openings distinguish sill elevation from strictly positive width and height", () =>
        {
            ModifyArguments Parse(string parameter, double value) => ModifyValidation.Parse(Wire.Element(new
            {
                bridge_instance_id = Guid.NewGuid(),
                document_id = Guid.NewGuid(),
                operation_id = Guid.NewGuid(),
                expected_revision = "1",
                units = "Millimeters",
                target_space = "model",
                operations = new[] { new { operation = SpdsDimensions.OpeningOperation, handles = new[] { "40FF" },
                    expected_spds_token = new string('C', 64), parameter, expected_value = 900, value } }
            }));
            var edit = (SpdsDimensionEdit)Parse("sill_height", 0).Operations.Single();
            if (edit.OperationName != SpdsDimensions.OpeningOperation || edit.Parameter != "sill_height" || edit.Value != 0 ||
                ((SpdsDimensionEdit)Parse("height", 1100).Operations.Single()).Value != 1100 ||
                ((SpdsDimensionEdit)Parse("width", 1250).Operations.Single()).Value != 1250 ||
                ((SpdsDimensionEdit)Parse("length", 130).Operations.Single()).Value != 130)
                throw new Exception("The opening dimensions did not round-trip.");
            foreach (var incorrect in new[] { ("width", 0d), ("height", 0d), ("length", 0d), ("sill_height", -1d) })
            {
                try { Parse(incorrect.Item1, incorrect.Item2); }
                catch (DomainException) { continue; }
                throw new Exception("An invalid opening operation was accepted.");
            }
            return Task.CompletedTask;
        });
    }
}
