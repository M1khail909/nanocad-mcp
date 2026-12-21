using NanoCAD.Contracts;
using Teigha.DatabaseServices;
using Teigha.Geometry;
namespace NanoCADBridge;

internal static class CadDimensionTextPositionEditor
{
    private static void CheckSource(Entity entity, bool ordinaryAssociation = false)
    {
        if (!CadDimensionTextEditor.Supported(entity.GetType()) || entity is not Dimension d || d.HasFields ||
            d.Normal != Vector3d.ZAxis || d.Elevation != 0 || !DimensionTextContent.IsPlain(d.DimensionText))
            throw new DomainException("UNSUPPORTED_DIMENSION_CONTENT", "Text placement needs a plain native aligned/rotated/radial/diametric dimension in WCS XY.");
        using var reactors = d.GetPersistentReactorIds();
        if (!ordinaryAssociation && reactors.Count != 0) throw new DomainException("UNSUPPORTED_DIMENSION_CONTENT", "Associative dimension ownership requires its adapter.");
        if (!double.IsFinite(d.TextPosition.X) || !double.IsFinite(d.TextPosition.Y) || d.TextPosition.Z != 0)
            throw new DomainException("INVALID_GEOMETRY", "Dimension text position is unavailable.");
    }
    internal static ObjectId CheckResident(Dimension dimension, Database db, Transaction tr, Action cancel, bool positioning = true)
    {
        using var reactors = dimension.GetPersistentReactorIds();
        if (reactors.Count != 0 || !dimension.ExtensionDictionary.IsNull)
        {
            var association = CadDimensionAssociation385.FindId(dimension, db, tr, cancel);
            if (!association.IsNull)
            {
                if (positioning) CheckSource(dimension, ordinaryAssociation: true);
                if (reactors.Cast<ObjectId>().Any(id => id != association))
                    throw new DomainException("UNSUPPORTED_DIMENSION_CONTENT", "The dimension has another persistent dependency.");
                _ = Retained(dimension, association, tr, cancel, positioning);
                return association;
            }
        }
        if (positioning) CheckSource(dimension);
        return ObjectId.Null;
    }

    internal static void PreviewPositions(Dimension dimension, IEnumerable<SetDimensionTextPositionSpec> edits)
    {
        var position = dimension.TextPosition;
        foreach (var edit in edits)
        {
            Expected(position, edit);
            position = new(edit.Position.X, edit.Position.Y, 0);
        }
    }

    private static void Expected(Point3d current, SetDimensionTextPositionSpec edit)
    {
        if (current.DistanceTo(new Point3d(edit.Expected.X, edit.Expected.Y, 0)) > 1e-6)
            throw new DomainException("PRECONDITION_FAILED", "Read the dimension's current text_position before moving its label.");
    }

    private static (string State, System.Text.Json.JsonElement Metadata) Retained(Dimension dimension, ObjectId association, Transaction tr, Action cancel, bool positioning)
    {
        if (positioning && dimension is not (AlignedDimension or RotatedDimension) && dimension.Dimtmove != 2)
            throw new DomainException("UNSUPPORTED_DIMENSION_CONTENT", "Moving an associated radial or diameter label requires an existing effective DIMTMOVE of 2.");
        var snapshot = CadDimensionAssociation385.Capture(dimension, dimension.Database, tr, cancel);
        CadDimensionAssociation385.Need(snapshot.Association == association && snapshot.Active &&
            (dimension is not DiametricDimension || snapshot.Points.All(p => p.Snap == ObjectSnapModes.ModeQuad)),
            "A complete ordinary local association with matching measured endpoints is required.");
        CadDimensionAssociation385.MatchPoints(dimension, snapshot.Points);
        CadDimensionAssociation385.CheckCircleDiameter(dimension, snapshot, tr);
        var links = CadDimensionAssociation385.Connections(dimension, association, snapshot.Points, tr, cancel);
        CadDimensionAssociation385.VerifyConnections(links, "retained_dimension_edit");
        var display = Wire.Element(CadDimensionEditing341.ReadDisplay(dimension)).EnumerateObject()
            .Where(p => !positioning || p.Name is not ("automatic_text_position" or "text_movement")).ToDictionary(p => p.Name, p => p.Value);
        return (Wire.Element(new
        {
            snapshot.AssociationData,
            snapshot.Sources,
            snapshot.Containers,
            links,
            appearance = snapshot.Dimension.GetProperty("appearance"),
            format = CadDimensionFormatEditor.Read(dimension),
            display
        }).GetRawText(), snapshot.Metadata);
    }

    internal static void ApplyAssociated(Dimension dimension, EditSpec edit, ObjectId association, Transaction tr, Action cancel)
    {
        bool positioning = edit is SetDimensionTextPositionSpec;
        var before = Retained(dimension, association, tr, cancel, positioning);
        bool changesMovement = positioning && dimension.Dimtmove != 2;
        double measurement = dimension.Measurement;
        switch (edit)
        {
            case SetDimensionTextPositionSpec label: Apply(dimension, label, cancel, true, ordinaryAssociation: true); break;
            case SetDimensionLineSpec line: CadDimensionLineEditor.Apply(dimension, line, cancel, true, associated: true); break;
            case ReplaceDimensionTextSpec text: CadDimensionTextEditor.Apply(dimension, text, cancel, true, associated: true); break;
            default: throw new DomainException("INVALID_OPERATION_ORDER", "Unsupported associated dimension edit.");
        }
        var after = Retained(dimension, association, tr, cancel, positioning);
        bool metadataMatches = changesMovement
            ? CadDimensionDStyleXData349.TextMovementPreserved(before.Metadata, after.Metadata, cancel)
            : before.Metadata.GetRawText() == after.Metadata.GetRawText();
        if (!metadataMatches || !double.IsFinite(measurement) || !double.IsFinite(dimension.Measurement) ||
            Math.Abs(dimension.Measurement - measurement) > Math.Max(1e-7, Math.Abs(measurement) * 1e-9) ||
            after.State != before.State)
            throw new DomainException("NATIVE_DIMENSION_ASSOCIATION_MISMATCH", "Dimension editing changed the retained measurement, source, snap, metadata or format.");
    }

    internal static Action VerifyAfterClose(Dimension dimension, ObjectId association, Transaction tr, Action cancel)
    {
        var db = dimension.Database;
        var id = dimension.ObjectId;
        string Observe(Dimension d, Transaction transaction)
        {
            var snapshot = CadDimensionAssociation385.Capture(d, db, transaction, cancel);
            var position = d.TextPosition;
            return Wire.Element(new
            {
                snapshot.Token,
                position.X,
                position.Y,
                position.Z,
                d.UsingDefaultTextPosition,
                retained = Retained(d, association, transaction, cancel, false).State
            }).GetRawText();
        }
        var expected = Observe(dimension, tr);
        return () =>
        {
            using var final = db.TransactionManager.StartTransaction();
            using var binding = CadNativeDimensionBinding357.Bind((Entity)final.GetObject(id, OpenMode.ForRead));
            if (binding.Value is not Dimension current || Observe(current, final) != expected)
                throw new DomainException("NATIVE_DIMENSION_ASSOCIATION_MISMATCH", "Dimension or source links changed on close.");
        };
    }

    internal static void Apply(Entity entity, SetDimensionTextPositionSpec edit, Action cancel, bool regenerate, bool ordinaryAssociation = false)
    {
        cancel(); CheckSource(entity, ordinaryAssociation); var d = (Dimension)entity;
        Expected(d.TextPosition, edit);
        var definition = Wire.Element(DimensionGeometryReader.Definition(d));
        var measurement = d.Measurement; var style = d.DimensionStyle; var text = d.DimensionText; var rotation = d.TextRotation;
        // Explicit operation contract, not an implicit modification by text editing.
        if (d.Dimtmove != 2) d.Dimtmove = 2;
        var target = new Point3d(edit.Position.X, edit.Position.Y, 0);
        d.TextPosition = target;
        if (regenerate) d.RecomputeDimensionBlock(true);
        cancel();
        if (d.TextPosition.DistanceTo(target) > 1e-6 || d.UsingDefaultTextPosition || d.Dimtmove != 2 ||
           d.DimensionStyle != style || d.DimensionText != text || d.TextRotation != rotation ||
           !DimensionTextGeometry.SameDefinition(definition, Wire.Element(DimensionGeometryReader.Definition(d))) ||
           !double.IsFinite(d.Measurement) || Math.Abs(d.Measurement - measurement) > Math.Max(1e-7, Math.Abs(measurement) * 1e-9))
            throw new DomainException("NATIVE_DIMENSION_MISMATCH", "Text placement changed the measured definition or failed to retain the requested location.");
    }
}
