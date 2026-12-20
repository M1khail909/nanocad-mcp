using Multicad.Architecture;
using Multicad.Geometry;
using Multicad.Symbols;
using NanoCAD.Contracts;
using NanoCAD.Ipc;
using Db = Teigha.DatabaseServices;

namespace NanoCADBridge;

internal static class CadSpdsSectionRoom
{
    private sealed record Bounds(double[] min, double[] max);
    private sealed record NoteUnitItem(string text, string horizontal_alignment);

    private static Bounds? ReadBounds(Db.Entity entity)
    {
        try
        {
            var extents = entity.GeometricExtents;
            double[] min = [extents.MinPoint.X, extents.MinPoint.Y, extents.MinPoint.Z];
            double[] max = [extents.MaxPoint.X, extents.MaxPoint.Y, extents.MaxPoint.Z];
            if (min.Any(v => !double.IsFinite(v)) || max.Any(v => !double.IsFinite(v))) return null;
            return new(min, max);
        }
        catch
        {
            return null;
        }
    }

    private static double[] Coords(Point3d point) => [point.X, point.Y, point.Z];

    internal static object ReadRoom(Db.Entity entity, McRoom room, DocumentState state, string instance, Action cancel)
    {
        cancel();
        var db = room.DbEntity;
        double finishedArea = room.FinishedArea;
        if (!double.IsFinite(finishedArea))
            throw new DomainException("SPDS_GEOMETRY_UNAVAILABLE", "The native SPDS room reported a non-finite finished area.");
        var snapshot = new
        {
            kind = "room",
            @ref = new EntityRef(instance, state.Id, entity.Handle.ToString()),
            native_id = room.ID.ToString(),
            owner = entity.OwnerId.Handle.ToString(),
            layer = entity.LayerId.Handle.ToString(),
            parent = db.ParentId.ToString(),
            reactors = CadSpdsNative.ReactorHandles(entity),
            number = room.Number ?? "",
            description = room.Description ?? "",
            floor = room.Floor ?? "",
            group = room.Group ?? "",
            category = room.Category ?? "",
            apartment = room.Appartment ?? "",
            label_flooring = room.LabelFlooring ?? "",
            finished_area = finishedArea,
            draw_boundary = room.DrawBoundary,
            display_hatch = room.DisplayHatch,
            standard_markers_count = room.StandardMarkersCount
        };
        SerializedCapacity357.Check(snapshot, Wire.PayloadBudget - 16384, cancel);
        return new
        {
            snapshot.kind,
            snapshot.@ref,
            snapshot.number,
            snapshot.description,
            snapshot.floor,
            snapshot.group,
            snapshot.category,
            snapshot.apartment,
            snapshot.label_flooring,
            snapshot.finished_area,
            snapshot.draw_boundary,
            snapshot.display_hatch,
            snapshot.standard_markers_count,
            bounds_wcs = ReadBounds(entity),
            expected_spds_token = SpdsAxisLabels.Token(snapshot)
        };
    }

    internal static object ReadSectionMark(Db.Entity entity, McSectionVS section, DocumentState state, string instance, Action cancel)
    {
        cancel();
        var db = section.DbEntity;
        var points = new List<double[]>();
        if (section.Points != null)
        {
            foreach (Point3d pt in section.Points)
            {
                var c = Coords(pt);
                if (c.Any(v => !double.IsFinite(v)))
                    throw new DomainException("SPDS_GEOMETRY_UNAVAILABLE", "The native SPDS section mark reported non-finite point coordinates.");
                points.Add(c);
            }
        }
        int dir = section.Dir;
        double length = section.Len;
        double textSize = section.TextSize;
        double smallTextSize = section.SmallTextSize;
        if (!double.IsFinite(length) || !double.IsFinite(textSize) || !double.IsFinite(smallTextSize))
            throw new DomainException("SPDS_GEOMETRY_UNAVAILABLE", "The native SPDS section mark reported non-finite geometry or text sizes.");
        var snapshot = new
        {
            kind = "section_mark",
            @ref = new EntityRef(instance, state.Id, entity.Handle.ToString()),
            native_id = section.ID.ToString(),
            owner = entity.OwnerId.Handle.ToString(),
            layer = entity.LayerId.Handle.ToString(),
            parent = db.ParentId.ToString(),
            reactors = CadSpdsNative.ReactorHandles(entity),
            points = points.ToArray(),
            direction = dir,
            length,
            is_section = section.IsSection,
            is_draw_section_line = section.IsDrawSectionLine,
            is_sheet_on_start = section.IsSheetOnStart,
            text_size = textSize,
            small_text_size = smallTextSize,
            text_style = section.TextStyle ?? ""
        };
        SerializedCapacity357.Check(snapshot, Wire.PayloadBudget - 16384, cancel);
        return new
        {
            snapshot.kind,
            snapshot.@ref,
            snapshot.points,
            snapshot.direction,
            snapshot.length,
            snapshot.is_section,
            snapshot.is_draw_section_line,
            snapshot.is_sheet_on_start,
            snapshot.text_size,
            snapshot.small_text_size,
            snapshot.text_style,
            bounds_wcs = ReadBounds(entity),
            expected_spds_token = SpdsAxisLabels.Token(snapshot)
        };
    }

    internal static object ReadMultilayerNote(Db.Entity entity, McNoteMultilayer note, DocumentState state, string instance, Action cancel)
    {
        cancel();
        var db = note.DbEntity;
        var start = Coords(note.Start);
        var end = Coords(note.End);
        double angle = note.Angle;
        double textSize = note.TextSize;
        if (start.Any(v => !double.IsFinite(v)) || end.Any(v => !double.IsFinite(v)) || !double.IsFinite(angle) || !double.IsFinite(textSize))
            throw new DomainException("SPDS_GEOMETRY_UNAVAILABLE", "The native SPDS multilayer note reported non-finite geometry.");
        var units = new List<NoteUnitItem>();
        if (note.Units != null)
        {
            foreach (McNoteUnit unit in note.Units)
                units.Add(new(unit.Text ?? "", unit.HorizontalAligment.ToString()));
        }
        var snapshot = new
        {
            kind = "multilayer_note",
            @ref = new EntityRef(instance, state.Id, entity.Handle.ToString()),
            native_id = note.ID.ToString(),
            owner = entity.OwnerId.Handle.ToString(),
            layer = entity.LayerId.Handle.ToString(),
            parent = db.ParentId.ToString(),
            reactors = CadSpdsNative.ReactorHandles(entity),
            start,
            end,
            angle,
            text_size = textSize,
            text_style = note.TextStyle ?? "",
            arrow = note.Arrow.ToString(),
            is_vertical_line = note.IsVerticalLine,
            is_on_up_corner = note.IsOnUpCorner,
            units = units.ToArray()
        };
        SerializedCapacity357.Check(snapshot, Wire.PayloadBudget - 16384, cancel);
        return new
        {
            snapshot.kind,
            snapshot.@ref,
            snapshot.start,
            snapshot.end,
            snapshot.angle,
            snapshot.text_size,
            snapshot.text_style,
            snapshot.arrow,
            snapshot.is_vertical_line,
            snapshot.is_on_up_corner,
            snapshot.units,
            bounds_wcs = ReadBounds(entity),
            expected_spds_token = SpdsAxisLabels.Token(snapshot)
        };
    }
}
