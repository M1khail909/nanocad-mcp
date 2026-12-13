using System.Text.Json;
using System.Text.Json.Nodes;
using NanoCADBridge;

internal static class ModelExtentGuardTests
{
    internal static async Task Run(Func<string, Func<Task>, Task> test)
    {
        static void Require(bool ok) { if (!ok) throw new Exception("Wrong extrusion or pattern retention decision."); }
        await test("Only ordinary local literal depths without other consumers can retire", () =>
        {
            Require(ModelExtentGuard.OrdinaryDistance("dist4", null));
            foreach (var name in new[] { "", "dist", "dist0", "dist08", "dist4a", "SeatDepth", "dist-2", "dist\u0664" })
                Require(!ModelExtentGuard.OrdinaryDistance(name, ""));
            Require(!ModelExtentGuard.OrdinaryDistance("dist4", "Gage reference"));
            Require(ModelExtentGuard.Literal("8", 8, 8));
            foreach (var expression in new[] { "8+0", "Height", "NaN", "Infinity", "7" })
                Require(!ModelExtentGuard.Literal(expression, 8, 8));
            Require(!ModelExtentGuard.Literal("8", 8, 7));
            Require(ModelExtentGuard.Independent(0, 0, true));
            foreach (var count in new int?[] { 1, null })
                Require(!ModelExtentGuard.Independent(count, 0, true) && !ModelExtentGuard.Independent(0, count, true));
            Require(!ModelExtentGuard.Independent(0, 0, null) && !ModelExtentGuard.Independent(0, 0, false));
            return Task.CompletedTask;
        });
        await test("Only matching derived reach on an undriven through cut may vary", () =>
        {
            static JsonObject Sample() => JsonNode.Parse("""{"kind":"extrusion","part_operation":"Cut","extent":"All","distance_variable_id":null,"distance":123,"terminal":{"extent":"All","distance":123},"profile_id":"p"}""")!.AsObject();
            var good = Sample();
            ModelExtentGuard.NormalizeThroughReach(good);
            Require(!good.ContainsKey("distance") && !good["terminal"]!.AsObject().ContainsKey("distance") && good["profile_id"]!.GetValue<string>() == "p");
            foreach (var change in new Action<JsonObject>[] {
                p => p["extent"]="Dist", p => p["part_operation"]="Join", p => p["distance_variable_id"]="d",
                p => p.Remove("distance_variable_id"), p => p["terminal"]!["distance"]=124, p => p["terminal"]!["extent"]="Dist" })
            {
                var p = Sample(); change(p);
                ModelExtentGuard.NormalizeThroughReach(p);
                Require(p.ContainsKey("distance") && p["terminal"]!.AsObject().ContainsKey("distance"));
            }
            return Task.CompletedTask;
        });
        await test("Pattern insertion preserves the order of retained native IDs and all source bindings", () =>
        {
            static JsonObject Snapshot(bool after)
            {
                object Node(string id, string? previous, object parameters) => new
                {
                    mc_id = id,
                    native_order_before_id = previous,
                    host_solid_id = "part",
                    status = "Ok",
                    suppressed = false,
                    parameters
                };
                string anchor = after ? "sketch" : "cut";
                return JsonSerializer.SerializeToNode(new
                {
                    owner = "drawing",
                    body = "part",
                    variables = new[] { new { mc_id = "d", expression = "8" } },
                    nodes = new[] {Node("sketch", after ? "cut" : null, new {kind="sketch"}),
                        Node("profile",null,new { kind="profile", parent_sketch_id="sketch",profile_editing=new {profile_token=after?"b":"a"} }),
                        Node("seed",anchor,new { kind="extrusion", native_order_before_id=anchor, profile_id="profile", extent="All" })}
                })!.AsObject();
            }
            static JsonElement Seeds(JsonObject state) => JsonSerializer.SerializeToElement(new[] { state["nodes"]![2] });
            static bool Proof(JsonObject after, string[] order, string seed = "seed")
            {
                var before = Snapshot(false);
                return ModelPatternSeedOrder.Prove(JsonSerializer.SerializeToElement(before), JsonSerializer.SerializeToElement(after),
                    Seeds(before), Seeds(after), [seed], ["cut", "sketch", "profile", "seed"], order, JsonElement.DeepEquals);
            }
            string[] current = ["cut", "sketch", "profile", "seed", "array"];
            Require(Proof(Snapshot(true), current));
            Require(!Proof(Snapshot(true), ["sketch", "cut", "profile", "seed", "array"]));
            Require(!Proof(Snapshot(true), current, "cut"));
            foreach (var change in new Action<JsonObject>[] {
                p=>p["nodes"]![0]!["native_order_before_id"]="seed", p=>p["nodes"]![0]!["host_solid_id"]="other",
                p=>p["nodes"]![1]!["parameters"]!["parent_sketch_id"]="other", p=>p["nodes"]![1]!["suppressed"]=true,
                p=>p["nodes"]![2]!["parameters"]!["extent"]="Dist",p=>p["nodes"]![2]!["parameters"]!["native_order_before_id"]="cut",
                p=>p["nodes"]![2]!["dependencies"]=new JsonArray("changed"),p=>p["variables"]![0]!["expression"]="9" })
            {
                var after = Snapshot(true); change(after);
                Require(!Proof(after, current));
            }
            return Task.CompletedTask;
        });
    }
}
