using Multicad;
using Multicad.Architecture;
using NanoCAD.Contracts;
using Db = Teigha.DatabaseServices;
using Vector = Multicad.Geometry.Vector3d;

namespace NanoCADBridge;

internal static partial class CadSpdsDimensions
{
    private sealed record NeighborOpening(string Handle, QueryEnvelope Bounds, double Height, double Sill, double Width);
    private sealed record OpeningStationObservation(QueryEnvelope Bounds, NeighborOpening[] Neighbors, Vector Shift, double Station);

    private static double Dot(Vector a, Vector b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

    private static double? OpeningStation(OpeningState opening)
    {
        if (opening.wall is not { is_arc: false } wall || !StraightRun(wall.baseline, wall.length)) return null;
        var points = wall.baseline;
        var delta = new Vector(opening.insertion[0] - points[0], opening.insertion[1] - points[1], opening.insertion[2] - points[2]);
        var value = Dot(delta, AxisVector(points).GetNormal());
        return Near(value, 0) ? 0 : value;
    }

    private static QueryEnvelope OpeningBounds(Db.Entity entity, Action cancel)
    {
        var envelope = CadTargetedRead407.ReadBounds(entity, cancel);
        if (envelope is not { IsFiniteXY: true } bounds || !double.IsFinite(bounds.MinZ) || !double.IsFinite(bounds.MaxZ) ||
            bounds.MinZ > bounds.MaxZ)
            throw new DomainException("SPDS_OPENING_BOUNDS_UNAVAILABLE", "The opening has no verified finite native WCS bounds.");
        return bounds;
    }

    private static (double Min, double Max) StationExtent(QueryEnvelope bounds, double[] baseline, Vector direction)
    {
        var center = new Vector((bounds.MinX + bounds.MaxX) / 2 - baseline[0],
            (bounds.MinY + bounds.MaxY) / 2 - baseline[1], (bounds.MinZ + bounds.MaxZ) / 2 - baseline[2]);
        double station = Dot(center, direction);
        double half = (Math.Abs(direction.X) * (bounds.MaxX - bounds.MinX) +
            Math.Abs(direction.Y) * (bounds.MaxY - bounds.MinY) + Math.Abs(direction.Z) * (bounds.MaxZ - bounds.MinZ)) / 2;
        return (station - half, station + half);
    }

    private static NeighborOpening[] OpeningNeighbors(Db.Transaction tr, Db.ObjectId model, Db.Entity selected,
        McPTWallObjectBase native, Action cancel)
    {
        var budget = new ModelInventoryBudget(cancel);
        var neighbors = new List<NeighborOpening>();
        var owner = (Db.BlockTableRecord)tr.GetObject(model, Db.OpenMode.ForRead);
        foreach (Db.ObjectId candidate in owner)
        {
            cancel();
            if (candidate == selected.ObjectId || candidate.IsErased) continue;
            var id = McObjectId.FromOldIdPtr(candidate.OldIdPtr);
            if (id.IsNull) continue;
            using var neighbor = CadSpdsNative.Opening(id) ?? id.GetObjectOfType<McPTWallObjectBase>();
            if (neighbor?.WallID != native.WallID) continue;
            if (neighbor.ID != id || id.IdHostTopDoc != native.ID.IdHostTopDoc)
                throw new DomainException("SPDS_OPENING_NEIGHBOR_UNVERIFIED", "A related opening has no verified native identity.");
            var entity = (Db.Entity)tr.GetObject(candidate, Db.OpenMode.ForRead);
            var snapshot = new NeighborOpening(entity.Handle.ToString(), OpeningBounds(entity, cancel), neighbor.Height, neighbor.Bottom, neighbor.Width);
            budget.Add(snapshot);
            neighbors.Add(snapshot);
        }
        return neighbors.OrderBy(neighbor => neighbor.Handle, StringComparer.Ordinal).ToArray();
    }

    private static OpeningStationObservation ObserveStation(Db.Transaction tr, Db.ObjectId model, Db.Entity entity,
        McPTWallObjectBase native, OpeningState opening, double target, Action cancel)
    {
        var wall = opening.wall!;
        double travel = target - OpeningStation(opening)!.Value;
        var direction = AxisVector(wall.baseline).GetNormal();
        var bounds = OpeningBounds(entity, cancel);
        var neighbors = OpeningNeighbors(tr, model, entity, native, cancel);
        var (start, end) = StationExtent(bounds, wall.baseline, direction);
        if (travel != 0 && (start + travel < -1e-8 || end + travel > wall.length + 1e-8))
            throw new DomainException("SPDS_OPENING_STATION_RANGE", "The proposed opening footprint would extend beyond the observed wall.",
                false, new { wall_length = wall.length, minimum_station = target - travel - start, maximum_station = target - travel + wall.length - end });
        foreach (var neighbor in neighbors)
        {
            var (neighborStart, neighborEnd) = StationExtent(neighbor.Bounds, wall.baseline, direction);
            if (travel != 0 && start + travel < neighborEnd - 1e-8 && end + travel > neighborStart + 1e-8)
                throw new DomainException("SPDS_OPENING_STATION_OVERLAP", "The proposed opening footprint overlaps a verified opening on the same wall.",
                    false, new { neighboring_handle = neighbor.Handle });
        }
        return new(bounds, neighbors, direction * travel, target);
    }

    private static void VerifyStation(Db.Transaction tr, Db.ObjectId model, Db.Entity entity, McPTWallObjectBase native,
        OpeningState after, OpeningStationObservation before, Action cancel)
    {
        var b = before.Bounds;
        var shift = before.Shift;
        var current = OpeningBounds(entity, cancel);
        if (OpeningStation(after) is not double observed || !Near(observed, before.Station) ||
            !Near(current.MinX, b.MinX + shift.X) || !Near(current.MinY, b.MinY + shift.Y) || !Near(current.MinZ, b.MinZ + shift.Z) ||
            !Near(current.MaxX, b.MaxX + shift.X) || !Near(current.MaxY, b.MaxY + shift.Y) || !Near(current.MaxZ, b.MaxZ + shift.Z) ||
            !OpeningNeighbors(tr, model, entity, native, cancel).SequenceEqual(before.Neighbors))
            throw new DomainException("SPDS_OPENING_STATION_READBACK_MISMATCH",
                "The moved native opening footprint, wall position or neighboring opening could not be verified.", false,
                new { expected_station = before.Station, actual_station = OpeningStation(after), before_bounds = b, after_bounds = current });
    }

    private static OpeningState ExpectedStation(OpeningState before, OpeningState after)
    {
        var wall = before.wall!;
        return before with
        {
            insertion = after.insertion,
            wall = wall with
            {
                openings = wall.openings.Select(opening => opening.handle == before.@ref.handle && opening.placement is { } placement
                    ? opening with { placement = [.. placement[..3], .. after.insertion, .. placement[6..]] } : opening).ToArray()
            }
        };
    }
}
