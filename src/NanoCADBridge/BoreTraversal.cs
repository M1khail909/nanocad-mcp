namespace NanoCADBridge;

internal enum BoreConnection { Shoulder, EndPlane, Unresolved }

// An annular plane can connect two bore stages or terminate a sleeve.
// Only an internal wall is another stage. A missing material witness
// does not establish either a continuation or an opening.
internal sealed class BoreTraversal(string selected)
{
    private readonly HashSet<string> scheduled = new(StringComparer.Ordinal) { selected };
    private readonly Queue<string> pending = new([selected]);
    private readonly SortedSet<string> shoulders = new(StringComparer.Ordinal);

    internal string? Next() => pending.TryDequeue(out var id) ? id : null;
    internal string[] ShoulderIds => shoulders.ToArray();

    internal void Follow(string wall)
    {
        if (scheduled.Add(wall)) pending.Enqueue(wall);
    }

    internal BoreConnection Connect(string plane, string wall, bool? materialInside)
    {
        if (materialInside == null) return BoreConnection.Unresolved;
        if (materialInside.Value) return BoreConnection.EndPlane;
        shoulders.Add(plane);
        Follow(wall);
        return BoreConnection.Shoulder;
    }

    internal static string Form(string[] terminals, bool hasUnresolved)
    {
        if (hasUnresolved || terminals.Length != 2 || terminals.Any(end => end is not ("opening" or "flat_bottom" or "conical_bottom")))
            return "partial";
        return terminals.Count(end => end == "opening") switch { 2 => "through", 1 => "blind", _ => "enclosed" };
    }
}
