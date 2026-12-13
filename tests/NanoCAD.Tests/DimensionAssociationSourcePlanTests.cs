using System.Text.Json;
using NanoCAD.Contracts;
using NanoCADBridge;

internal static class DimensionAssociationSourcePlanTests
{
    private static object Source(string handle, params string[] reactors) => new
    {
        handle,
        geometry = new { start = new[] { 10, 20 }, end = new[] { 10, 80 } },
        metadata = new { root = new { reactors, owner = "22", xdata = new[] { "sample" } }, records = new[] { "41" } }
    };

    private static void Same(JsonElement actual, JsonElement expected)
    {
        if (actual.GetRawText() != expected.GetRawText())
            throw new Exception("Expected " + expected.GetRawText() + " but received " + actual.GetRawText());
    }

    internal static async Task Run(Func<string, Func<Task>, Task> test)
    {
        await test("dimension association batch detach drops only prior reactors on the exact shared source", () =>
        {
            var plan = new DimensionAssociationSourcePlan();
            // On detach, the original defining points remain available for postflight
            // observation. None of those points remains a requested source link.
            plan.Track(0, "detach_dimension_association", "71B", ["6A1", "6A8"], ["6A1", "6A8"]);
            plan.Track(1, "detach_dimension_association", "72B", ["6A1", "6A9"], ["6A1", "6A9"]);
            var second = Wire.Element(new[] { Source("6A1", "6BA", "71B", "A9"), Source("6A9", "789") });
            Same(plan.Expected(second, 0, "72B"), second);
            Same(plan.Expected(second, 1, "72B"), Wire.Element(new[] { Source("6A1", "6BA", "A9"), Source("6A9", "789") }));
            var other = Wire.Element(new[] { Source("6A1", "6BA", "71B", "72B", "A9"), Source("6A2", "71B") });
            Same(plan.Expected(other, 2, "7AA"), Wire.Element(new[] { Source("6A1", "6BA", "A9"), Source("6A2", "71B") }));
            Same(second, Wire.Element(new[] { Source("6A1", "6BA", "71B", "A9"), Source("6A9", "789") }));
            return Task.CompletedTask;
        });
        await test("dimension association batch detach preserves retarget changes and rejects stale or duplicate notification sets", () =>
        {
            var plan = new DimensionAssociationSourcePlan();
            plan.Track(0, "update_dimension_association", "A", ["1", "4"], ["2", "4"]);
            plan.Track(1, "detach_dimension_association", "B", ["2", "2"], ["2", "2"]);
            var sources = Wire.Element(new[] { Source("1", "A"), Source("2", "B", "C"), Source("4", "A") });
            Same(plan.Expected(sources, 1, "F"), Wire.Element(new[] { Source("1"), Source("2", "A", "B", "C"), Source("4", "A") }));
            Same(plan.Expected(sources, 2, "F"), Wire.Element(new[] { Source("1"), Source("2", "A", "C"), Source("4", "A") }));
            var self = Wire.Element(new[] { Source("1"), Source("2", "B", "C") });
            Same(plan.Expected(self, 1, "A"), self);
            foreach (var bad in new[] { Source("2", "B", "B"), Source("2"), Source("2", "A", "B") })
            {
                try { plan.Expected(Wire.Element(new[] { bad }), 2, "F"); }
                catch (DomainException e) when (e.Error.code == "DIMENSION_ASSOCIATION_CHANGED") { continue; }
                throw new Exception("A mismatch in the exact source reactor set must stop the edit.");
            }
            return Task.CompletedTask;
        });
    }
}
