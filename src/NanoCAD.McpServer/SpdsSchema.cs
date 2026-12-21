using System.Text.Json.Nodes;
using NanoCAD.Contracts;

namespace NanoCAD.McpServer;

internal static class SpdsSchema
{
    private static JsonObject Text() => new() { ["type"] = "string" };
    private static JsonObject Number() => new() { ["type"] = "number" };
    private static JsonObject Index() => new() { ["type"] = "integer", ["minimum"] = 0 };
    private static JsonObject Token() => new() { ["type"] = "string", ["pattern"] = "^[0-9A-Fa-f]{64}$" };
    private static JsonObject Direction() => new() { ["type"] = "string", ["enum"] = new JsonArray("standalone", "x", "y", "radial", "angular") };
    private static JsonObject Array(JsonObject items) => new() { ["type"] = "array", ["items"] = items };
    private static JsonObject Nullable(JsonObject value) => new() { ["anyOf"] = new JsonArray(value, new JsonObject { ["type"] = "null" }) };
    private static JsonObject WallParameters() => new() { ["enum"] = new JsonArray("height", "thickness", "length", "layer_thickness") };
    private static JsonObject WallPropertyParameters() => new()
    {
        ["enum"] = new JsonArray("justification", "baseline_offset", "representation", "wall_type",
        "layer_material", "layer_position", "layer_priority", "components_are_reversed", "layer_insert", "layer_remove", "layer_hatch")
    };
    private static JsonObject WallJustification() => new() { ["enum"] = new JsonArray("Left", "Center", "Right", "FromBaseLine") };
    private static JsonObject WallRepresentation() => new() { ["enum"] = new JsonArray("Full", "Contour", "Simple") };
    private static JsonObject WallType() => new() { ["enum"] = new JsonArray("Main", "Internal") };
    private static JsonObject WallAxisOffset() =>
        new() { ["type"] = "number", ["minimum"] = -SpdsDimensions.Maximum, ["maximum"] = SpdsDimensions.Maximum };
    private static JsonObject WallMaterialName() => new() { ["type"] = "string", ["maxLength"] = SpdsWallProperties.MaximumMaterialNameLength };
    private static JsonObject WallLayerAddition()
    {
        var material = WallMaterialName();
        material["minLength"] = 1;
        return Object(new JsonObject
        {
            ["material"] = material,
            ["thickness"] = new JsonObject { ["type"] = "number", ["exclusiveMinimum"] = 0, ["maximum"] = SpdsDimensions.Maximum }
        });
    }
    private static JsonObject WallHatchSettings()
    {
        JsonObject Positive() => new() { ["type"] = "number", ["exclusiveMinimum"] = 0, ["maximum"] = SpdsDimensions.Maximum };
        return new JsonObject
        {
            ["oneOf"] = new JsonArray(
                Object(new JsonObject
                {
                    ["type"] = new JsonObject { ["enum"] = new JsonArray("predefined", "custom") },
                    ["pattern"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = SpdsWallHatchSpec.MaximumPatternNameLength },
                    ["scale"] = Positive(),
                    ["angle"] = Number()
                }),
                Object(new JsonObject { ["type"] = new JsonObject { ["const"] = "lines" }, ["spacing"] = Positive(), ["angle"] = Number() }),
                Object(new JsonObject { ["type"] = new JsonObject { ["enum"] = new JsonArray("solid", "none") } }))
        };
    }

    private static JsonObject WallPropertyValue() => new()
    {
        ["anyOf"] = new JsonArray(Nullable(WallMaterialName()), WallAxisOffset(),
        new JsonObject { ["type"] = "integer" }, new JsonObject { ["type"] = "boolean" }, WallHatchSettings())
    };
    private static JsonObject BoundsWcs() => Nullable(Object(new JsonObject { ["min"] = Array(Number()), ["max"] = Array(Number()) }));
    private static JsonObject Object(JsonObject properties) => new()
    {
        ["type"] = "object",
        ["additionalProperties"] = false,
        ["properties"] = properties,
        ["required"] = new JsonArray(properties.Select(pair => (JsonNode?)JsonValue.Create(pair.Key)).ToArray())
    };

    internal static JsonObject LabelOperation()
    {
        var handles = Array(new JsonObject { ["type"] = "string", ["pattern"] = "^[0-9A-Fa-f]{1,16}$" });
        handles["minItems"] = 1;
        handles["maxItems"] = 1;
        var operation = Object(new JsonObject
        {
            ["operation"] = new JsonObject { ["type"] = "string", ["const"] = SpdsAxisLabels.Operation },
            ["handles"] = handles,
            ["expected_axis_token"] = Token(),
            ["direction"] = Direction(),
            ["axis_index"] = Index(),
            ["marker_index"] = Index(),
            ["expected_label"] = new JsonObject { ["type"] = "string", ["maxLength"] = 128 },
            ["label"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 128 }
        });
        operation["properties"]!.AsObject()["allow_manual_numbering"] = new JsonObject
        {
            ["type"] = "boolean",
            ["default"] = false,
            ["description"] = "Permit the selected grid direction to switch from automatic to manual numbering while retaining the other labels. Set only when authorized."
        };
        operation["description"] = "Change one observed marker label on a native local SPDS axis or rectangular/polar axis grid in Model Space. Read inspect_objects with sections:[\"spds\"]. Copy the current token, direction, axis index, marker index and old label. An individual axis has direction standalone and index 0. Use a single-line literal label. Submit one operation per request. A native failure after mutation may leave a change; inspect again before retrying.";
        return operation;
    }

    internal static JsonObject Inventory(JsonObject reference) => Object(new JsonObject
    {
        ["kind"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("axis", "rectangular_axis_grid", "polar_axis_grid") },
        ["ref"] = reference.DeepClone(),
        ["expected_axis_token"] = Token(),
        ["axes"] = Array(Object(new JsonObject
        {
            ["direction"] = Direction(),
            ["index"] = Index(),
            ["axis_type"] = Text(),
            ["geometry"] = Array(Number()),
            ["visible"] = new JsonObject { ["type"] = "boolean" },
            ["markers_hidden"] = new JsonObject { ["type"] = "boolean" },
            ["back_markers_hidden"] = new JsonObject { ["type"] = "boolean" },
            ["spacing_from_previous"] = Nullable(Number()),
            ["editable_parameters"] = Array(AxisPropertyParameter()),
            ["naming_mode"] = new JsonObject { ["enum"] = new JsonArray("manual", "automatic_from_start", "automatic_from_end", null) },
            ["markers"] = Array(Object(new JsonObject
            {
                ["index"] = Index(),
                ["label"] = Text(),
                ["center_ocs"] = Array(Number()),
                ["radius"] = Number()
            }))
        }))
    });

    internal static JsonObject Change(JsonObject reference) => Object(new JsonObject
    {
        ["ref"] = reference.DeepClone(),
        ["direction"] = Direction(),
        ["axis_index"] = Index(),
        ["marker_index"] = Index(),
        ["previous_label"] = Text(),
        ["label"] = Text(),
        ["expected_axis_token"] = Token()
    });

    private static JsonObject AxisPropertyParameter() =>
        new() { ["enum"] = new JsonArray("visible", "markers_hidden", "back_markers_hidden", "spacing_from_previous") };

    private static JsonObject AxisSpacing() =>
        new() { ["type"] = "number", ["exclusiveMinimum"] = 0, ["maximum"] = SpdsDimensions.Maximum };

    private static JsonObject AxisPropertyValue() =>
        new() { ["anyOf"] = new JsonArray(new JsonObject { ["type"] = "boolean" }, AxisSpacing()) };

    internal static JsonObject AxisPropertyOperation()
    {
        var handles = Array(new JsonObject { ["type"] = "string", ["pattern"] = "^[0-9A-Fa-f]{1,16}$" });
        handles["minItems"] = 1;
        handles["maxItems"] = 1;
        var operation = Object(new JsonObject
        {
            ["operation"] = new JsonObject { ["const"] = SpdsAxisProperties.Operation },
            ["handles"] = handles,
            ["expected_axis_token"] = Token(),
            ["direction"] = Direction(),
            ["axis_index"] = Index(),
            ["parameter"] = AxisPropertyParameter(),
            ["expected_value"] = AxisPropertyValue(),
            ["value"] = AxisPropertyValue()
        });
        operation["description"] = "Edit one observed SPDS axis in Model Space. visible, markers_hidden and back_markers_hidden use booleans. spacing_from_previous edits a positive perpendicular distance in millimeters for an eligible rectangular-grid axis after the first. The native grid moves subsequent axes, stretches the perpendicular axes and recalculates marker centers. Read editable_parameters and the current value from inspect_objects with sections:[\"spds\"]. Preview with validate_only.";
        operation["allOf"] = new JsonArray(
            ParameterValueRule(new JsonArray("visible", "markers_hidden", "back_markers_hidden"), new JsonObject { ["type"] = "boolean" }),
            ParameterValueRule(new JsonArray("spacing_from_previous"), AxisSpacing()));
        return operation;
    }

    internal static JsonObject AxisPropertyChange(JsonObject reference) => Object(new JsonObject
    {
        ["ref"] = reference.DeepClone(),
        ["direction"] = Direction(),
        ["axis_index"] = Index(),
        ["parameter"] = AxisPropertyParameter(),
        ["previous_value"] = AxisPropertyValue(),
        ["value"] = AxisPropertyValue(),
        ["expected_axis_token"] = Token()
    });

    internal static JsonObject DimensionOperation(string operationName)
    {
        bool stair = operationName == SpdsDimensions.StairOperation;
        bool opening = operationName == SpdsDimensions.OpeningOperation;
        var handles = Array(new JsonObject { ["type"] = "string", ["pattern"] = "^[0-9A-Fa-f]{1,16}$" });
        handles["minItems"] = 1;
        handles["maxItems"] = 1;
        var operation = Object(new JsonObject
        {
            ["operation"] = new JsonObject { ["const"] = operationName },
            ["handles"] = handles,
            ["expected_spds_token"] = Token(),
            ["parameter"] = opening ? OpeningParameters() : stair ? StairParameters() : WallParameters(),
            ["expected_value"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = SpdsDimensions.Maximum },
            ["value"] = new JsonObject { ["type"] = "number", [stair || opening ? "minimum" : "exclusiveMinimum"] = 0, ["maximum"] = SpdsDimensions.Maximum }
        });
        if (!opening)
            operation["properties"]!.AsObject()["allow_template_detach"] = new JsonObject
            {
                ["type"] = "boolean",
                ["default"] = false,
                ["description"] = "Allow the native dimension setter to detach the existing catalog template as part of the edit. Set only when authorized."
            };
        string scope = operationName switch
        {
            SpdsDimensions.StairOperation => "Edit native SPDS stair rise (height), width, run, end step offsets, step_depth, step_count or an individual side width from edge_widths. Total width requires a straight untapered run. Individual side widths support straight tapered runs; the native total becomes the larger end width. Run retains the start point and direction. Run and offsets can recalculate the step count. Setting count uses uniform tread depth over the usable run. Dependent stairs are outside this scope.",
            SpdsDimensions.OpeningOperation => "Edit the native door or window width, height or detached depth (length). A window also supports sill_height. An attached opening requires a verified straight wall and gets its depth from that wall. The catalog template, other dimensions, wall link and observed neighbouring data are verified after the edit.",
            _ => "Edit native SPDS wall height, thickness or length, or layer_thickness from materials using its zero-based layer_index. Total thickness requires a straight, single-material wall without attached openings or persistent reactors. Length also disallows openings. Layer thickness supports an isolated straight wall with aligned native doors and windows whose sizes, placement, wall links and through cuts are retained. The wall cannot grow beyond their existing cut depth. Preview verifies the proposed scope and neighboring walls."
        };
        operation["description"] = scope + " Change one dimension in millimeters in Model Space. Read inspect_objects with sections:[\"spds\"] and use an editable parameter, its current value, and the token. Preview with validate_only. If native work has started, inspect any unknown result before retrying.";
        if (stair || opening) operation["allOf"] = new JsonArray(new JsonObject
        {
            ["if"] = new JsonObject { ["properties"] = new JsonObject { ["parameter"] = new JsonObject { ["enum"] = stair ? new JsonArray("width", "run", "step_depth", "step_count") : new JsonArray("width", "height", "length") } } },
            ["then"] = new JsonObject { ["properties"] = new JsonObject { ["value"] = new JsonObject { ["exclusiveMinimum"] = 0 } } }
        });
        if (stair) operation["allOf"]!.AsArray().Add(new JsonObject
        {
            ["if"] = new JsonObject { ["properties"] = new JsonObject { ["parameter"] = new JsonObject { ["const"] = "step_count" } } },
            ["then"] = new JsonObject
            {
                ["properties"] = new JsonObject
                {
                    ["expected_value"] = Index(),
                    ["value"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1 }
                }
            }
        });
        if (!stair && !opening)
        {
            operation["properties"]!["layer_index"] = Index();
            operation["allOf"] = new JsonArray(new JsonObject
            {
                ["if"] = new JsonObject { ["properties"] = new JsonObject { ["parameter"] = new JsonObject { ["const"] = "layer_thickness" } } },
                ["then"] = new JsonObject { ["required"] = new JsonArray("layer_index") },
                ["else"] = new JsonObject { ["not"] = new JsonObject { ["required"] = new JsonArray("layer_index") } }
            });
        }
        return operation;
    }

    internal static JsonObject NoteInventory(JsonObject reference)
    {
        var schema = Object(new JsonObject
        {
            ["kind"] = new JsonObject { ["const"] = "note" },
            ["ref"] = reference.DeepClone(),
            ["native_type"] = Text(),
            ["fields"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = Nullable(Text()) },
            ["bounds_wcs"] = BoundsWcs(),
            ["expected_spds_token"] = Token(),
            ["independent"] = new JsonObject { ["type"] = "boolean" }
        });

        schema["properties"]!["multilayer"] = Nullable(MultilayerNoteInventory());
        return schema;
    }

    internal static JsonObject WallInventory(JsonObject reference) => Object(new JsonObject
    {
        ["kind"] = new JsonObject { ["const"] = "wall" },
        ["ref"] = reference.DeepClone(),
        ["height"] = Number(),
        ["thickness"] = Number(),
        ["length"] = Number(),
        ["floor"] = Nullable(Text()),
        ["template_id"] = Nullable(Text()),
        ["is_arc"] = new JsonObject { ["type"] = "boolean" },
        ["baseline"] = Array(Number()),
        ["representation"] = Text(),
        ["wall_type"] = Text(),
        ["justification"] = Text(),
        ["baseline_offset"] = Number(),
        ["components_are_reversed"] = new JsonObject { ["type"] = "boolean" },
        ["bounds_wcs"] = BoundsWcs(),
        ["openings"] = Array(Object(new JsonObject
        {
            ["handle"] = Text(),
            ["bottom"] = Nullable(Number()),
            ["height"] = Nullable(Number()),
            ["placement"] = Nullable(Array(Number()))
        })),
        ["materials"] = Array(Object(new JsonObject
        {
            ["name"] = Nullable(Text()),
            ["width"] = Number(),
            ["priority"] = Number(),
            ["color"] = Number(),
            ["hatch"] = Nullable(Object(new JsonObject
            {
                ["pattern"] = Text(),
                ["scale"] = Number(),
                ["angle"] = Number(),
                ["double_pattern"] = new JsonObject { ["type"] = "boolean" },
                ["native_type"] = Text(),
                ["settings"] = Nullable(WallHatchSettings())
            }))
        })),
        ["material_choices"] = Array(WallMaterialName()),
        ["editable_parameters"] = Array(new JsonObject { ["anyOf"] = new JsonArray(WallParameters(), WallPropertyParameters()) }),
        ["blocked_parameters"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = Text() },
        ["minimum_height"] = Nullable(Number()),
        ["expected_spds_token"] = Token()
    });

    internal static JsonObject WallPropertyOperation()
    {
        var handles = Array(new JsonObject { ["type"] = "string", ["pattern"] = "^[0-9A-Fa-f]{1,16}$" });
        handles["minItems"] = 1;
        handles["maxItems"] = 1;
        var operation = Object(new JsonObject
        {
            ["operation"] = new JsonObject { ["const"] = SpdsWallProperties.Operation },
            ["handles"] = handles,
            ["expected_spds_token"] = Token(),
            ["parameter"] = WallPropertyParameters(),
            ["expected_value"] = WallPropertyValue(),
            ["value"] = new JsonObject { ["anyOf"] = new JsonArray(WallPropertyValue(), WallLayerAddition()) }
        });
        operation["properties"]!.AsObject()["layer_index"] = Index();
        operation["properties"]!.AsObject()["allow_template_detach"] = new JsonObject { ["type"] = "boolean", ["default"] = false };
        operation["description"] = "Edit one property of an isolated straight SPDS wall. Inspect sections:[\"spds\"] for the current token and eligible fields. " +
            "Layer edits support aligned native doors and windows with verified links and through cuts. A wall cannot grow beyond their existing cut depth. " +
            "Offset requires FromBaseLine. layer_material replaces the selected layer's material and hatch while retaining width, color and priority. " +
            "For layer_hatch, copy materials[layer_index].hatch.settings as expected_value, or use {type:'none'} if hatch is null. Supply the desired settings as value. " +
            "Angles are in radians. Patterned hatches have scale and lines use spacing. Hatches appear in Full representation. " +
            "For layer_position, use the current layer_index as expected_value and the destination index as value. " +
            "For layer_insert and layer_remove, expected_value is the current materials length. Insert before layer_index, or append at an index equal to the count, with value {material, thickness} in millimeters. " +
            "Choose material from material_choices. Remove at layer_index with value:null. At least one layer must remain. These edits return the previous and current layer counts and thicknesses. " +
            "Indices address the stored materials list even when components_are_reversed is true. A layer edit on a templated wall requires explicit allow_template_detach. Preview with validate_only.";
        var proposedMaterial = WallMaterialName();
        proposedMaterial["minLength"] = 1;
        operation["allOf"] = new JsonArray(
            ParameterValueRule(new JsonArray("justification"), WallJustification()),
            ParameterValueRule(new JsonArray("baseline_offset"), WallAxisOffset()),
            ParameterValueRule(new JsonArray("representation"), WallRepresentation()),
            ParameterValueRule(new JsonArray("wall_type"), WallType()),
            ParameterValueRule(new JsonArray("layer_material"), proposedMaterial, Nullable(WallMaterialName())),
            ParameterValueRule(new JsonArray("layer_position"), Index()),
            ParameterValueRule(new JsonArray("layer_priority"), Index(), new JsonObject { ["type"] = "integer" }),
            ParameterValueRule(new JsonArray("layer_hatch"), WallHatchSettings()),
            ParameterValueRule(new JsonArray("components_are_reversed"), new JsonObject { ["type"] = "boolean" }),
            ParameterValueRule(new JsonArray("layer_insert"), WallLayerAddition(), new JsonObject { ["type"] = "integer", ["minimum"] = 1 }),
            ParameterValueRule(new JsonArray("layer_remove"), new JsonObject { ["type"] = "null" }, new JsonObject { ["type"] = "integer", ["minimum"] = 1 }),
            new JsonObject
            {
                ["if"] = new JsonObject
                {
                    ["properties"] = new JsonObject
                    { ["parameter"] = new JsonObject { ["enum"] = new JsonArray("layer_material", "layer_position", "layer_priority", "layer_insert", "layer_remove", "layer_hatch") } }
                },
                ["then"] = new JsonObject { ["required"] = new JsonArray("layer_index") },
                ["else"] = new JsonObject { ["not"] = new JsonObject { ["required"] = new JsonArray("layer_index") } }
            },
            new JsonObject
            {
                ["if"] = new JsonObject
                {
                    ["properties"] = new JsonObject
                    { ["parameter"] = new JsonObject { ["enum"] = new JsonArray("justification", "baseline_offset", "representation", "wall_type") } }
                },
                ["then"] = new JsonObject { ["not"] = new JsonObject { ["required"] = new JsonArray("allow_template_detach") } }
            });
        return operation;
    }

    internal static JsonObject WallPropertyChange(JsonObject reference)
    {
        var result = Object(new JsonObject
        {
            ["ref"] = reference.DeepClone(),
            ["parameter"] = WallPropertyParameters(),
            ["previous_value"] = WallPropertyValue(),
            ["value"] = WallPropertyValue(),
            ["expected_spds_token"] = Token()
        });
        result["properties"]!.AsObject()["layer_index"] = Index();
        result["properties"]!.AsObject()["template_detached"] = new JsonObject { ["type"] = "boolean" };
        result["properties"]!.AsObject()["previous_thickness"] = Number();
        result["properties"]!.AsObject()["thickness"] = Number();
        return result;
    }

    internal static JsonObject StairInventory(JsonObject reference) => Object(new JsonObject
    {
        ["kind"] = new JsonObject { ["const"] = "stair" },
        ["ref"] = reference.DeepClone(),
        ["height"] = Number(),
        ["width"] = Number(),
        ["template_id"] = Nullable(Text()),
        ["is_arc"] = new JsonObject { ["type"] = "boolean" },
        ["baseline"] = Array(Number()),
        ["justification"] = Text(),
        ["run"] = Number(),
        ["step_count"] = Index(),
        ["step_depth"] = Number(),
        ["first_step_offset"] = Number(),
        ["last_step_offset"] = Number(),
        ["bounds_wcs"] = BoundsWcs(),
        ["edge_widths"] = Object(new JsonObject
        {
            ["start_left"] = Number(),
            ["start_right"] = Number(),
            ["end_left"] = Number(),
            ["end_right"] = Number()
        }),
        ["editable_parameters"] = Array(StairParameters()),
        ["blocked_parameters"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = Text() },
        ["expected_spds_token"] = Token()
    });

    internal static JsonObject DimensionChange(JsonObject reference)
    {
        var result = Object(new JsonObject
        {
            ["ref"] = reference.DeepClone(),
            ["kind"] = new JsonObject { ["enum"] = new JsonArray("wall", "stair", "door", "window") },
            ["parameter"] = new JsonObject
            {
                ["enum"] = new JsonArray("height", "thickness", "length", "layer_thickness", "width", "sill_height",
                "step_depth", "step_count", "run", "first_step_offset", "last_step_offset", "start_left", "start_right", "end_left", "end_right")
            },
            ["previous_value"] = Number(),
            ["value"] = Number(),
            ["expected_spds_token"] = Token(),
            ["previous_template_id"] = Nullable(Text()),
            ["template_id"] = Nullable(Text())
        });
        result["properties"]!["previous_step_count"] = Index();
        result["properties"]!["step_count"] = Index();
        result["properties"]!["previous_step_depth"] = Number();
        result["properties"]!["step_depth"] = Number();
        result["properties"]!["layer_index"] = Index();
        result["properties"]!["previous_thickness"] = Number();
        result["properties"]!["thickness"] = Number();
        return result;
    }

    private static JsonObject StairParameters() => new()
    {
        ["enum"] = new JsonArray("height", "width", "step_depth", "step_count",
        "run", "first_step_offset", "last_step_offset", "start_left", "start_right", "end_left", "end_right")
    };

    private static JsonObject OpeningParameters() => new() { ["enum"] = new JsonArray("width", "height", "length", "sill_height") };

    private static JsonObject OpeningPropertyParameters() =>
        new() { ["enum"] = new JsonArray("mirror_x", "mirror_y", "representation", "panel_position", "station_from_wall_start") };

    private static JsonObject OpeningPropertyValue() => new()
    {
        ["anyOf"] = new JsonArray(new JsonObject { ["type"] = "boolean" },
            new JsonObject { ["enum"] = new JsonArray("Full", "Simple") },
            new JsonObject { ["type"] = "number", ["minimum"] = -SpdsDimensions.Maximum, ["maximum"] = SpdsDimensions.Maximum })
    };

    internal static IEnumerable<JsonObject> LifecycleOperations()
    {
        JsonObject Pair() => new() { ["type"] = "array", ["items"] = WallAxisOffset(), ["minItems"] = 2, ["maxItems"] = 2 };
        JsonObject Size(double min = 1e-6) => new() { ["type"] = "number", ["minimum"] = min, ["maximum"] = SpdsDimensions.Maximum };
        JsonObject Build(string name, string description, JsonObject fields)
        {
            int count = name == SpdsLifecycle.CreateWall ? 0 : 1;
            fields["operation"] = new JsonObject { ["const"] = name };
            fields["handles"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["type"] = "string", ["pattern"] = "^[0-9A-Fa-f]{1,16}$" },
                ["minItems"] = count,
                ["maxItems"] = count
            };
            if (count != 0) fields["expected_spds_token"] = Token();
            var schema = Object(fields);
            schema["description"] = description + " Sole Model operation. Preview first. Inspect sections=[spds] after commit.";
            return schema;
        }
        yield return Build(SpdsLifecycle.CreateWall, "Create a straight centered native wall on the current layer. Use handles=[], WCS XY in mm and an exact catalog material.", new()
        {
            ["start"] = Pair(),
            ["end"] = Pair(),
            ["height"] = Size(),
            ["thickness"] = Size(),
            ["material"] = WallMaterialName()
        });
        yield return Build(SpdsLifecycle.Endpoints, "Replace both WCS XY endpoints of one straight wall. Openings follow at their original stations.", new()
        {
            ["start"] = Pair(),
            ["end"] = Pair()
        });
        var opening = Build(SpdsLifecycle.CreateOpening, "Cut a native door, passage or window into a straight wall. start_station is the lower jamb station from the wall start. Windows require sill_height.", new()
        {
            ["opening_kind"] = new JsonObject { ["enum"] = new JsonArray("door", "passage", "window") },
            ["start_station"] = Size(0),
            ["width"] = Size(),
            ["height"] = Size()
        });
        opening["properties"]!["sill_height"] = Size(0);
        opening["allOf"] = new JsonArray(new JsonObject
        {
            ["if"] = new JsonObject { ["properties"] = new JsonObject { ["opening_kind"] = new JsonObject { ["const"] = "window" } } },
            ["then"] = new JsonObject { ["required"] = new JsonArray("sill_height") },
            ["else"] = new JsonObject { ["not"] = new JsonObject { ["required"] = new JsonArray("sill_height") } }
        });
        yield return opening;
        yield return Build(SpdsLifecycle.Note, "Translate one native SPDS note by WCS XY displacement in millimeters or set one supported text field.", new()
        {
            ["parameter"] = new JsonObject { ["enum"] = new JsonArray("displacement", "knot", "sheet", "note", "first_line", "second_line") },
            ["value"] = new JsonObject { ["oneOf"] = new JsonArray(Pair(), WallMaterialName()) }
        });
        yield return Build(SpdsLifecycle.Erase, "Erase one supported SPDS object. No cascade. Remove attached openings separately before their wall.", new());
    }

    internal static JsonObject OpeningCopyOperation()
    {
        var handles = Array(new JsonObject { ["type"] = "string", ["pattern"] = "^[0-9A-Fa-f]{1,16}$" });
        handles["minItems"] = 2;
        handles["maxItems"] = 2;
        handles["uniqueItems"] = true;
        var displacement = Array(new JsonObject { ["type"] = "number", ["minimum"] = -SpdsDimensions.Maximum, ["maximum"] = SpdsDimensions.Maximum });
        displacement["minItems"] = 2;
        displacement["maxItems"] = 2;
        var operation = Object(new JsonObject
        {
            ["operation"] = new JsonObject { ["const"] = SpdsOpeningCopy.Operation },
            ["handles"] = handles,
            ["expected_spds_token"] = Token(),
            ["expected_wall_token"] = Token(),
            ["displacement"] = displacement
        });
        operation["properties"]!["window_angle_degrees"] = new JsonObject
        {
            ["type"] = "number",
            ["minimum"] = 0,
            ["exclusiveMaximum"] = 360,
            ["description"] = "Windows only. Absolute WCS angle in degrees CCW from +X, from insertion to opposite jamb along the destination wall. Omit to keep the direction."
        };
        operation["description"] = "Copy one native SPDS window, door or open passage to a different straight wall of equal thickness in Model. Walls must be parallel unless window_angle_degrees is supplied for a window. Use this instead of ordinary copy. handles in order: source opening, destination wall. Read sections:[\"spds\"] on both. Pass their expected_spds_token as expected_spds_token and expected_wall_token respectively. displacement is a nonzero WCS [dx,dy] translation of the insertion point in mm to the destination centerline. Sole operation. Preview first. Reinspect both walls and the created opening after commit. A started failure can leave a partial copy.";
        return operation;
    }

    internal static JsonObject OpeningPropertyOperation()
    {
        var handles = Array(new JsonObject { ["type"] = "string", ["pattern"] = "^[0-9A-Fa-f]{1,16}$" });
        handles["minItems"] = 1;
        handles["maxItems"] = 1;
        var operation = Object(new JsonObject
        {
            ["operation"] = new JsonObject { ["const"] = SpdsOpeningProperties.Operation },
            ["handles"] = handles,
            ["expected_spds_token"] = Token(),
            ["parameter"] = OpeningPropertyParameters(),
            ["expected_value"] = OpeningPropertyValue(),
            ["value"] = OpeningPropertyValue()
        });
        operation["description"] = "Set one native SPDS door or window property. mirror_x and mirror_y are booleans. representation is Full or Simple. panel_position is a signed frame offset in millimeters for an attached window. station_from_wall_start moves an attached opening along a verified straight wall, in millimeters from the wall's native start point. Preview checks the wall footprint and overlap with other openings. Read current values and editable_parameters from inspect_objects with sections:[\"spds\"].";
        operation["allOf"] = new JsonArray(
            ParameterValueRule(new JsonArray("mirror_x", "mirror_y"), new JsonObject { ["type"] = "boolean" }),
            ParameterValueRule(new JsonArray("representation"), new JsonObject { ["enum"] = new JsonArray("Full", "Simple") }),
            ParameterValueRule(new JsonArray("panel_position"), Number()),
            ParameterValueRule(new JsonArray("station_from_wall_start"), new JsonObject { ["type"] = "number", ["minimum"] = 0 }));
        return operation;
    }

    private static JsonObject ParameterValueRule(JsonArray parameters, JsonObject value, JsonObject? expected = null) => new()
    {
        ["if"] = new JsonObject { ["properties"] = new JsonObject { ["parameter"] = new JsonObject { ["enum"] = parameters } } },
        ["then"] = new JsonObject { ["properties"] = new JsonObject { ["expected_value"] = expected ?? value.DeepClone(), ["value"] = value } }
    };

    internal static JsonObject OpeningPropertyChange(JsonObject reference) => Object(new JsonObject
    {
        ["ref"] = reference.DeepClone(),
        ["kind"] = new JsonObject { ["enum"] = new JsonArray("door", "window") },
        ["parameter"] = OpeningPropertyParameters(),
        ["previous_value"] = OpeningPropertyValue(),
        ["value"] = OpeningPropertyValue(),
        ["expected_spds_token"] = Token()
    });

    private static JsonArray CatalogKeys(IEnumerable<string> names) =>
        new(names.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray());

    private static JsonObject CatalogParameter() => new()
    {
        ["enum"] = CatalogKeys(SpdsOpeningCatalog.TextFields.Concat(SpdsOpeningCatalog.NumberFields).Concat(SpdsOpeningCatalog.BooleanFields))
    };

    private static JsonObject CatalogValue() => new() { ["type"] = new JsonArray("string", "boolean", "number") };

    internal static JsonObject OpeningCatalogOperation()
    {
        var handles = Array(new JsonObject { ["type"] = "string", ["pattern"] = "^[0-9A-Fa-f]{1,16}$" });
        handles["minItems"] = 1;
        handles["maxItems"] = 1;
        var operation = Object(new JsonObject
        {
            ["operation"] = new JsonObject { ["const"] = SpdsOpeningCatalog.Operation },
            ["handles"] = handles,
            ["expected_catalog_token"] = Token(),
            ["parameter"] = CatalogParameter(),
            ["expected_value"] = CatalogValue(),
            ["value"] = CatalogValue()
        });
        operation["description"] = "Edit one observed native SPDS door or window catalog field in Model Space. Use catalog.fields and catalog.expected_catalog_token from inspect_objects with sections:[\"spds\"]. Edit only a field marked editable. For floor and template, use a listed choice. opening_angle is a native degrees string. Widths, quarter dimensions and elevations are millimeters. Editing either leaf width recalculates the other while preserving total opening width. Changing a detached opening's template can reset profile dimensions and change available fields. Preview with validate_only.";
        operation["allOf"] = new JsonArray(
            ParameterValueRule(CatalogKeys(SpdsOpeningCatalog.TextFields),
                new JsonObject { ["type"] = "string", ["maxLength"] = SpdsOpeningCatalog.MaximumTextLength }),
            ParameterValueRule(CatalogKeys(SpdsOpeningCatalog.NumberFields),
                new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = SpdsDimensions.Maximum }),
            ParameterValueRule(CatalogKeys(SpdsOpeningCatalog.BooleanFields), new JsonObject { ["type"] = "boolean" }));
        return operation;
    }

    internal static JsonObject OpeningCatalogChange(JsonObject reference) => Object(new JsonObject
    {
        ["ref"] = reference.DeepClone(),
        ["kind"] = new JsonObject { ["enum"] = new JsonArray("door", "window") },
        ["parameter"] = CatalogParameter(),
        ["previous_value"] = CatalogValue(),
        ["value"] = CatalogValue(),
        ["expected_catalog_token"] = Token(),
        ["changed_parameters"] = Array(Text())
    });

    private static JsonObject OpeningCatalogInventory() => Object(new JsonObject
    {
        ["expected_catalog_token"] = Token(),
        ["unavailable_fields"] = Array(Text()),
        ["fields"] = Array(Object(new JsonObject
        {
            ["parameter"] = Text(),
            ["native_key"] = Text(),
            ["label"] = Text(),
            ["value_type"] = new JsonObject { ["enum"] = new JsonArray("string", "number", "boolean") },
            ["value"] = CatalogValue(),
            ["editable"] = new JsonObject { ["type"] = "boolean" },
            ["blocked_reason"] = Nullable(Text()),
            ["choices"] = Array(Text())
        }))
    });

    internal static JsonObject OpeningInventory(JsonObject reference) => Object(new JsonObject
    {
        ["kind"] = new JsonObject { ["enum"] = new JsonArray("door", "window") },
        ["ref"] = reference.DeepClone(),
        ["height"] = Number(),
        ["sill_height"] = Number(),
        ["length"] = Number(),
        ["width"] = Number(),
        ["origin"] = Array(Number()),
        ["insertion"] = Array(Number()),
        ["wall_handle"] = Nullable(Text()),
        ["wall_height"] = Nullable(Number()),
        ["angle"] = Number(),
        ["scale"] = Array(Number()),
        ["mirror"] = new JsonObject { ["type"] = "boolean" },
        ["mirror_x"] = new JsonObject { ["type"] = "boolean" },
        ["mirror_y"] = new JsonObject { ["type"] = "boolean" },
        ["representation"] = Text(),
        ["panel_position"] = Nullable(Number()),
        ["station_from_wall_start"] = Nullable(Number()),
        ["catalog"] = Nullable(OpeningCatalogInventory()),
        ["catalog_unavailable_reason"] = Nullable(Text()),
        ["bounds_wcs"] = BoundsWcs(),
        ["wall_link"] = new JsonObject { ["enum"] = new JsonArray("verified", "unverified", "detached") },
        ["template_id"] = Nullable(Text()),
        ["editable_parameters"] = Array(
            new JsonObject { ["anyOf"] = new JsonArray(OpeningParameters(), OpeningPropertyParameters()) }),
        ["blocked_parameters"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = Text() },
        ["expected_spds_token"] = Token()
    });

    private static JsonObject FormatParameter() => new()
    {
        ["enum"] = new JsonArray("sheet", "sheet_count", "centring_marks",
        "horizontal", "zones", "additional_fields", "dimension_scale", "first_zone", "size")
    };

    private static JsonObject FormatSize() => new() { ["enum"] = new JsonArray("A0", "A1", "A2", "A3", "A4") };

    private static JsonObject FormatValue() => new()
    {
        ["anyOf"] = new JsonArray(new JsonObject { ["type"] = "boolean" },
            new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = int.MaxValue }, FormatSize())
    };

    internal static JsonObject FormatOperation()
    {
        var handles = Array(new JsonObject { ["type"] = "string", ["pattern"] = "^[0-9A-Fa-f]{1,16}$" });
        handles["minItems"] = 1;
        handles["maxItems"] = 1;
        var operation = Object(new JsonObject
        {
            ["operation"] = new JsonObject { ["const"] = SpdsFormat.Operation },
            ["handles"] = handles,
            ["expected_format_token"] = Token(),
            ["parameter"] = FormatParameter(),
            ["expected_value"] = FormatValue(),
            ["value"] = FormatValue()
        });
        operation["description"] = "Edit one native SPDS format property in Model or on the active ordinary Paper sheet. Sheet numbers require manual numbering. Size and orientation apply to standard A0–A4 formats, with the original placement retained. first_zone also updates the derived last zone. Use the current token and the current value from inspect_objects, and preview with validate_only.";
        operation["allOf"] = new JsonArray(
            ParameterValueRule(new JsonArray("sheet", "sheet_count"), Index()),
            ParameterValueRule(new JsonArray("first_zone"), new JsonObject { ["type"] = "integer", ["minimum"] = 1 }),
            ParameterValueRule(new JsonArray("centring_marks", "horizontal", "zones", "additional_fields"), new JsonObject { ["type"] = "boolean" }),
            ParameterValueRule(new JsonArray("dimension_scale"), new JsonObject { ["type"] = "number", ["exclusiveMinimum"] = 0, ["maximum"] = SpdsDimensions.Maximum }),
            ParameterValueRule(new JsonArray("size"), FormatSize()));
        return operation;
    }

    internal static JsonObject FormatInventory(JsonObject reference) => Object(new JsonObject
    {
        ["kind"] = new JsonObject { ["const"] = "format" },
        ["ref"] = reference.DeepClone(),
        ["designation"] = Text(),
        ["centring_marks"] = new JsonObject { ["type"] = "boolean" },
        ["size"] = Text(),
        ["format_type"] = Text(),
        ["width"] = Index(),
        ["height"] = Index(),
        ["horizontal"] = new JsonObject { ["type"] = "boolean" },
        ["origin"] = Array(Number()),
        ["direction"] = Array(Number()),
        ["autonumber"] = new JsonObject { ["type"] = "boolean" },
        ["sheet"] = new JsonObject { ["type"] = "integer" },
        ["sheet_count"] = new JsonObject { ["type"] = "integer" },
        ["sheet_text"] = Nullable(Text()),
        ["sheet_count_text"] = Nullable(Text()),
        ["dimension_scale"] = Number(),
        ["template"] = Number(),
        ["zones"] = new JsonObject { ["type"] = "boolean" },
        ["first_zone"] = new JsonObject { ["type"] = "integer" },
        ["last_zone"] = new JsonObject { ["type"] = "integer" },
        ["additional_fields"] = new JsonObject { ["type"] = "boolean" },
        ["text_style"] = Nullable(Text()),
        ["print_area"] = new JsonObject { ["type"] = "integer" },
        ["editable_parameters"] = Array(FormatParameter()),
        ["expected_format_token"] = Token()
    });

    internal static JsonObject FormatChange(JsonObject reference) => Object(new JsonObject
    {
        ["ref"] = reference.DeepClone(),
        ["parameter"] = FormatParameter(),
        ["previous_value"] = FormatValue(),
        ["value"] = FormatValue(),
        ["expected_format_token"] = Token()
    });

    internal static JsonObject RoomInventory(JsonObject reference) => Object(new JsonObject
    {
        ["kind"] = new JsonObject { ["const"] = "room" },
        ["ref"] = reference.DeepClone(),
        ["number"] = Text(),
        ["description"] = Text(),
        ["floor"] = Text(),
        ["group"] = Text(),
        ["category"] = Text(),
        ["apartment"] = Text(),
        ["label_flooring"] = Text(),
        ["finished_area"] = Number(),
        ["draw_boundary"] = new JsonObject { ["type"] = "boolean" },
        ["display_hatch"] = new JsonObject { ["type"] = "boolean" },
        ["standard_markers_count"] = Index(),
        ["bounds_wcs"] = BoundsWcs(),
        ["expected_spds_token"] = Token()
    });

    internal static JsonObject SectionMarkInventory(JsonObject reference) => Object(new JsonObject
    {
        ["kind"] = new JsonObject { ["const"] = "section_mark" },
        ["ref"] = reference.DeepClone(),
        ["points"] = Array(Array(Number())),
        ["direction"] = new JsonObject { ["type"] = "integer" },
        ["length"] = Number(),
        ["is_section"] = new JsonObject { ["type"] = "boolean" },
        ["is_draw_section_line"] = new JsonObject { ["type"] = "boolean" },
        ["is_sheet_on_start"] = new JsonObject { ["type"] = "boolean" },
        ["text_size"] = Number(),
        ["small_text_size"] = Number(),
        ["text_style"] = Text(),
        ["bounds_wcs"] = BoundsWcs(),
        ["expected_spds_token"] = Token()
    });

    internal static JsonObject MultilayerNoteInventory() => Object(new JsonObject
    {
        ["kind"] = new JsonObject { ["const"] = "multilayer_note" },
        ["start"] = Array(Number()),
        ["end"] = Array(Number()),
        ["angle"] = Number(),
        ["text_size"] = Number(),
        ["text_style"] = Text(),
        ["arrow"] = Text(),
        ["is_vertical_line"] = new JsonObject { ["type"] = "boolean" },
        ["is_on_up_corner"] = new JsonObject { ["type"] = "boolean" },
        ["units"] = Array(Object(new JsonObject
        {
            ["text"] = Text(),
            ["horizontal_alignment"] = Text()
        }))
    });
}
