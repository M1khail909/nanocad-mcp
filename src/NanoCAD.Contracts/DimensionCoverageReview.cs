namespace NanoCAD.Contracts;

public sealed record DimensionLinkReview(string? duplicate_of, bool closes_coordinate_loop, string? action);
public sealed record DimensionPositionReview(string[] missing_roles, string[] disconnected_axes, string[] actions);

public sealed class DimensionCoverageReview
{
    // Keep X and Y networks separate. A second path to the same coordinate
    // can be deliberate reference information, so flag the closing edge only.
    readonly Dictionary<(string Role, string A, string B), string> first = new();
    readonly Dictionary<(string Role, string Key), string> parent = new();

    string Root(string role, string node)
    {
        parent.TryAdd((role, node), node);
        while (parent[(role, node)] != node)
        {
            string grandparent = parent[(role, parent[(role, node)])];
            parent[(role, node)] = grandparent;
            node = grandparent;
        }
        return node;
    }

    public DimensionLinkReview Observe(string handle, string? role, string[] keys, string association, string? issue)
    {
        if (issue != null || association != "verified" || role == null || keys.Length == 0)
            return new(null, false, issue switch
            {
                "dimension_hidden" => "Check the dimension and its layer visibility.",
                "measurement_scale_differs" or "nominal_not_confirmed" =>
                    "Compare the native value, measurement factor and physical length before using this dimension.",
                "display_requires_review" => "Review displayed text, overrides and units against the native measurement.",
                _ => "Check the stored anchors, active association and selected sources. No coordinate coincidence establishes a link."
            });
        string a = keys[0], b = keys[^1];
        if (string.CompareOrdinal(a, b) > 0) (a, b) = (b, a);
        if (!first.TryAdd((role, a, b), handle))
            return new(first[(role, a, b)], false, "Compare the two dimensions on this same role and sources. Check intentional reference use.");
        if (role is "x" or "y")
        {
            string left = Root(role, a), right = Root(role, b);
            if (left == right) return new(null, true,
                "This dimension closes a coordinate loop. Check the controlling chain and intended reference dimensions.");
            parent[(role, right)] = left;
        }
        return new(null, false, null);
    }

    public static DimensionPositionReview Position(string key, DimensionNetwork x, DimensionNetwork y,
        bool hasX, bool hasY, bool diameter, bool needDepth, bool depthSelected, bool hasDepth)
    {
        var missing = new List<string>();
        var disconnected = new List<string>();
        var actions = new List<string>();
        void Axis(string axis, bool known, DimensionNetwork links)
        {
            if (known) return;
            missing.Add(axis);
            if (links.HasLinks(key))
            {
                disconnected.Add(axis);
                actions.Add("Trace the " + axis + " chain and connect it to the selected datum.");
            }
            else actions.Add("Check the " + axis + " datum-to-center or center-to-center dimension.");
        }
        Axis("x", hasX, x);
        Axis("y", hasY, y);
        if (!diameter)
        {
            missing.Add("diameter");
            actions.Add("Check for an associated diameter or an intentional shared callout.");
        }
        if (needDepth && !hasDepth)
        {
            missing.Add("depth");
            actions.Add(depthSelected ? "Inspect the endpoints and dimension of the selected depth line." :
                "Identify the depth line in a suitable view or section before checking depth.");
        }
        return new(missing.ToArray(), disconnected.ToArray(), actions.ToArray());
    }
}
