using System.Text.Json.Nodes;
using NanoCAD.Contracts;

namespace NanoCAD.McpServer;

internal static class SolidSectionSchema
{
    internal static JsonObject Input(bool intervals)
    {
        var result = JsonNode.Parse("""
            {"type":"object","additionalProperties":false,"required":["bridge_instance_id","document_id","expected_revision","mode","handles","workplane"],
             "properties":{"bridge_instance_id":{"type":"string","format":"uuid"},"document_id":{"type":"string","format":"uuid"},
               "expected_revision":{"type":"string","pattern":"^[0-9]{1,20}$"},"handles":{"type":"array","minItems":1,"maxItems":1,"items":{"type":"string","pattern":"^[0-9A-Fa-f]{1,16}$"}}}}
            """)!.AsObject();
        var props = result["properties"]!;
        props["mode"] = new JsonObject { ["const"] = intervals ? SolidSectionAnalysis.Intervals : SolidSectionAnalysis.Section };
        props["workplane"] = WorkplaneSchema.Input();
        var pair = JsonNode.Parse("""{"type":"array","minItems":2,"maxItems":2,"items":{"type":"array","minItems":2,"maxItems":2,"items":{"type":"number"}}}""")!;
        pair["description"] = intervals ? "Ordered finite segment endpoints in local coordinates of the section workplane, in drawing units."
            : "Optional local XY minimum and maximum corners. The returned section is the actual planar area clipped to this rectangle; its boundary can include window edges.";
        if (intervals)
        {
            pair["uniqueItems"] = true;
            props["segment"] = pair;
            props["segments"] = new JsonObject { ["type"] = "array", ["minItems"] = 1, ["items"] = pair.DeepClone() };
            result["oneOf"] = JsonNode.Parse("""[{"required":["segment"]},{"required":["segments"]}]""");
        }
        else props["window"] = pair;
        return result;
    }

    internal static JsonObject Output(bool intervals)
    {
        var result = JsonNode.Parse("""
            {"type":"object","additionalProperties":false,"required":["mode","body","units","solver","workplane","status","area","perimeter","faces","window","measurement"],
              "properties":{"body":{"$ref":"#/$defs/ref"},"units":{"type":"object"},"solver":{"type":"string"},"workplane":{"type":"object"},
              "status":{"type":"string"},"area":{"type":["number","null"]},"perimeter":{"type":["number","null"]},"faces":{"type":["array","null"],"items":{"type":"object"}},
              "window":{"type":["array","null"]},"measurement":{"type":["object","null"]}}}
            """)!.AsObject();
        result["properties"]!["mode"] = new JsonObject { ["const"] = intervals ? SolidSectionAnalysis.Intervals : SolidSectionAnalysis.Section };
        if (intervals)
            result["properties"]!["measurement"] = JsonNode.Parse("""
                {"oneOf":[{"$ref":"#/$defs/section_probe"},{"type":"object","required":["segments"],"properties":{
                 "segments":{"type":"array","minItems":1,"items":{"$ref":"#/$defs/section_probe"}}}}]}
                """);
        return result;
    }

    internal static void AddMeasurementDefinitions(JsonObject definitions)
    {
        definitions["section_station"] = JsonNode.Parse("""
            {"type":"object","required":["distance","local","wcs"],"properties":{"distance":{"type":"number"},
             "local":{"type":"array","minItems":2,"maxItems":2,"items":{"type":"number"}},
             "wcs":{"type":"array","minItems":3,"maxItems":3,"items":{"type":"number"}}}}
            """);
        definitions["section_probe"] = JsonNode.Parse("""
            {"type":"object","required":["status","intervals"],"properties":{
             "status":{"enum":["complete","partial","unsupported_boundary","unavailable"]},
             "segment":{"type":"array","minItems":2,"maxItems":2,"items":{"$ref":"#/$defs/section_station"}},
             "length":{"type":"number"},"point_tolerance":{"type":"number"},"unavailable_reason":{"type":"string"},
             "local_endpoints":{"type":"array","minItems":2,"maxItems":2,"items":{"type":"array","minItems":2,"maxItems":2,"items":{"type":"number"}}},
             "boundary_contacts":{"type":"array","items":{"$ref":"#/$defs/section_station","properties":{
              "kind":{"enum":["endpoint","touch","crossing","boundary_span","undetermined"]}}}},
             "intervals":{"type":["array","null"],"items":{"type":"object","required":["classification","start","end","length"],
              "properties":{"classification":{"enum":["material","void","boundary","undetermined"]},"length":{"type":"number"},
                            "start":{"$ref":"#/$defs/section_station"},"end":{"$ref":"#/$defs/section_station"}}}}}}
            """);
    }
}
