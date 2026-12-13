using NanoCAD.Contracts;
using Teigha.DatabaseServices;
using Teigha.Geometry;

namespace NanoCADBridge;

internal static class CadMaterialDifference
{
    private static double[] Point(Point3d p) => [p.X, p.Y, p.Z];
    private static double[] Vector(Vector3d v) => [v.X, v.Y, v.Z];
    private sealed record Difference(string status, double? volume, double[]? min, double[]? max,
        object? section, string? unavailable_reason)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public ComponentReview? component_review { get; init; }
    }
    private sealed record ChangeRegion(double[] min, double[] max, double volume);
    private sealed record ComponentReview(string status, string? reason, ChangeRegion[] regions);

    internal static object Read(Solid3d reference, Solid3d revised, EntityRef before, EntityRef after,
        object units, SketchPlaneSpec? frame, bool components, Action cancel)
    {
        var refState = Observe(reference);
        var newState = Observe(revised);
        Difference removed, added;
        try
        {
            removed = Subtract(reference, revised, frame, components, cancel);
            added = Subtract(revised, reference, frame, components, cancel);
            cancel();
        }
        finally
        {
            if (Observe(reference) != refState || Observe(revised) != newState)
                throw new DomainException("OBJECT_IDENTITY_MISMATCH", "A source changed while comparing detached solids. Reacquire the current bodies.");
        }
        var result = new
        {
            mode = GeometryReview.Difference,
            coordinate_system = "WCS",
            solver = "native_kernel",
            units,
            reference = before,
            compared = after,
            removed,
            added,
            source_volumes = new[] { refState.Volume, newState.Volume },
            comparison = removed.status == "material" || added.status == "material" ? "different" :
                removed.status == "empty" && added.status == "empty" ? "no_material_difference" : "unavailable",
            result_scope = "Reference minus compared is removed. Compared minus reference is added. Each box encloses the whole directed difference, including any disconnected components. Sources share the current drawing coordinates."
        };
        new SerializedCapacity357(Wire.PayloadBudget - 8192, cancel).Add(result);
        return result;
    }

    private static (ObjectId Id, ObjectId Owner, double Volume, Point3d Low, Point3d High) Observe(Solid3d source)
    {
        var box = source.GeometricExtents;
        return (source.ObjectId, source.OwnerId, source.MassProperties.Volume, box.MinPoint, box.MaxPoint);
    }

    private static Solid3d Copy(Solid3d source, Solid3d other, Solid3d? previous = null)
    {
        var clone = (Solid3d)source.Clone();
        if (clone.UnmanagedObject == IntPtr.Zero || clone.UnmanagedObject == source.UnmanagedObject ||
            clone.UnmanagedObject == other.UnmanagedObject || clone.UnmanagedObject == previous?.UnmanagedObject)
            throw new DomainException("OBJECT_IDENTITY_MISMATCH", "Expected an independent native solid copy.");
        if (!clone.ObjectId.IsNull || !clone.OwnerId.IsNull)
        {
            clone.Dispose();
            throw new DomainException("OBJECT_IDENTITY_MISMATCH", "Only detached copies can participate in the comparison.");
        }
        return clone;
    }

    private static Difference Subtract(Solid3d source, Solid3d tool, SketchPlaneSpec? plane, bool components, Action cancel)
    {
        cancel();
        using var target = Copy(source, tool);
        using var operand = Copy(tool, source, target);
        try
        {
            CadSolidEditor.CheckGeometry(target, cancel);
            CadSolidEditor.CheckGeometry(operand, cancel);
            target.BooleanOperation(BooleanOperationType.BoolSubtract, operand);
            cancel();
            // A successful complete subtraction can leave a resident wrapper
            // with exactly zero volume. A small positive result remains material.
            if (target.IsNull || target.MassProperties.Volume == 0)
                return new("empty", 0, null, null, null, null);
            CadSolidEditor.CheckGeometry(target, cancel);
            var ext = target.GeometricExtents;
            return new("material", target.MassProperties.Volume, Point(ext.MinPoint), Point(ext.MaxPoint),
                plane == null ? null : Section(target, plane, cancel), null)
            {
                component_review = components ? Components(target, source, tool, cancel) : null
            };
        }
        catch (Teigha.Runtime.Exception ex) { return new("unavailable", null, null, null, null, ex.ErrorStatus.ToString()); }
        catch (DomainException ex) when (ex.Error.code is "DEGENERATE_GEOMETRY" or "INVALID_GEOMETRY")
        {
            return new("unavailable", null, null, null, null, ex.Error.code + ": " + ex.Error.message);
        }
    }

    private static ComponentReview Components(Solid3d target, Solid3d source, Solid3d tool, Action cancel)
    {
        // SeparateBody changes its receiver. The original directional difference
        // is already measured and only this detached copy is consumed.
        using var piece = Copy(target, source, tool);
        Solid3d[]? extra = null;
        try
        {
            cancel();
            extra = piece.SeparateBody();
            if (extra == null) return new("unavailable", "No native component inventory.", []);
            var budget = new SerializedCapacity357(Wire.PayloadBudget - 8192, cancel);
            var regions = new List<ChangeRegion>();
            var identities = new HashSet<IntPtr> { IntPtr.Zero, source.UnmanagedObject, tool.UnmanagedObject, target.UnmanagedObject };
            foreach (var part in extra.Prepend(piece))
            {
                cancel();
                if (part == null || !identities.Add(part.UnmanagedObject) || !part.ObjectId.IsNull || !part.OwnerId.IsNull)
                    throw new DomainException("OBJECT_IDENTITY_MISMATCH", "A separated region was not a distinct detached solid.");
                CadSolidEditor.CheckGeometry(part, cancel);
                var bounds = part.GeometricExtents;
                var region = new ChangeRegion(Point(bounds.MinPoint), Point(bounds.MaxPoint), part.MassProperties.Volume);
                budget.Add(region);
                regions.Add(region);
            }
            return new("observed", null, regions.ToArray());
        }
        catch (Teigha.Runtime.Exception ex) { return new("unavailable", ex.ErrorStatus.ToString(), []); }
        catch (DomainException ex) when (ex.Error.code is "DEGENERATE_GEOMETRY" or "INVALID_GEOMETRY")
        { return new("unavailable", ex.Error.code, []); }
        finally
        {
            if (extra != null)
            {
                // Cleanup also runs for an invalid native inventory. Never release
                // a source, the primary copy, or the same native region twice.
                var retained = new HashSet<IntPtr> { IntPtr.Zero, source.UnmanagedObject,
                    tool.UnmanagedObject, target.UnmanagedObject, piece.UnmanagedObject };
                foreach (var part in extra)
                    if (part != null && retained.Add(part.UnmanagedObject)) part.Dispose();
            }
        }
    }


    private static object Section(Solid3d target, SketchPlaneSpec plane, Action cancel)
    {
        try
        {
            using var cut = CadPlanarSection.Open(target, plane, cancel);
            return new
            {
                status = cut.Status,
                origin = Point(cut.Origin),
                x_axis = Vector(cut.X),
                y_axis = Vector(cut.Y),
                area = cut.Region?.Area ?? (cut.Status == "outside" ? 0d : (double?)null),
                faces = cut.Region == null ? null : (object)CadRegionBooleanEditor.SectionFaces(cut.Region, cancel)
            };
        }
        catch (DomainException ex) when (ex.Error.code != "RESPONSE_LIMIT_EXCEEDED")
        {
            return new { status = "unavailable", reason = ex.Error.code };
        }
        catch (Teigha.Runtime.Exception ex) { return new { status = "unavailable", reason = ex.ErrorStatus.ToString() }; }
    }
}
