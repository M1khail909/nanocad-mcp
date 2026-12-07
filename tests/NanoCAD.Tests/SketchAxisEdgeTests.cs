using NanoCAD.Contracts;

internal static class SketchAxisEdgeTests
{
    internal static async Task Run(Func<string, Func<Task>, Task> test)
    {
        await test("axis edge offsets select the exact projected source and keep ordinary endpoint selectors", () =>
        {
            const string edge = "{515428EA-8236-4FBE-A922-33AE681F6E93}";
            var circle = new { key = "bore", kind = "circle", points = new double[][] { [3, 5, 0] }, radius = 1 };
            NativeSketchInitialization385 Parse(string reference, string kind, string role, string[]? references) =>
                NativeSketchValidation385.Parse(Wire.Element(new[] { circle }), Wire.Element(new[] { new
                {
                    kind, first = "bore", first_point = "center", second = reference, second_point = role, value = 3
                } }), null, "geometry", references);
            var spec = Parse(edge, "distance_x", "axis_edge", [edge]).Constraints.Single();
            if (spec.Second != edge || spec.SecondPoint != "axis_edge" || spec.Kind != "distance_x")
                throw new Exception("The typed source-edge intent must survive request parsing and fingerprinting.");
            if (Parse(edge, "distance_x", "end", [edge]).Constraints.Single().SecondPoint != "end")
                throw new Exception("Existing projected endpoint behavior changed.");
            void Reject(Action action)
            {
                try { action(); } catch (DomainException) { return; }
                throw new Exception("Invalid source role or axis direction was accepted.");
            }
            Reject(() => Parse(edge, "distance", "axis_edge", [edge]));
            Reject(() => Parse(edge, "distance_x", "axis_edge", []));
            SketchAxisEdgeOffset.CheckDirection("distance_x", 0, -18);
            SketchAxisEdgeOffset.CheckDirection("distance_y", 12, 0);
            Reject(() => SketchAxisEdgeOffset.CheckDirection("distance_x", 12, 0));
            Reject(() => SketchAxisEdgeOffset.CheckDirection("distance_y", 14, .4));
            Reject(() => SketchAxisEdgeOffset.CheckDirection("distance_x", 0, 0));
            return Task.CompletedTask;
        });
    }
}
