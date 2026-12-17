using Multicad;
using Multicad.DatabaseServices;
using Multicad.Symbols;
using NanoCAD.Contracts;
using Vec = Multicad.Geometry.Vector3d;

namespace NanoCADBridge;

internal static partial class CadSpdsAxisLabels
{
    private static Vec PointVector(double[] geometry, int start) =>
        new(geometry[start], geometry[start + 1], geometry[start + 2]);

    private static double Dot(Vec left, Vec right) => left.X * right.X + left.Y * right.Y + left.Z * right.Z;

    private static bool Close(double a, double b) => Math.Abs(a - b) <= 1e-7;

    private static Vec? SpacingVector(SpdsAxisItem previous, SpdsAxisItem current)
    {
        if (previous.geometry is not { Length: 7 } first || current.geometry is not { Length: 7 } second ||
            previous.axis_type != nameof(Axis_type.Axis_type_linear) || current.axis_type != previous.axis_type)
            return null;
        var axis = PointVector(first, 4) - PointVector(first, 1);
        var other = PointVector(second, 4) - PointVector(second, 1);
        if (axis.Length <= 1e-7 || other.Length <= 1e-7 || Math.Abs(axis.Z) > 1e-7 || Math.Abs(other.Z) > 1e-7 ||
            !Close(Math.Abs(Dot(axis.GetNormal(), other.GetNormal())), 1))
            return null;
        var along = axis.GetNormal();
        var startDelta = PointVector(second, 1) - PointVector(first, 1);
        if (Math.Abs(startDelta.Z) > 1e-7) return null;
        var spacing = startDelta - along * Dot(startDelta, along);
        return spacing.Length > 1e-7 ? spacing : null;
    }

    private static bool IsSingleAxisGroup(McEntitySpdsGrid.McAxisMethods methods, uint index)
    {
        var group = methods.getGroupForAxis(index);
        return group >= 0 && methods.getGroupFirstIndex((uint)group) == index && methods.getGroupLastIndex((uint)group) == index;
    }

    private static object? AxisProperty(SpdsAxisItem axis, string field) => field switch
    {
        "visible" => axis.visible,
        "markers_hidden" => axis.markers_hidden,
        "back_markers_hidden" => axis.back_markers_hidden,
        "spacing_from_previous" => axis.spacing_from_previous,
        _ => throw new InvalidOperationException("Unsupported native axis property.")
    };

    private static int PropertyIndex(SpdsAxisItem[] axes, SpdsAxisPropertyEdit edit)
    {
        int index = Array.FindIndex(axes, row => row.direction == edit.Direction && row.index == edit.AxisIndex);
        if (index < 0) throw new DomainException("SPDS_AXIS_NOT_FOUND", "The observed axis is unavailable.");
        return index;
    }

    private static Snapshot ExpectedProperty(Snapshot before, SpdsAxisPropertyEdit edit, Snapshot? after = null)
    {
        var axes = (SpdsAxisItem[])before.axes.Clone();
        int index = PropertyIndex(axes, edit);
        var row = axes[index];
        if (!row.editable_parameters.Contains(edit.Parameter))
            throw new DomainException("SPDS_AXIS_PROPERTY_SCOPE", "This property is unavailable for the observed axis and grid layout.");
        if (!Equals(AxisProperty(row, edit.Parameter), edit.ExpectedValue))
            throw new DomainException("PRECONDITION_FAILED", "The current native axis value changed. Inspect it again.");
        if (Equals(edit.Value, edit.ExpectedValue)) return before;
        if (edit.Parameter == "spacing_from_previous")
            return after == null ? before : ExpectedSpacing(before, after, row, edit);
        axes[index] = edit.Parameter switch
        {
            "visible" => row with { visible = (bool)edit.Value },
            "markers_hidden" => row with { markers_hidden = (bool)edit.Value },
            "back_markers_hidden" => row with { back_markers_hidden = (bool)edit.Value },
            _ => throw new InvalidOperationException("Unsupported native axis property.")
        };
        return before with { axes = axes };
    }

    private static void SetAxisProperty(McEntity native, SpdsAxisPropertyEdit edit)
    {
        if (native is McAxisEntity standalone)
        {
            SetAxisVisibility(standalone.Axis, edit);
            return;
        }
        using var methods = ((McEntitySpdsGrid)native).getAxisMethods(GridDirection(edit.Direction));
        if (edit.Parameter != "spacing_from_previous")
            SetAxisVisibility(methods.GetAxis((uint)edit.AxisIndex), edit);
        else if (!methods.setDistance((uint)edit.AxisIndex, (double)edit.Value))
            throw new DomainException("SPDS_AXIS_SPACING_UPDATE_FAILED", "The native grid rejected the selected pitch.");
    }

    private static void SetAxisVisibility(McBasicAxis axis, SpdsAxisPropertyEdit edit)
    {
        using var methods = axis.Methods;
        if (edit.Parameter == "visible")
        {
            methods.Visible = (bool)edit.Value;
            return;
        }
        using var markers = methods.Markers;
        bool value = (bool)edit.Value;
        bool updated = edit.Parameter == "markers_hidden" ? markers.hideMarker(value) : markers.hideBackMarker(value);
        if (!updated)
            throw new DomainException("SPDS_AXIS_VISIBILITY_UPDATE_FAILED", "The native marker set rejected the visibility change.");
    }

    private static Snapshot ExpectedSpacing(Snapshot before, Snapshot after, SpdsAxisItem selected, SpdsAxisPropertyEdit edit)
    {
        if (before.axes.Length != after.axes.Length)
            throw new DomainException("SPDS_AXIS_SPACING_READBACK_MISMATCH", "Native grid regeneration changed the axis count.");
        var previous = before.axes.Single(axis => axis.direction == selected.direction && axis.index == selected.index - 1);
        var normal = SpacingVector(previous, selected)!.Value.GetNormal();
        var delta = normal * ((double)edit.Value - (double)edit.ExpectedValue);
        var axes = new SpdsAxisItem[before.axes.Length];
        for (int i = 0; i < axes.Length; i++)
        {
            var old = before.axes[i];
            var observed = after.axes[i];
            if (old.direction == selected.direction && old.index < selected.index)
            {
                axes[i] = old;
                continue;
            }
            if (old.direction != observed.direction || old.index != observed.index ||
                old.geometry.Length != 7 || observed.geometry.Length != 7 || old.markers.Length != observed.markers.Length)
                throw new DomainException("SPDS_AXIS_SPACING_READBACK_MISMATCH", "Native grid regeneration changed an axis or marker.");
            var startShift = PointVector(observed.geometry, 1) - PointVector(old.geometry, 1);
            var endShift = PointVector(observed.geometry, 4) - PointVector(old.geometry, 4);
            bool translatedStart = (startShift - delta).Length <= 1e-7;
            bool translatedEnd = (endShift - delta).Length <= 1e-7;
            bool matches = old.direction == selected.direction
                ? translatedStart && translatedEnd && Close(old.geometry[0], observed.geometry[0])
                : (translatedStart || startShift.Length <= 1e-7) && (translatedEnd || endShift.Length <= 1e-7) &&
                    translatedStart != translatedEnd &&
                    Close(observed.geometry[0], (PointVector(observed.geometry, 4) - PointVector(observed.geometry, 1)).Length);
            double? wantedSpacing = old.direction == selected.direction && old.index == selected.index
                ? (double)edit.Value : old.spacing_from_previous;
            if (!matches || (wantedSpacing is double distance ? observed.spacing_from_previous is not double actual ||
                !Close(distance, actual) : observed.spacing_from_previous.HasValue))
                throw new DomainException("SPDS_AXIS_SPACING_READBACK_MISMATCH", "The verified axes did not move to the requested pitch.",
                    false, new { direction = old.direction, axis_index = old.index, requested = wantedSpacing, actual = observed.spacing_from_previous });
            axes[i] = old with
            {
                geometry = observed.geometry,
                spacing_from_previous = observed.spacing_from_previous,
                markers = old.markers.Select((marker, index) => marker with { center_ocs = observed.markers[index].center_ocs }).ToArray()
            };
        }
        return before with { axes = axes };
    }
}
