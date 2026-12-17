using Multicad;
using Multicad.Architecture;
using NanoCAD.Contracts;
using Db = Teigha.DatabaseServices;
using Vector = Multicad.Geometry.Vector3d;

namespace NanoCADBridge;

internal static partial class CadSpdsDimensions
{
    private sealed record RetainedWallOpening(Db.ObjectId Id, string Handle, string Token, QueryEnvelope Bounds);
    private sealed record WallLayerOpenings(double[] Baseline, QueryEnvelope ExpectedBounds, RetainedWallOpening[] Openings,
        double[] CutStations);

    private static HashSet<McObjectId> WallOpeningReferences(Db.Transaction tr, Db.ObjectId ownerId, McPTWall wall, Action cancel)
    {
        var result = new HashSet<McObjectId>(wall.SubObjects);
        var owner = (Db.BlockTableRecord)tr.GetObject(ownerId, Db.OpenMode.ForRead);
        foreach (Db.ObjectId candidate in owner)
        {
            cancel();
            if (candidate.IsErased || candidate.OldIdPtr == wall.ID.ToOldIdPtr()) continue;
            var id = McObjectId.FromOldIdPtr(candidate.OldIdPtr);
            if (id.IsNull) continue;
            using var opening = CadSpdsNative.Opening(id) ?? id.GetObjectOfType<McPTWallObjectBase>();
            if (opening?.WallID == wall.ID) result.Add(id);
        }
        return result;
    }

    private static WallLayerOpenings? PrepareWallLayerOpenings(Db.Transaction tr, Db.Entity entity, WallState wall,
        DocumentState state, double newThickness, Action cancel)
    {
        if (wall.openings.Length == 0) return null;
        if (!(newThickness > 0) || !double.IsFinite(newThickness) ||
            CadTargetedRead407.ReadBounds(entity, cancel) is not { IsFiniteXY: true } bounds ||
            !WallFootprintsMatch(ExpectedWallFootprint(wall, bounds), bounds))
            throw new DomainException("SPDS_WALL_LAYER_FOOTPRINT_SCOPE", "The wall has no verified straight footprint.");

        var target = wall with { thickness = newThickness };
        var axis = AxisVector(wall.baseline).GetNormal();
        var normal = new Vector(-axis.Y, axis.X, 0);
        double axisAngle = Math.Atan2(axis.Y, axis.X);
        double offset = AxisReferenceOffset(target);
        var openings = new List<RetainedWallOpening>();
        var stations = new List<double>();
        var budget = new ModelInventoryBudget(cancel);

        foreach (var observed in wall.openings)
        {
            cancel();
            var id = CadStructureWriter.Find(entity.Database, observed.handle);
            if (tr.GetObject(id, Db.OpenMode.ForRead) is not Db.Entity openingEntity)
                throw OpeningLayerScope(observed.handle);
            using var native = CadSpdsNative.Bind(openingEntity, entity.OwnerId, state, CadSpdsNative.Opening);
            var opening = ObserveOpeningState(openingEntity, native, state, tr, wall.@ref.bridge_instance_id, cancel, includeWall: false);
            if (opening.wall_handle != wall.@ref.handle || opening.width <= 0 || opening.height <= 0 || opening.length <= 0 ||
                !Near(Math.IEEERemainder(opening.angle - axisAngle, 2 * Math.PI), 0))
                throw OpeningLayerScope(observed.handle);
            var delta = new Vector(opening.insertion[0] - wall.baseline[0], opening.insertion[1] - wall.baseline[1],
                opening.insertion[2] - wall.baseline[2]);
            double station = Dot(delta, axis);
            if (station < 0 || station + opening.width > wall.length)
                throw OpeningLayerScope(observed.handle);

            if (newThickness > wall.thickness)
            {
                double middle = Dot(delta, normal), halfDepth = opening.length / 2;
                double low = -offset - newThickness / 2, high = -offset + newThickness / 2;
                if (low < middle - halfDepth - 1e-8 || high > middle + halfDepth + 1e-8)
                    throw new DomainException("SPDS_WALL_OPENING_DEPTH_INSUFFICIENT",
                        "The enlarged wall would extend beyond the opening's retained cut depth.",
                        false, new { opening_handle = observed.handle, opening_depth = opening.length, requested_thickness = newThickness });
            }

            var snapshot = new RetainedWallOpening(id, observed.handle, SpdsAxisLabels.Token(opening), OpeningBounds(openingEntity, cancel));
            budget.Add(snapshot.Handle);
            openings.Add(snapshot);
            stations.AddRange(new[] { station + opening.width / 4, station + opening.width / 2, station + opening.width * 3 / 4 });
        }
        stations.Sort();
        var proof = new WallLayerOpenings(wall.baseline, ExpectedWallFootprint(target, bounds), openings.ToArray(), stations.ToArray());
        RequireClearWallCuts(entity, proof, cancel);
        return proof;
    }

    private static void VerifyWallLayerOpenings(Db.Transaction tr, Db.Entity entity, DocumentState state, string instance,
        WallLayerOpenings proof, Action cancel)
    {
        if (CadTargetedRead407.ReadBounds(entity, cancel) is not { } actual || !WallFootprintsMatch(proof.ExpectedBounds, actual))
            throw new DomainException("SPDS_WALL_LAYER_FOOTPRINT_MISMATCH", "The regenerated wall did not retain the expected outer contour.");
        foreach (var opening in proof.Openings)
        {
            cancel();
            if (tr.GetObject(opening.Id, Db.OpenMode.ForRead) is not Db.Entity observed)
                throw OpeningLayerScope(opening.Handle);
            using var native = CadSpdsNative.Bind(observed, entity.OwnerId, state, CadSpdsNative.Opening);
            var snapshot = ObserveOpeningState(observed, native, state, tr, instance, cancel, includeWall: false);
            if (SpdsAxisLabels.Token(snapshot) != opening.Token || !WallFootprintsMatch(opening.Bounds, OpeningBounds(observed, cancel)))
                throw new DomainException("SPDS_WALL_LAYER_OPENING_CHANGED",
                    "The opening did not retain its native dimensions, placement, wall link and contour.", false, new { opening_handle = opening.Handle });
        }
    }

    private static DomainException OpeningLayerScope(string handle) => new("SPDS_WALL_LAYER_OPENING_SCOPE",
        "Layer edits require an aligned native door or window with a verified link and placement on this wall.",
        false, new { opening_handle = handle });

    private static void RequireClearWallCuts(Db.Entity wall, WallLayerOpenings proof, Action cancel) =>
        CheckWallContours(wall, proof.Baseline, proof.CutStations, cancel, expectCut: true);

    private static void CheckWallContours(Db.Entity wall, double[] baseline, double[] cutStations, Action cancel, bool expectCut)
    {
        using var contours = new Db.DBObjectCollection();
        try
        {
            wall.Explode(contours);
            var direction = AxisVector(baseline).GetNormal();
            int paths = 0;
            var covered = expectCut ? null : new bool[cutStations.Length];
            foreach (var path in contours.OfType<Db.Polyline>())
            {
                cancel();
                if (path.NumberOfVertices < 2) continue;
                paths++;
                double first = Station(0), last = first;
                for (int i = 1; i < path.NumberOfVertices; i++)
                {
                    cancel();
                    double next = Station(i);
                    CheckEdge(i - 1, last, next);
                    last = next;
                }
                if (path.Closed) CheckEdge(path.NumberOfVertices - 1, last, first);

                double Station(int index)
                {
                    var point = path.GetPoint3dAt(index);
                    return (point.X - baseline[0]) * direction.X + (point.Y - baseline[1]) * direction.Y;
                }
                void CheckEdge(int index, double a, double b)
                {
                    double bulge = path.GetBulgeAt(index);
                    if (!double.IsFinite(a) || !double.IsFinite(b) || !Near(bulge, 0))
                        throw new DomainException("SPDS_WALL_LAYER_CUT_UNVERIFIED", "The wall did not expose a straight usable plan contour.",
                            false, new { reason = "nonlinear_boundary", first_station = a, last_station = b, bulge });
                    int sample = Array.BinarySearch(cutStations, Math.Min(a, b) - 1e-8);
                    if (sample < 0) sample = ~sample;
                    if (covered != null)
                    {
                        while (sample < cutStations.Length && cutStations[sample] <= Math.Max(a, b) + 1e-8)
                            covered[sample++] = true;
                    }
                    else if (sample < cutStations.Length && cutStations[sample] <= Math.Max(a, b) + 1e-8)
                        throw new DomainException("SPDS_WALL_LAYER_CUT_UNVERIFIED", "The native wall outline crosses the interior of a door or window cut.",
                            false, new { reason = "boundary_in_cut", first_station = a, last_station = b });
                }
            }
            if (paths == 0)
                throw new DomainException("SPDS_WALL_LAYER_CUT_UNVERIFIED", "The wall did not expose plan outlines for its openings.",
                    false, new { reason = "no_polylines" });
            if (covered != null && covered.Contains(false))
                throw new DomainException("SPDS_COPY_WALL_GAP", "The destination does not expose a continuous wall at the proposed cut.");
        }
        finally
        {
            foreach (Db.DBObject part in contours) part.Dispose();
        }
    }
}
