namespace NanoCADBridge;

internal enum ViewMembership { Absent, Present, Unknown }

internal static class DrawingViewSources
{
    internal static ViewMembership Check<T>(IEnumerable<T>? sources, T first, T second,
        Func<T, bool> isNull, Action check) where T : notnull
    {
        if (sources == null) return ViewMembership.Unknown;
        var observed = new HashSet<T>();
        var result = ViewMembership.Absent;
        foreach (var id in sources)
        {
            check();
            if (EqualityComparer<T>.Default.Equals(id, first) || EqualityComparer<T>.Default.Equals(id, second))
                return ViewMembership.Present;
            if (isNull(id) || !observed.Add(id)) result = ViewMembership.Unknown;
        }
        return result;
    }
}

// A single read of the native parent links. No native wrappers or cross-edit cache.
// MultiCAD DrawingView.ParentViewID and ChildViews are independent backlinks.
internal sealed class DrawingViewIndex<T> where T : notnull
{
    private readonly Dictionary<T, T> parents = new();
    private readonly Dictionary<T, List<T>> children = new();
    private readonly Dictionary<T, T> roots = new();
    private readonly Action? cancel;

    internal DrawingViewIndex(IEnumerable<T> ids, Func<T, T> readParent, Func<T, bool> isNull, Action? cancel = null)
    {
        this.cancel = cancel;
        foreach (var id in ids)
        {
            cancel?.Invoke();
            var parent = readParent(id);
            parents.Add(id, parent);
            if (isNull(parent)) { roots.Add(id, id); continue; }
            if (!children.TryGetValue(parent, out var list)) children.Add(parent, list = new());
            list.Add(id);
        }
    }

    internal T Parent(T id) => parents[id];
    internal IReadOnlyList<T> Children(T id) => children.TryGetValue(id, out var list) ? list : Array.Empty<T>();

    // Validate only requested chains. A broken unrelated group cannot be used
    // as evidence for or against the selected group.
    internal bool TryRoot(T id, out T root)
    {
        if (roots.TryGetValue(id, out root!)) return true;
        var chain = new HashSet<T>();
        while (!roots.TryGetValue(id, out root!))
        {
            cancel?.Invoke();
            if (!chain.Add(id) || !parents.TryGetValue(id, out id!)) return false;
        }
        foreach (var child in chain) roots[child] = root;
        return true;
    }

    internal bool MatchesChildren(T id, IReadOnlyCollection<T>? observed)
    {
        if (observed == null || observed.Count != Children(id).Count) return false;
        var seen = new HashSet<T>();
        foreach (var child in observed)
        {
            cancel?.Invoke();
            if (!seen.Add(child) || !parents.TryGetValue(child, out var parent) ||
                !EqualityComparer<T>.Default.Equals(parent, id)) return false;
        }
        return true;
    }
}
