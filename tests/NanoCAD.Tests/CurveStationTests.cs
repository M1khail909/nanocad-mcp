using System.Text.Json.Nodes;
using NanoCAD.Contracts;

internal static class CurveStationTests
{
    internal static Task Run(Func<string, Func<Task>, Task> test) => test("Curve stations preserve distance order, the explicit plane and one source", () =>
    {
        var id = Guid.NewGuid().ToString();
        var input = JsonNode.Parse("""
            {"handles":["ab"],"mode":"curve_stations","station_from":"end","distances":[4,0,4,-1],
             "workplane":{"origin":[2,3,4],"x_axis":[0,1,0],"y_axis":[0,0,1]}}
            """)!.AsObject();
        input["bridge_instance_id"] = id;
        input["document_id"] = id;
        input["expected_revision"] = "12";
        var args = GeometryAnalysisValidation.Parse(Wire.Element(input));
        if (args.Stations?.From != "end" || !args.Stations.Distances.SequenceEqual(new double[] { 4, 0, 4, -1 }) ||
            args.Workplane?.Origin != new Point3(2, 3, 4) || args.Read.Handles?.Single() != "AB")
            throw new Exception("Station request lost its source, distances, traversal or frame.");

        foreach (var change in new Action<JsonObject>[] {
            value => value.Remove("workplane"), value => value.Remove("station_from"),
            value => value["station_from"] = "nearest", value => value["distances"] = new JsonArray(),
            value => value["handles"] = new JsonArray("A", "B"), value => value["point"] = new JsonArray(0, 0, 0),
            value => value["distances"] = new JsonArray("12") })
        {
            var bad = input.DeepClone().AsObject();
            change(bad);
            try { GeometryAnalysisValidation.Parse(Wire.Element(bad)); }
            catch (DomainException e) when (e.Error.code == "INVALID_ARGUMENT") { continue; }
            throw new Exception("Accepted invalid station request: " + bad.ToJsonString());
        }
        var schema = AuditServerContractSupport.Input("analyze_geometry", CurveStations.Mode);
        var properties = schema.GetProperty("properties");
        if (properties.GetProperty("handles").GetProperty("maxItems").GetInt32() != 1 ||
            !schema.GetProperty("required").EnumerateArray().Select(item => item.GetString()).Contains("workplane"))
            throw new Exception("Published geometry guidance dropped the station source or workplane requirement.");
        return Task.CompletedTask;
    });
}
