using System.Text.Json;
using System.Text.Json.Nodes;

namespace NanoCAD.McpServer;

internal static class GeometryAnalysisSchema
{
    public static JsonElement Input()
    {
        var root = JsonNode.Parse("""
    {"type":"object","additionalProperties":false,
     "required":["bridge_instance_id","document_id","expected_revision","mode","handles"],
     "properties":{
       "bridge_instance_id":{"type":"string","format":"uuid"},
       "document_id":{"type":"string","format":"uuid"},
       "expected_revision":{"type":"string","pattern":"^[0-9]{1,20}$"},
       "mode":{"type":"string"},
       "handles":{"type":"array","minItems":1,"uniqueItems":true,"items":{"type":"string","pattern":"^[0-9A-Fa-f]{1,16}$"}},
       "point":{"type":"array","minItems":3,"maxItems":3,"items":{"type":"number","minimum":-1e12,"maximum":1e12}}
     },
     "allOf":[{"if":{"properties":{"mode":{"enum":["intersections","distance","relations"]}}},"then":{"properties":{"handles":{"minItems":2,"maxItems":2}},"not":{"required":["point"]}}},{"if":{"properties":{"mode":{"const":"containment"}}},"then":{"required":["point"],"properties":{"handles":{"minItems":1,"maxItems":1}}}},{"if":{"required":["workplane"]},"then":{"properties":{"mode":{"enum":["relations","containment"]}}},"else":{"if":{"properties":{"mode":{"const":"containment"}}},"then":{"properties":{"point":{"prefixItems":[{},{},{"const":0}]}}}}}]
    }
    """)!.AsObject();
        var frame = WorkplaneSchema.Input(); frame["description"] = "Optional plane for relations/containment on native Line/Circle/Arc/Polyline. Origin uses drawing units; axes are perpendicular unit WCS vectors. Input point and all output witness points remain WCS triples. No projection or UCS change. Omit for existing WCSXY/Z0 behavior.";
        root["properties"]!["workplane"] = frame;
        root["properties"]!["mode"]!["enum"] = new JsonArray(NanoCAD.Contracts.GeometryAnalysisValidation.CurveModes.Select(m => (JsonNode?)JsonValue.Create(m)).ToArray());
        var contours = (JsonObject)root.DeepClone();
        contours.Remove("allOf");
        contours["properties"]!.AsObject().Remove("point");
        contours["properties"]!["mode"] = new JsonObject { ["const"] = NanoCAD.Contracts.SelectedContours.Mode };
        contours["properties"]!["workplane"] = WorkplaneSchema.Input();
        var guideContacts = (JsonObject)contours.DeepClone();
        guideContacts["properties"]!.AsObject().Remove("workplane");
        guideContacts["properties"]!["mode"] = new JsonObject { ["const"] = NanoCAD.Contracts.LoftGuideContacts.Mode };
        guideContacts["properties"]!["guide_handle"] = BasicModelingSchema.Handle();
        guideContacts["properties"]!["guide_handles"] = new JsonObject { ["type"] = "array", ["minItems"] = 1, ["uniqueItems"] = true, ["items"] = BasicModelingSchema.Handle() };
        guideContacts["oneOf"] = JsonNode.Parse("""[{"required":["guide_handle"]},{"required":["guide_handles"]}]""");
        guideContacts["description"] = "Inspect point contacts in WCS between one finite spatial guide and each selected closed curve or Region boundary, in handles order. Supply guide_handle for one guide or guide_handles to compare the proposed direct Loft guides at the same revision. With one point reported per guide and section, loft_sources returns the corresponding create fields. An empty point list leaves coincident spans unresolved. The solid kernel decides whether the loft can be built.";
        SolidGeometryAnalysisSchema.Extend(root);
        var stations = (JsonObject)contours.DeepClone();
        stations["properties"]!["mode"] = new JsonObject { ["const"] = NanoCAD.Contracts.CurveStations.Mode };
        stations["properties"]!["workplane"]!["description"] = "Required plane containing the curve centerline. The origin uses drawing units and the two perpendicular unit axes are in WCS. Station points and tangents are returned in WCS.";
        stations["properties"]!["handles"]!["maxItems"] = 1;
        stations["properties"]!["station_from"] = new JsonObject { ["enum"] = new JsonArray("start", "end") };
        stations["properties"]!["distances"] = JsonNode.Parse("""{"type":"array","minItems":1,"items":{"type":"number"}}""");
        foreach (var name in new[] { "station_from", "distances", "workplane" }) stations["required"]!.AsArray().Add(name);
        stations["description"] = "Locate distances along one open Line, Arc or lightweight Polyline centerline in an explicit plane. Distances are in drawing units from the chosen end. Results follow input order. Points and unit tangents use WCS; traversal from end reverses tangent directions. A corner has separate incoming and outgoing directions. Distances outside [0,length] have no witness. These positions do not create DWG associations.";
        contours["properties"]!["consumer"] = new JsonObject { ["const"] = "hatch" };
        var difference = (JsonObject)guideContacts.DeepClone();
        difference.Remove("oneOf");
        var fields = difference["properties"]!.AsObject();
        fields.Remove("guide_handle");
        fields.Remove("guide_handles");
        fields["mode"] = new JsonObject { ["const"] = NanoCAD.Contracts.GeometryReview.Difference };
        fields["handles"]!["minItems"] = 2;
        fields["handles"]!["maxItems"] = 2;
        fields["workplane"] = WorkplaneSchema.Input();
        difference["description"] = "Compare two current Model solid handles in the same WCS, reference first. Report material removed and added on independent transient copies. Supply workplane for sections through each difference. Use include_components to locate separate changed regions by WCS bounds and volume.";
        var continuity = (JsonObject)difference.DeepClone();
        fields["include_components"] = new JsonObject { ["type"] = "boolean" };
        fields = continuity["properties"]!.AsObject();
        fields.Remove("workplane");
        fields["handles"]!["minItems"] = 1;
        fields["handles"]!.AsObject().Remove("maxItems");
        fields["mode"] = new JsonObject { ["const"] = NanoCAD.Contracts.GeometryReview.Continuity };
        fields["closed"] = new JsonObject { ["type"] = "boolean" };
        fields["reverse_handles"] = fields["handles"]!.DeepClone();
        fields["reverse_handles"]!["minItems"] = 0;
        fields["gap_tolerance"] = new JsonObject { ["type"] = "number", ["minimum"] = 0 };
        fields["curvature_tolerance"] = fields["gap_tolerance"]!.DeepClone();
        fields["angle_tolerance_degrees"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["exclusiveMaximum"] = 180 };
        fields["expectations"] = JsonNode.Parse("""
        {"type":"array","minItems":1,"items":{"type":"object","additionalProperties":false,"required":["joint_index","expected"],"properties":{"joint_index":{"type":"integer","minimum":0},"expected":{"enum":["G0","G1","G2","corner"]}}}}
        """);
        continuity["allOf"] = JsonNode.Parse("""
        [{"if":{"required":["expectations"],"properties":{"expectations":{"contains":{"properties":{"expected":{"const":"G2"}}}}}},"then":{"required":["curvature_tolerance"]}}]
        """);
        continuity["description"] = "Read WCS endpoint gaps, oriented tangent angles and curvature vectors for ordered lines, arcs, ellipses, splines and lightweight polylines. Reverse selected handles for traversal only. Each polyline segment is a span. Joint 0 follows the first span. closed adds the seam and is automatic on a closed entity. Optional expectations use G0, G1, G2 or intentional corner. Defaults use kernel point and vector tolerances. G2 needs curvature_tolerance in inverse drawing units.";
        var hygiene = (JsonObject)contours.DeepClone();
        hygiene["properties"]!.AsObject().Remove("workplane");
        hygiene["properties"]!.AsObject().Remove("consumer");
        hygiene["properties"]!["mode"] = new JsonObject { ["const"] = NanoCAD.Contracts.DraftingHygiene.Mode };
        hygiene["properties"]!["tolerance"] = new JsonObject { ["type"] = "number", ["minimum"] = 1e-9, ["maximum"] = 1000.0 };
        hygiene["properties"]!["ignore_same_entity"] = new JsonObject { ["type"] = "boolean" };
        hygiene["description"] = "Audit selected Model Space Line and lightweight Polyline segments for zero-length/degenerate geometry, exact duplicates and collinear overlapping spans across layers. Returns witness coordinates and entity handles without modifying the drawing.";
        return JsonSerializer.SerializeToElement(new JsonObject
        {
            ["type"] = "object",
            ["oneOf"] = new JsonArray(root, BoundaryTraceSchema408.Input(), SolidMeasurementSchema409.Input(),
            SolidSectionSchema.Input(false), SolidSectionSchema.Input(true), contours, guideContacts, stations, continuity, difference,
            InspectionSchema.Wall(), InspectionSchema.Passage(), InspectionSchema.Helix(), InspectionSchema.Scan(), hygiene)
        });
    }
}
