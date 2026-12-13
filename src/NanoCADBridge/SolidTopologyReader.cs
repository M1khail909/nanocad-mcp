using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using NanoCAD.Contracts;
using Teigha.DatabaseServices;
using Teigha.Geometry;
using Brep = Teigha.BoundaryRepresentation.Brep;
using BrepEntity = Teigha.BoundaryRepresentation.BrepEntity;
using Face = Teigha.BoundaryRepresentation.Face;
using Edge = Teigha.BoundaryRepresentation.Edge;
using Vertex = Teigha.BoundaryRepresentation.Vertex;

namespace NanoCADBridge;

internal static class SolidTopologyReader
{
    private sealed record FaceBounds(double[] min, double[] max);
    private sealed record FaceItem(string native_id, string surface_runtime_type, double? area, string? area_unavailable_reason, FaceBounds bounds, bool forward, string bounds_kind,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? analytic_surface);
    private sealed record EdgeItem(string native_id, string curve_runtime_type, double[]? start_vertex, double[]? end_vertex, bool forward, ModelEdgeReader.CircleGeometry? circle);
    public static object Read(Arguments args, DocumentState state, Transaction tx, ObjectId model, string instance, CancellationToken cancellation)
    {
        var db = state.Document.Database;
        long bits = unchecked((long)ulong.Parse(args.Handles![0], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        if (!db.TryGetObjectId(new Handle(bits), out var id) || id.IsNull || !id.IsValid) throw new DomainException("OBJECT_NOT_FOUND", "Solid not found.");
        if (id.IsErased || id.IsEffectivelyErased) throw new DomainException("OBJECT_ERASED", "Solid erased.");
        if (tx.GetObject(id, OpenMode.ForRead) is not Solid3d solid || solid.GetType() != typeof(Solid3d) || solid.OwnerId != model)
            throw new DomainException("OUT_OF_SCOPE", "Topology requires a top-level native Model Space Solid3d.");
        if (solid.IsNull) throw new DomainException("DEGENERATE_GEOMETRY", "Solid is empty.");
        if (args.RecognitionQuery is { } recognition)
            return Capture(solid, new EntityRef(instance, state.Id, solid.Handle.ToString()), cancellation, recognition: recognition);
        if (args.BoreQuery is { } bore)
            return Capture(solid, new EntityRef(instance, state.Id, solid.Handle.ToString()), cancellation, boreQuery: bore);
        if (args.BoreGroupQuery is { } group)
            return Capture(solid, new EntityRef(instance, state.Id, solid.Handle.ToString()), cancellation, boreGroup: group);
        if (args.FaceQuery is { DirectBrep: true } query)
            return Capture(solid, new EntityRef(instance, state.Id, solid.Handle.ToString()), cancellation, identifySurfaces: true, directQuery: query);
        if (args.EdgeQuery is { DirectBrep: true } edges)
            return Capture(solid, new EntityRef(instance, state.Id, solid.Handle.ToString()), cancellation, selectedFace: edges.BoundaryOfFaceId,
                selectedBoundaryEdges: new HashSet<string>(StringComparer.Ordinal), edgeQuery: edges);
        if (args.FaceQuery != null || args.EdgeQuery != null) return new { source_ref = new EntityRef(instance, state.Id, solid.Handle.ToString()) };
        return Capture(solid, new EntityRef(instance, state.Id, solid.Handle.ToString()), cancellation, identifySurfaces: true);
    }
    internal static object AttachNativeFaces(object topology, ObjectId id, DocumentState state, string instance, CancellationToken cancellation, bool faces, bool edges)
    {
        // MultiCAD face access can touch the host's model cache. Keep it outside
        // the Teigha ForRead transaction so abort/disposal cannot invalidate it.
        var merged = JsonNode.Parse(JsonSerializer.Serialize(topology, Wire.Json))!.AsObject();
        if (faces) merged["native_model_faces"] = JsonSerializer.SerializeToNode(ModelFaceReader.Capture(id, state, instance, cancellation), Wire.Json);
        if (edges) merged["native_model_edges"] = JsonSerializer.SerializeToNode(ModelEdgeReader.Capture(id, state, instance, cancellation), Wire.Json);
        return merged;
    }
    internal static object Capture(Solid3d solid, EntityRef source, CancellationToken cancellation, Action? checkCancel = null, bool identifySurfaces = false,
        string? selectedFace = null, ISet<string>? selectedBoundaryEdges = null, ModelFaceQuery? directQuery = null, ModelEdgeQuery? edgeQuery = null,
        Solid3d? residentSource = null, BoreQuery? boreQuery = null, BoreGroupQuery? boreGroup = null, SolidRecognitionQuery? recognition = null)
    {
        void Budget() { checkCancel?.Invoke(); cancellation.ThrowIfCancellationRequested(); }
        Budget();
        var inventoryBudget = new ModelInventoryBudget(Budget);
        var id = solid.ObjectId;
        // A clone has its own modification history. Compare its observed geometry under
        // the revision of the actual resident source that was just selected.
        if (residentSource != null && (!id.IsNull || residentSource.ObjectId.IsNull || residentSource.Handle.ToString() != source.handle))
            throw new DomainException("SUBENTITY_IDENTITY_UNAVAILABLE", "A detached comparison requires its current resident source.");
        int? changes;
        try { changes = (residentSource ?? solid).NumChanges; }
        catch (Teigha.Runtime.Exception e) when (e.ErrorStatus.ToString() is "NotImplemented" or "NotImplementedYet") { changes = null; }
        bool observeIncidence = changes is null or 0;
        var faceIncidence = observeIncidence ? new SortedDictionary<string, string[]>(StringComparer.Ordinal) : null;
        var arcWitnesses = observeIncidence ? new SortedDictionary<string, object>(StringComparer.Ordinal) : null;
        SubentityId Identity(BrepEntity entity, SubentityType kind)
        {
            var path = entity.SubentityPath; var parents = path.GetObjectIds();
            // Brep(Solid3d) on this host returns one null parent, even for valid
            // subentities. Bind to the explicitly opened source and require
            // the same live B-rep and its source throughout inspection.
            // A non-null foreign parent remains an error, as does an invalid ID.
            if (path.IsNull || parents.Length != 1 || (!parents[0].IsNull && parents[0] != id) || path.SubentId.Type != kind || path.SubentId.IndexPtr.ToInt64() <= 0)
                throw new DomainException("SUBENTITY_IDENTITY_UNAVAILABLE", "Native topology path does not identify this body and expected subentity kind.", false,
                    new { path_is_null = path.IsNull, parent_count = parents.Length, parent_matches = parents.Length == 1 && parents[0] == id, expected_kind = kind.ToString(), actual_kind = path.SubentId.Type.ToString() });
            return path.SubentId;
        }
        double[]? Point(Vertex? vertex)
        {
            using (vertex)
            {
                if (vertex == null || vertex.IsNull) return null;
                var p = vertex.Point; return new[] { Finite(p.X), Finite(p.Y), Finite(p.Z) };
            }
        }
        var faces = new List<FaceItem>(); var edges = new List<EdgeItem>();
        var measuredEdges = recognition == null ? null : new List<RecognitionEdge>();
        var measuredFaces = recognition == null ? null : new List<RecognitionFace>();
        var edgeBounds = new Dictionary<string, FaceBounds>(StringComparer.Ordinal);
        var edgeKinds = edgeQuery == null ? null : new Dictionary<string, string>(StringComparer.Ordinal);
        var queryEdges = directQuery == null ? null : new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var whole = solid.GeometricExtents;
        var wholeBounds = new FaceBounds(new[] { Finite(whole.MinPoint.X), Finite(whole.MinPoint.Y), Finite(whole.MinPoint.Z) }, new[] { Finite(whole.MaxPoint.X), Finite(whole.MaxPoint.Y), Finite(whole.MaxPoint.Z) });
        var faceIds = new HashSet<string>(StringComparer.Ordinal); var edgeIds = new HashSet<string>(StringComparer.Ordinal);
        FaceItem[] orderedFaces;
        EdgeItem[] orderedEdges;
        bool record, show;
        string token;
        using (var brep = new Brep(solid))
        {
            if (brep.IsNull) throw new DomainException("OBJECT_READ_FAILED", "B-rep is unavailable.");
            using var bore = boreQuery == null && boreGroup == null ? null : new CadSolidMeasurement409.BoreInspection(solid, Budget);
            foreach (Edge edge in brep.Edges)
                using (edge)
                {
                    Budget();
                    var subent = Identity(edge, SubentityType.Edge);
                    string key = subent.IndexPtr.ToInt64().ToString(CultureInfo.InvariantCulture);
                    if (!edgeIds.Add(key)) throw new DomainException("SUBENTITY_IDENTITY_UNAVAILABLE", "Duplicate native edge identity.");
                    var copy = solid.CopyEdge(subent);
                    if (recognition != null && copy != null && (!copy.ObjectId.IsNull || !copy.OwnerId.IsNull ||
                        copy.UnmanagedObject == IntPtr.Zero || copy.UnmanagedObject == solid.UnmanagedObject))
                    {
                        GC.SuppressFinalize(copy);
                        throw new DomainException("UNSAFE_NATIVE_CLONE", "A detached recognition edge could not be proved independent.");
                    }
                    using var transient = bore == null ? copy : null;
                    var retainedBounds = bore?.AddEdge(key, copy);
                    if (copy == null || !copy.ObjectId.IsNull || copy is not Curve)
                        throw new DomainException("SUBENTITY_IDENTITY_UNAVAILABLE", "Source body did not resolve the edge to an owned transient curve.");
                    measuredEdges?.Add(CadSolidMeasurement409.RecognitionBoundary(key, (Curve)copy));
                    edgeKinds?.Add(key, copy switch { Line => "line", Circle => "circle", Arc => "circular_arc", _ => "other" });
                    if (arcWitnesses != null && copy is Arc arc)
                    {
                        var mid = arc.GetPointAtParameter((arc.StartParam + arc.EndParam) / 2);
                        var witness = new
                        {
                            center = new[] { Finite(arc.Center.X), Finite(arc.Center.Y), Finite(arc.Center.Z) },
                            middle = new[] { Finite(mid.X), Finite(mid.Y), Finite(mid.Z) },
                            length = Finite(arc.Length)
                        };
                        inventoryBudget.Add(witness);
                        arcWitnesses.Add(key, witness);
                    }
                    var box = retainedBounds ?? copy.GeometricExtents; edgeBounds[key] = new(new[] { Finite(box.MinPoint.X), Finite(box.MinPoint.Y), Finite(box.MinPoint.Z) }, new[] { Finite(box.MaxPoint.X), Finite(box.MaxPoint.Y), Finite(box.MaxPoint.Z) });
                    using var curve = edge.Curve;
                    var circle = copy is Circle c ? new ModelEdgeReader.CircleGeometry(
                        [c.Center.X, c.Center.Y, c.Center.Z], [c.Normal.X, c.Normal.Y, c.Normal.Z], c.Radius) : null;
                    var observed = new EdgeItem(key, curve.GetType().FullName!, Point(edge.Vertex1), Point(edge.Vertex2), edge.IsOrientToCurve, circle);
                    inventoryBudget.Add(observed); edges.Add(observed); Budget();
                }
            foreach (Face face in brep.Faces)
            {
                bool retained = false;
                try
                {
                    Budget();
                    var subent = Identity(face, SubentityType.Face);
                    string key = subent.IndexPtr.ToInt64().ToString(CultureInfo.InvariantCulture);
                    if (!faceIds.Add(key)) throw new DomainException("SUBENTITY_IDENTITY_UNAVAILABLE", "Duplicate native face identity.");
                    using var surface = face.Surface;
                    bool planar = surface is Plane || surface is ExternalBoundedSurface external && external.IsPlane;
                    var measuredLoops = recognition == null ? null : new List<string[]>();
                    var boundary = new List<FaceBounds>();
                    var boundaryBudget = new ModelInventoryBudget(Budget);
                    bool collectBoundary = key == selectedFace && selectedBoundaryEdges != null;
                    string? analyticSurface = identifySurfaces ? IdentifySurface(surface, planar, directQuery != null) : null;
                    HashSet<string>? incident = null;
                    var sourceEdges = observeIncidence || bore != null ? new HashSet<string>(StringComparer.Ordinal) : null;
                    if (directQuery != null && (key == directQuery.AdjacentTo || analyticSurface == (directQuery.Surface == "plane" ? "plane" : "circular_cylinder")))
                    {
                        incident = new(StringComparer.Ordinal);
                        queryEdges!.Add(key, incident);
                    }
                    if (planar || collectBoundary || incident != null || sourceEdges != null || measuredLoops != null) foreach (Teigha.BoundaryRepresentation.BoundaryLoop loop in face.Loops)
                        using (loop)
                        {
                            var loopIds = measuredLoops == null ? null : new List<string>();
                            Budget(); foreach (Edge edge in loop.Edges) using (edge)
                            {
                                Budget();
                                var edgeKey = Identity(edge, SubentityType.Edge).IndexPtr.ToInt64().ToString(CultureInfo.InvariantCulture);
                                if (!edgeBounds.TryGetValue(edgeKey, out var box)) throw new DomainException("SUBENTITY_IDENTITY_UNAVAILABLE", "Face boundary edge does not belong to this B-rep.");
                                loopIds?.Add(edgeKey);
                                if (incident?.Add(edgeKey) == true) inventoryBudget.Add(edgeKey);
                                if (sourceEdges?.Add(edgeKey) == true && observeIncidence) inventoryBudget.Add(edgeKey);
                                if (collectBoundary) selectedBoundaryEdges!.Add(edgeKey);
                                if (planar) { boundaryBudget.Add(box); boundary.Add(box); }
                            }
                            measuredLoops?.Add(loopIds!.ToArray());
                        }
                    measuredFaces?.Add(CadSolidMeasurement409.RecognitionSupport(key, surface, planar, face.IsOrientToSurface, measuredLoops!.ToArray(), Budget));
                    if (observeIncidence) faceIncidence!.Add(key, sourceEdges!.OrderBy(e => e, StringComparer.Ordinal).ToArray());
                    // Planar extrema lie on the complete boundary. For a curved face,
                    // boundary extrema need not enclose interior bulges: report the
                    // conservative source-body box explicitly, never guessed extrema.
                    var bounds = boundary.Count > 0 ? new FaceBounds(Enumerable.Range(0, 3).Select(i => boundary.Min(x => { Budget(); return x.min[i]; })).ToArray(), Enumerable.Range(0, 3).Select(i => boundary.Max(x => { Budget(); return x.max[i]; })).ToArray()) : wholeBounds;
                    string boundsKind = boundary.Count > 0 ? "planar_boundary" : "body_conservative";
                    // Native face area and BrepEntity.BoundBlock are not implemented.
                    // Never create/dispose CopyFace BODY/SURFACE temporaries to read.
                    double? area = null;
                    var observed = new FaceItem(key, surface.GetType().FullName!, area, area == null ? "Native face area is unavailable; topology inspection does not copy database faces." : null, bounds, face.IsOrientToSurface, boundsKind, analyticSurface);
                    inventoryBudget.Add(observed); faces.Add(observed); Budget();
                    if (bore != null)
                    {
                        bore.AddFace(key, face, sourceEdges!);
                        retained = true;
                    }
                }
                finally { if (!retained) face.Dispose(); }
            }

            Budget();
            orderedFaces = faces.OrderBy(x => x.native_id, StringComparer.Ordinal).ToArray();
            orderedEdges = edges.OrderBy(x => x.native_id, StringComparer.Ordinal).ToArray();
            record = solid.RecordHistory;
            show = solid.ShowHistory;
            // The bore's extra incidence data must never change the original token.
            var tokenFaces = identifySurfaces ? orderedFaces.Select(face => face with { analytic_surface = null }).ToArray() : orderedFaces;
            Budget(); var serialized = JsonSerializer.SerializeToUtf8Bytes(new { source, faces = tokenFaces, edges = orderedEdges, record, show, changes, faceIncidence, arcWitnesses }, Wire.Json);
            if (serialized.LongLength > 8L * 1024 * 1024) throw new DomainException("RESPONSE_LIMIT_EXCEEDED", "Native solid topology snapshot exceeds the actual 8 MiB serialized byte budget.");
            token = Convert.ToHexString(SHA256.HashData(serialized)); Budget();
            if (boreGroup != null)
            {
                if (boreGroup.SnapshotToken != token)
                    throw new DomainException("STALE_TOPOLOGY", "Reacquire the bore group on this body's current snapshot.");
                foreach (var wall in boreGroup.FaceIds)
                {
                    Budget();
                    if (!faceIds.Contains(wall))
                        throw new DomainException("SUBENTITY_NOT_FOUND", "A selected bore wall does not belong to this B-rep.", false, new { face_id = wall });
                }
                return bore!.ReadGroup(source, token, boreGroup);
            }
            if (boreQuery != null)
            {
                if (boreQuery.SnapshotToken != token)
                    throw new DomainException("STALE_TOPOLOGY", "Reacquire the selected bore wall on this body's current snapshot.");
                if (!faceIds.Contains(boreQuery.FaceId))
                    throw new DomainException("SUBENTITY_NOT_FOUND", "The selected bore face does not belong to this B-rep.");
                return bore!.Read(source, token, boreQuery.FaceId);
            }
        }
        if (recognition != null)
        {
            if (recognition.SnapshotToken != null && recognition.SnapshotToken != token)
                throw new DomainException("STALE_TOPOLOGY", "Reacquire recognition candidates on the current solid.");
            var engine = new SolidRecognition(measuredFaces!, measuredEdges!, Tolerance.Global.EqualPoint, Tolerance.Global.EqualVector, Budget);
            return engine.Page(recognition, source, token, solid.Database.Insunits.ToString(),
                item => CadSolidMeasurement409.RecognitionWall(solid, item, recognition.MinimumWall, Budget));
        }
        if (edgeQuery != null)
        {
            if (edgeQuery.SnapshotToken != token)
                throw new DomainException("STALE_TOPOLOGY", "The selected face snapshot differs from the current source body. Reacquire its face and snapshot_token.");
            if (!faceIds.Contains(edgeQuery.BoundaryOfFaceId))
                throw new DomainException("SUBENTITY_NOT_FOUND", "The selected boundary face does not belong to this B-rep snapshot.");
            var matches = orderedEdges.Where(e => selectedBoundaryEdges!.Contains(e.native_id) &&
                (edgeQuery.Curve == null || edgeKinds![e.native_id] == edgeQuery.Curve)).ToArray();
            if (edgeQuery.StartIndex > matches.Length)
                throw new DomainException("INVALID_ARGUMENT", "start_index exceeds the number of matching boundary edges.");
            var page = matches.Skip(edgeQuery.StartIndex).Take(edgeQuery.PageSize).Select(e =>
            {
                Budget();
                var kind = edgeKinds![e.native_id];
                var support = e.circle;
                double? length = null;
                if (kind == "circle") length = Finite(2 * Math.PI * support!.radius);
                if (kind == "line" && e.start_vertex is { } a && e.end_vertex is { } b)
                    length = Finite(new Point3d(a[0], a[1], a[2]).DistanceTo(new Point3d(b[0], b[1], b[2])));
                if (kind == "circular_arc")
                {
                    // Only trimmed arcs on the requested page need additional geometry.
                    var edgeId = new SubentityId(SubentityType.Edge, new IntPtr(long.Parse(e.native_id, CultureInfo.InvariantCulture)));
                    using var copy = solid.CopyEdge(edgeId);
                    if (copy is not Arc arc || !arc.ObjectId.IsNull)
                        throw new DomainException("SUBENTITY_IDENTITY_UNAVAILABLE", "The source no longer resolves this boundary edge as a detached arc.");
                    support = new([Finite(arc.Center.X), Finite(arc.Center.Y), Finite(arc.Center.Z)],
                        [Finite(arc.Normal.X), Finite(arc.Normal.Y), Finite(arc.Normal.Z)], Finite(arc.Radius));
                    length = Finite(arc.Length);
                }
                return new { e.native_id, curve_type = kind, e.start_vertex, e.end_vertex, length, circular_support = support, bounds = edgeBounds[e.native_id] };
            }).ToArray();
            int next = edgeQuery.StartIndex + page.Length;
            return new
            {
                source_ref = source,
                identity_space = "brep",
                snapshot_token = token,
                native_change_count = changes,
                coordinate_system = "WCS",
                boundary_of_face_id = edgeQuery.BoundaryOfFaceId,
                curve = edgeQuery.Curve,
                boundary_edges = selectedBoundaryEdges!.Count,
                total_matches = matches.Length,
                start_index = edgeQuery.StartIndex,
                next_index = next < matches.Length ? (int?)next : null,
                complete = next == matches.Length,
                edges = page
            };
        }
        if (directQuery != null)
        {
            var edgeMap = queryEdges!;
            HashSet<string>? touching = null;
            if (directQuery.AdjacentTo != null && !edgeMap.TryGetValue(directQuery.AdjacentTo, out touching))
                throw new DomainException("SUBENTITY_NOT_FOUND", "The adjacency face does not belong to this B-rep snapshot.");
            var wanted = directQuery.Surface == "plane" ? "plane" : "circular_cylinder";
            var candidates = orderedFaces.Where(f => f.analytic_surface == wanted && (touching == null ||
                f.native_id != directQuery.AdjacentTo && edgeMap[f.native_id].Overlaps(touching))).Select(f => f.native_id).ToArray();
            return CadSolidMeasurement409.ReadDirectFacePage(solid, source, token, directQuery, candidates, edgeMap, Budget);
        }
        return new
        {
            source_ref = source,
            coordinate_system = "WCS",
            reference_scope = "bridge/document/revision/snapshot only; reacquire after edits or regeneration",
            snapshot_token = token,
            complete = true,
            record_history = record,
            show_history = show,
            faces = orderedFaces,
            edges = orderedEdges
        };
    }

    private static string? IdentifySurface(Teigha.Geometry.Surface surface, bool planar, bool requireClassification)
    {
        if (planar) return "plane";
        try
        {
            return surface is Cylinder || surface is ExternalBoundedSurface bounded && bounded.IsCylinder ? "circular_cylinder" : null;
        }
        catch (Teigha.Runtime.Exception error)
        {
            if (requireClassification)
                throw new DomainException("NATIVE_SURFACE_UNAVAILABLE", "A face could not be classified while resolving this direct selection.", false,
                    new { api_status = error.ErrorStatus.ToString() });
            return null;
        }
    }
    private static double Finite(double value) => double.IsFinite(value) ? value : throw new DomainException("OBJECT_READ_FAILED", "Non-finite native topology value.");
}
