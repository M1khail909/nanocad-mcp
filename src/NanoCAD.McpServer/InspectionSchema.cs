using System.Text.Json.Nodes;
using NanoCAD.Contracts;
using static NanoCAD.McpServer.BasicModelingSchema;

namespace NanoCAD.McpServer;

internal static partial class InspectionSchema
{
    private static JsonObject Text() => new() { ["type"] = "string" };
    private static JsonObject Index() => new() { ["type"] = "integer", ["minimum"] = 0 };
    private static JsonObject Constant(string value) => new() { ["const"] = value };
    private static JsonObject Choice(params string[] options) => new()
    {
        ["type"] = "string",
        ["enum"] = new JsonArray(options.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray())
    };
    private static JsonObject Maybe(JsonObject value) => new()
    {
        ["anyOf"] = new JsonArray(value, new JsonObject { ["type"] = "null" })
    };
    private static JsonObject Positive() => new() { ["type"] = "number", ["exclusiveMinimum"] = 0 };
    private static JsonObject Rows(JsonObject item, int minimum = 0) => new()
    {
        ["type"] = "array",
        ["minItems"] = minimum,
        ["items"] = item
    };
    private static JsonObject Ref() => new() { ["$ref"] = "#/$defs/ref" };
    private static JsonObject Envelope(string mode) => new()
    {
        ["bridge_instance_id"] = new JsonObject { ["type"] = "string", ["format"] = "uuid" },
        ["document_id"] = new JsonObject { ["type"] = "string", ["format"] = "uuid" },
        ["expected_revision"] = new JsonObject { ["type"] = "string", ["pattern"] = "^[0-9]{1,20}$" },
        ["handles"] = new JsonObject { ["type"] = "array", ["minItems"] = 1, ["maxItems"] = 1, ["items"] = Handle() },
        ["mode"] = Constant(mode)
    };

    internal static JsonObject Wall()
    {
        var fields = Envelope(InspectionPlan.Wall);
        var xy = new JsonObject { ["type"] = "array", ["minItems"] = 2, ["maxItems"] = 2, ["items"] = Num() };
        var segment = new JsonObject
        {
            ["type"] = "array",
            ["minItems"] = 2,
            ["maxItems"] = 2,
            ["uniqueItems"] = true,
            ["items"] = xy
        };
        fields["sections"] = Rows(Obj(new JsonObject
        {
            ["workplane"] = WorkplaneSchema.Input(),
            ["segments"] = Rows(segment, 1)
        }), 1);
        var result = Obj(fields);
        fields["minimum_material"] = Positive();
        result["description"] = "Measure the shortest bounded material chord across supplied sections of one Model Space Solid3d. Each segment is a pair of distinct local XY points in drawing units. Extend probes into void on both sides and aim normal to the wall. Section and segment indices start at zero. Optional minimum_material comes from the part requirement. Missing, clipped or unresolved probes prevent a complete pass. This is a sampled result.";
        return result;
    }

    internal static JsonObject Passage()
    {
        var fields = Envelope(InspectionPlan.Passage);
        fields["path_handle"] = Handle();
        fields["distances"] = List(new JsonObject { ["type"] = "number", ["minimum"] = 0 }, 2);
        var result = Obj(fields);
        fields["radial_direction"] = Point();
        fields["angles_degrees"] = List(new JsonObject { ["type"] = "number", ["minimum"] = 0, ["exclusiveMaximum"] = 180 }, 1);
        fields["minimum_radius"] = Positive();
        fields["max_station_spacing"] = Positive();
        result["description"] = "Inspect one solid along a separate Model Space Line, Arc, Circle, Ellipse, Spline or Helix. Supply increasing distances from the path start in drawing units. Optional max_station_spacing subdivides each gap evenly while retaining all requested stations. Each normal section measures the void containing the path point. Zero degrees projects radial_direction onto that plane, or uses the least aligned WCS axis. Diameters default to 0 and 90 degrees about the tangent. Optional minimum_radius compares nearest material. An open ray reaches beyond the body bounds. Connectivity between stations remains unverified.";
        return result;
    }

    internal static JsonObject Helix()
    {
        var fields = Envelope(InspectionPlan.Helix);
        foreach (var name in new[] { "axis_origin", "axis_direction", "radial_direction" }) fields[name] = Point();
        foreach (var name in new[] { "radius", "pitch", "turns" }) fields[name] = Positive();
        fields["right_handed"] = Flag();
        var result = Obj(fields);
        fields["radius_tolerance"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 };
        result["description"] = "Compare one retained open Spline or Helix to a cylindrical helix. Use the WCS axis origin at the nominal start plane, perpendicular nonzero axis and start radial directions, and radius and axial pitch in drawing units. Positive rotation about the axis is right-handed. Native rational spans yield radial extrema and axial lead error witnesses. The initial angle uses the principal branch. Optional radius_tolerance checks radial deviation only.";
        return result;
    }

    private static JsonObject Result(string mode, string solver) => new()
    {
        ["mode"] = Constant(mode),
        ["coordinate_system"] = Constant("WCS"),
        ["solver"] = Constant(solver),
        ["units"] = Obj(new JsonObject { ["name"] = Text(), ["value"] = new JsonObject { ["type"] = "integer" } }),
        ["result_scope"] = Text()
    };
    private static JsonObject Threshold() => Choice("not_requested", "undetermined", "below_minimum", "meets_sampled_minimum");

    internal static void Outputs(JsonArray modes)
    {
        JsonObject Chord() => Obj(new JsonObject
        {
            ["thickness"] = Num(),
            ["start_wcs"] = Point(),
            ["end_wcs"] = Point()
        });
        var wall = Result(InspectionPlan.Wall, "native_section_material_chords");
        wall["body"] = Ref();
        wall["point_tolerance"] = Num();
        wall["minimum_material"] = Maybe(Num());
        wall["minimum"] = Maybe(Chord());
        wall["section_index"] = Maybe(Index());
        wall["segment_index"] = Maybe(Index());
        wall["all_probes_measured"] = Flag();
        wall["threshold_status"] = Threshold();
        wall["probes"] = Rows(Obj(new JsonObject
        {
            ["section_index"] = Index(),
            ["segment_index"] = Index(),
            ["measured_walls"] = Index(),
            ["status"] = Choice("measured", "partial", "no_material", "unavailable"),
            ["minimum"] = Maybe(Chord()),
            ["reason"] = Maybe(Text())
        }), 1);
        modes.Add(Obj(wall));
        modes.Add(ScanResult());

        var passage = Result(InspectionPlan.Passage, "native_path_normal_sections");
        passage["body"] = Ref();
        passage["path"] = Ref();
        passage["path_length"] = Num();
        passage["point_tolerance"] = Num();
        passage["minimum_radius"] = Maybe(Num());
        passage["minimum_at_distance"] = Maybe(Num());
        passage["required_radius"] = Maybe(Num());
        passage["threshold_status"] = Threshold();
        passage["all_sections_enclosed"] = Flag();
        var diameter = Obj(new JsonObject
        {
            ["direction"] = Point(),
            ["angle_degrees"] = Num(),
            ["status"] = Choice("blocked", "open_side", "enclosed", "unavailable"),
            ["width"] = Maybe(Num()),
            ["negative_radius"] = Maybe(Num()),
            ["positive_radius"] = Maybe(Num()),
            ["negative_wcs"] = Maybe(Point()),
            ["positive_wcs"] = Maybe(Point()),
            ["reason"] = Maybe(Text())
        });
        passage["stations"] = Rows(Obj(new JsonObject
        {
            ["distance"] = Num(),
            ["status"] = Choice("enclosed", "blocked", "open_side", "outside", "out_of_range", "unavailable"),
            ["center_wcs"] = Maybe(Point()),
            ["tangent"] = Maybe(Point()),
            ["minimum_radius"] = Maybe(Num()),
            ["diameters"] = Rows(diameter),
            ["reason"] = Maybe(Text())
        }), 2);
        modes.Add(Obj(passage));

        var helix = Result(InspectionPlan.Helix, "native_nurbs_span_extrema");
        helix["source"] = Ref();
        helix["runtime_type"] = Text();
        var measured = new JsonObject
        {
            ["span_count"] = Index(),
            ["nominal_radius"] = Num(),
            ["nominal_pitch"] = Num(),
            ["nominal_turns"] = Num(),
            ["nominal_right_handed"] = Flag(),
            ["radius_tolerance"] = Maybe(Num()),
            ["radius_status"] = Choice("not_requested", "outside_tolerance", "within_tolerance"),
            ["maximum_radial_deviation"] = Num(),
            ["signed_turns"] = Num(),
            ["turn_error"] = Num(),
            ["mean_pitch"] = Maybe(Num()),
            ["handedness"] = Choice("right", "left", "undetermined")
        };
        foreach (string name in new[] { "start", "end", "minimum", "maximum", "worst_lead" })
            measured[name] = Obj(new JsonObject
            {
                ["parameter"] = Num(),
                ["point_wcs"] = Point(),
                ["radius"] = Num(),
                ["radial_deviation"] = Num(),
                ["axial_position"] = Num(),
                ["signed_turns"] = Num(),
                ["lead_error"] = Num()
            });
        helix["measurement"] = Obj(measured);
        modes.Add(Obj(helix));
    }
}
