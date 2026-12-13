using NanoCADBridge;

internal static class DrawingViewIndexTests
{
    internal static async Task Run(Func<string, Func<Task>, Task> test)
    {
        await test("view source check distinguishes either Boolean operand, no link and incomplete observation", () =>
        {
            ViewMembership Check(int[]? ids) => DrawingViewSources.Check(ids, 4, 8, id => id == 0, () => { });
            if (Check(null) != ViewMembership.Unknown || Check([]) != ViewMembership.Absent ||
                Check([1, 3]) != ViewMembership.Absent || Check([1, 1]) != ViewMembership.Unknown ||
                Check([0, 3]) != ViewMembership.Unknown || Check([0, 4]) != ViewMembership.Present ||
                Check([8]) != ViewMembership.Present)
                throw new Exception("Unknown source inventory was lost or an actual dependency was missed.");
            return Task.CompletedTask;
        });
        await test("drawing view index reads once and validates actual parent and child links", () =>
        {
            int[] parents = [-1, 0, 0, 1, 3, 6, 5, 9, -1];
            int reads = 0;
            var tree = new DrawingViewIndex<int>(Enumerable.Range(0, parents.Length),
                id => { reads++; return parents[id]; }, id => id == -1);
            if (!tree.TryRoot(4, out var root) || root != 0 || !tree.TryRoot(3, out root) || root != 0 ||
                !tree.TryRoot(8, out root) || root != 8 || tree.TryRoot(5, out _) || tree.TryRoot(7, out _))
                throw new Exception("Incorrect root, cycle or foreign parent handling.");
            if (!tree.MatchesChildren(0, [2, 1]) || !tree.MatchesChildren(4, []) ||
                tree.MatchesChildren(0, [1, 1]) || tree.MatchesChildren(0, [1]) ||
                tree.MatchesChildren(0, [1, 3]) || tree.MatchesChildren(4, null) ||
                tree.Children(1).Single() != 3 || tree.Parent(1) != 0 || reads != parents.Length)
                throw new Exception("Parent lookup or backlink validation drifted.");
            return Task.CompletedTask;
        });
    }
}
