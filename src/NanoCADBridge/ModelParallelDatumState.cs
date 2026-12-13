using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Multicad;
using Multicad.DatabaseServices;
using Multicad.Mc3D;
using NanoCAD.Contracts;
using G = Multicad.Geometry;
using static NanoCADBridge.ModelDatumPlaneState353;

namespace NanoCADBridge;

internal static class ModelParallelDatumState
{
    internal sealed record Face(McObjectId Id, DatumSupportPlane Geometry);
    internal sealed record Source(Face First, Face? Second, double? Separation, string Token);

    private static DatumSupportPlane Geometry(G.Plane3d plane)
    {
        var origin = plane.Origin;
        var normal = plane.Normal;
        return new([origin.X, origin.Y, origin.Z], [normal.X, normal.Y, normal.Z]);
    }

    internal static McObjectId SourceBody(WorkPlane plane)
    {
        if (plane.DefinitionType is not (WPLDefinitionType.MiddlePlane or WPLDefinitionType.PlaneNOffset)) return McObjectId.Null;
        var first = plane.GetDefinitionParams()?.FirstOrDefault();
        return first != null && !first.ID.IsNull && first.ID.IsFace ? first.ID.ParentId : McObjectId.Null;
    }

    private static Face ReadFace(Mc3dSolid body, McObjectId id, Action cancel)
    {
        cancel();
        Need(!id.IsNull && id.IsFace && id.ParentId == body.ID, "DATUM_SOURCE_SCOPE_MISMATCH",
            "The retained planar source must belong to the selected native part.");
        // Use the same WCS support and exact ID mode as ModelFaceReader.
        using var geometry = Service.GetFEVGeometry(id, FEVGeometryQueryMode.IdMatchExact |
            FEVGeometryQueryMode.CacheIgnore | FEVGeometryQueryMode.EnvelopeExact | FEVGeometryQueryMode.CacheLock);
        Need(geometry != null && geometry.GeometryType == G.EntityGeomType.kPlaneSegment, "UNSUPPORTED_FACE_TYPE",
            "A current native planar face is required. Reread the model face inventory.");
        using var plane = geometry.Plane;
        Need(plane != null, "DATUM_SOURCE_GEOMETRY_UNAVAILABLE", "The selected face has no current planar support.");
        return new(id, Geometry(plane));
    }

    private static Source Sources(Mc3dSolid body, McObjectId firstId, McObjectId secondId, Action cancel)
    {
        var first = ReadFace(body, firstId, cancel);
        var second = secondId.IsNull ? null : ReadFace(body, secondId, cancel);
        double? separation = null;
        if (second != null) separation = ModelParallelDatumGeometry.Separation(first.Geometry, second.Geometry);
        else ModelParallelDatumGeometry.Validate(first.Geometry);
        var snapshot = new
        {
            owner = Key(body.DbEntity.Document.ID),
            body = Key(body.ID),
            first = Key(first.Id),
            first_geometry = first.Geometry,
            second = Id(secondId),
            second_geometry = second?.Geometry
        };
        return new(first, second, separation, Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(snapshot, Wire.Json))));
    }

    internal static Source Select(Part part, ModelParallelDatumCreate edit, DocumentState state, string bridge, Action cancel)
    {
        var inventory = Wire.Element(ModelFaceReader.Capture(part.Representation, state, bridge, CancellationToken.None, cancel));
        Need(inventory.GetProperty("complete").GetBoolean() &&
            inventory.GetProperty("face_token").GetString() == edit.FaceToken &&
            inventory.GetProperty("body_mc_id").GetString() == Key(part.Body.ID), "STALE_TOPOLOGY",
            "Refresh this part's native face inventory before defining a dependent datum.");
        McObjectId ResolveFace(string id)
        {
            var matches = inventory.GetProperty("faces").EnumerateArray().Where(row =>
            {
                cancel();
                return string.Equals(row.GetProperty("model_face_id").GetString(), id, StringComparison.OrdinalIgnoreCase);
            }).ToArray();
            Need(matches.Length == 1, "SUBENTITY_NOT_FOUND", "The requested face is missing or ambiguous in the selected part.");
            long marker = long.Parse(matches[0].GetProperty("marker").GetString()!, CultureInfo.InvariantCulture);
            var face = McObjectId.FromGsMarker(part.Body.ID, marker);
            Need(!face.IsNull && face.GsMarker == marker && string.Equals(Key(face), id, StringComparison.OrdinalIgnoreCase),
                "OBJECT_IDENTITY_MISMATCH", "A selected face no longer resolves to its exact native identity.");
            return face;
        }
        return Sources(part.Body, ResolveFace(edit.FaceId), edit.SecondFaceId == null ? McObjectId.Null : ResolveFace(edit.SecondFaceId), cancel);
    }

    // Evaluating a new McGeomParam can emit host change notifications. Keep
    // admission and preview on the exact FEV inventory. Prepare the actual
    // native parameters once inside the command, after revision revalidation.
    internal static McGeomParam[] Prepare(Part part, Source source, ModelParallelDatumCreate edit, Action cancel)
    {
        // McGeomParam.Init is a point snap. A point on the infinite support
        // can coincide with a vertex or lie outside the trimmed face. Bind the
        // actual whole subentity by ID (IMcObjects.h, McGeometryParam::setId).
        // Check both detached arguments before registering any new WorkPlane.
        McGeomParam Bind(Face face)
        {
            cancel();
            var parameter = new McGeomParam { ID = face.Id };
            Need(!parameter.IsNull && parameter.ID == face.Id && parameter.ID.IsFace && parameter.ID.ParentId == part.Body.ID,
                "DATUM_SOURCE_SCOPE_MISMATCH", "The native parameter did not retain the selected planar face identity.");
            using var geometry = parameter.GetGeometry();
            Need(geometry != null && geometry.GeometryType == G.EntityGeomType.kPlaneSegment,
                "DATUM_SOURCE_GEOMETRY_UNAVAILABLE", "The native face reference has no current planar geometry.");
            using var support = geometry.Plane;
            Need(support != null, "DATUM_SOURCE_GEOMETRY_UNAVAILABLE", "The retained plane is unavailable.");
            var actual = Geometry(support);
            ModelParallelDatumGeometry.VerifyDistance(ModelParallelDatumGeometry.SignedDistance(face.Geometry, actual), 0);
            Need(actual.normal_wcs.Zip(face.Geometry.normal_wcs).All(pair => Requested(pair.First, pair.Second)),
                "DATUM_SOURCE_GEOMETRY_UNAVAILABLE", "The native parameter and the selected face have different oriented normals.");
            return parameter;
        }
        var first = Bind(source.First);
        var other = source.Second != null ? Bind(source.Second) : new McGeomParam { Param = edit.Offset!.Value };
        return [first, other];
    }

    internal static void Define(WorkPlane plane, Source source, McGeomParam[] parameters)
    {
        var mode = source.Second != null ? WPLDefinitionType.MiddlePlane : WPLDefinitionType.PlaneNOffset;
        Need(plane.SetDefinition(mode, parameters), "MODEL_UPDATE_FAILED",
            "The native dependent work plane definition was rejected.");
    }

    internal static ModelParallelDatumRelation? Relation(WorkPlane plane, Mc3dSolid body, Action cancel)
    {
        if (plane.DefinitionType is not (WPLDefinitionType.MiddlePlane or WPLDefinitionType.PlaneNOffset)) return null;
        bool middle = plane.DefinitionType == WPLDefinitionType.MiddlePlane;
        var bindings = plane.GetDefinitionParams()?.ToArray();
        Need(bindings != null, "DATUM_DEFINITION_UNAVAILABLE", "The native plane's original support references are unavailable.");
        // Document datums can also use other planes. Only claim a face-based
        // relationship for an exact face of this selected part.
        if (bindings.Length == 0 || bindings[0] == null || !bindings[0].ID.IsFace || bindings[0].ID.ParentId != body.ID) return null;
        Need(bindings.Length == 2 && bindings[1] != null, "DATUM_DEFINITION_UNAVAILABLE", "An expected native plane binding is missing.");
        if (middle && !bindings[1].ID.IsFace) return null;
        var source = Sources(body, bindings[0].ID, middle ? bindings[1].ID : McObjectId.Null, cancel);
        using var position = plane.Position;
        Need(position != null, "DATUM_DEFINITION_UNAVAILABLE", "The actual dependent plane is unavailable.");
        double distance = ModelParallelDatumGeometry.SignedDistance(source.First.Geometry, Geometry(position));
        if (source.Separation.HasValue) ModelParallelDatumGeometry.VerifyDistance(distance, source.Separation.Value / 2);
        return new(middle ? "middle_plane" : "face_offset", Key(body.ID), Key(source.First.Id), source.First.Geometry,
            source.Second == null ? null : Key(source.Second.Id), source.Second?.Geometry, distance, source.Separation, source.Token);
    }

    internal static void VerifyCreated(Snapshot datum, Source sources, ModelParallelDatumCreate edit)
    {
        var relation = datum.Read.parallel_relationship;
        Need(datum.Read.name == edit.Name && relation != null && relation.kind == edit.Kind &&
            relation.face_id == Key(sources.First.Id) && relation.second_face_id == (sources.Second == null ? null : Key(sources.Second.Id)) &&
            relation.source_token == sources.Token, "DATUM_DEFINITION_CHANGED",
            "The dependent plane did not retain its exact definition, source identities and original face geometry.");
        if (edit.Offset.HasValue) ModelParallelDatumGeometry.VerifyDistance(relation.signed_offset, edit.Offset.Value);
    }
}
