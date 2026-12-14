using System.Text.Json;
using Multicad;
using Multicad.DatabaseServices;
using Multicad.Mc3D;
using NanoCAD.Contracts;
using CurveSlot = NanoCADBridge.GuidedLoftState.Curve;
using Section = NanoCADBridge.GuidedLoftState.Section;
using EntityGeomType = Multicad.Geometry.EntityGeomType;
using Db = Teigha.DatabaseServices;

namespace NanoCADBridge;

internal sealed class ModelGuidedLoft
{
    readonly string _before;
    readonly string _after;
    readonly int? _rail;
    readonly McGeomParam[]? _replacement;
    readonly HashSet<string> _dependencies;
    readonly HashSet<McObjectId> _consumers;
    internal bool Rebind => _replacement != null;

    static string? Id(McObjectId id) => id.IsNull ? null : id.ToString();
    static Section Observe(SketchProfile? section, int index) => new(index,
        section == null ? null : Id(section.ID), section == null ? null : Id(section.ParentSketchID),
        section == null ? null : Id(section.HostSolidID), section?.DbEntity.Document?.ID.ToString());
    static CurveSlot? Observe(McGeomParam? curve) => curve == null || curve.ID.IsNull ? null :
        new(curve.ID.ToString(), curve.GSMarker, BitConverter.DoubleToInt64Bits(curve.Param), curve.Data);

    static HashSet<McObjectId> Links(LoftFeature feature, bool consumers, Action cancel)
    {
        var ids = consumers ? feature.GetAllDependent(false) : feature.GetDependsOn(false, false);
        if (ids == null)
            throw new DomainException("DEPENDENCY_INVENTORY_UNAVAILABLE", "The loft's native dependencies or consumers are unavailable.");
        ModelInventoryBudget.Ids(ids, cancel);
        return ids.ToHashSet();
    }

    internal static GuidedLoftState Read(LoftFeature feature, Action? cancel)
    {
        var budget = new ModelInventoryBudget(cancel);
        var sections = Enumerable.Range(0, feature.SectionsCount).Select(index =>
        {
            var section = Observe(feature.GetSection(index), index);
            budget.Add(section);
            return section;
        }).ToArray();
        var rails = Enumerable.Range(0, feature.GuideRailsCount).Select(index =>
        {
            budget.Add(index);
            return feature.GetGuideRailsParams(index)?.Select(p =>
            {
                var slot = Observe(p);
                budget.Add(slot);
                return slot;
            }).ToArray();
        }).ToArray();
        var mode = feature.LoftType;
        return new(feature.DbEntity.Document?.ID.ToString() ?? "", Id(feature.HostSolidID) ?? "",
            feature.ID.ToString(), mode.ToString(), feature.PartOperation.ToString(), feature.Closed,
            feature.FirstSectionCondition.ToString(), feature.LastSectionCondition.ToString(),
            !feature.IsSuppressed && !feature.IsBeyondEndOfPart && feature.Status.ToString() == "Ok",
            Id(feature.ProfileID), sections, mode == LoftType.WithCenterLine ? Observe(feature.Path) : null, rails);
    }

    internal ModelGuidedLoft(LoftFeature feature, McObjectId[] profiles, JsonElement definition,
        DocumentState state, Db.Transaction tx, Action cancel)
    {
        var observed = Read(feature, cancel);
        _rail = definition.TryGetProperty("guide_index", out var index) ? index.GetInt32() : null;
        bool pathChange = definition.TryGetProperty("path_handle", out var path);
        _before = definition.TryGetProperty("expected_loft_token", out var token) ? token.GetString()! : "";
        observed.CheckRequest(_before, definition.GetProperty("part_operation").GetString()!,
            profiles.Select(p => p.ToString()).ToArray(), pathChange, _rail);
        _dependencies = Links(feature, false, cancel).Select(id => id.ToString()).ToHashSet();
        _consumers = Links(feature, true, cancel);
        if (!observed.Inputs().All(_dependencies.Contains))
            throw new DomainException("DEPENDENCY_INVENTORY_UNAVAILABLE", "The loft's direct dependencies do not confirm all current sections and guide sources.");
        var desired = profiles.Select((id, i) =>
        {
            cancel();
            var section = id.GetObjectOfType<SketchProfile>();
            if (section == null || section.ID != id || section.HostSolidID != feature.HostSolidID ||
                section.ParentSketchID.GetObjectOfType<PlanarSketch>() is not { } sketch ||
                sketch.HostSolidID != feature.HostSolidID || sketch.ID != section.ParentSketchID ||
                sketch.DbEntity.Document?.ID != feature.DbEntity.Document?.ID)
                throw new DomainException("PROFILE_OWNERSHIP_MISMATCH", "Guided loft profiles and parent sketches must belong to the selected part.");
            if (observed.Sections[i].profile_id != id.ToString())
            {
                var dependencies = section.GetAllDependsOn(false);
                if (dependencies == null)
                    throw new DomainException("DEPENDENCY_INVENTORY_UNAVAILABLE", "The proposed profile's dependency chain is unavailable.");
                ModelInventoryBudget.Ids(dependencies, cancel);
                if (dependencies.Contains(feature.ID))
                    throw new DomainException("DEPENDENCY_CYCLE", "A replacement profile must be independent of the loft being edited.");
            }
            return Observe(section, i);
        }).ToArray();
        var expected = observed with { Sections = desired, BaseProfile = desired[0].profile_id };
        if (pathChange || _rail.HasValue)
        {
            string[] handles = pathChange ? [path.GetString()!] :
                definition.GetProperty("guide_curve_handles").EnumerateArray().Select(h => h.GetString()!).ToArray();
            var ids = ModelSweepFactory.ResolvePaths(handles.Select(Validation.NormalizeHandle).ToArray(), state, tx);
            var old = _rail is int slot ? feature.GetGuideRailsParams(slot) : new List<McGeomParam> { feature.Path };
            if (old == null || old.Count == 0 || old.Any(p => p == null || p.ID.IsNull))
                throw new DomainException("NATIVE_PATH_STATE_UNAVAILABLE", "The current guided loft binding is unavailable.");
            if (!old.Select(p => p.ID).SequenceEqual(ids))
            {
                var incoming = ids.Select(id => id.ToString()).ToHashSet();
                if (incoming.Count != ids.Length ||
                    observed.Rails.Where((_, i) => i != _rail).SelectMany(r => r!).Any(p => incoming.Contains(p!.Id)))
                    throw new DomainException("INVALID_ARGUMENT", "Use distinct curves without borrowing an existing neighboring rail.");
                var prior = old.ToLookup(p => p.ID);
                _replacement = ids.Select(id =>
                {
                    cancel();
                    if (id.GetObjectOfType<Multicad.DatabaseServices.StandardObjects.DbGeometry>() is not { } curve ||
                        curve.ID != id || curve.DbEntity.Document?.ID != feature.DbEntity.Document?.ID)
                        throw new DomainException("OBJECT_IDENTITY_MISMATCH", "A replacement must resolve to the same native drawing curve in the loft's document.");
                    var retained = prior[id].ToArray();
                    if (retained.Length > 1)
                        throw new DomainException("NATIVE_PATH_STATE_UNAVAILABLE", "A reused curve has multiple ambiguous source slots.");
                    var reference = retained.Length == 1 ? (McGeomParam)retained[0].Clone() : new McGeomParam { ID = id };
                    if (reference.ID != id || retained.Length == 1 && Observe(reference) != Observe(retained[0]))
                        throw new DomainException("NATIVE_PATH_STATE_UNAVAILABLE", "The reused curve did not retain its geometric reference.");
                    using var geometry = reference.GetGeometry();
                    if (geometry == null || (geometry.GeometryType & EntityGeomType.kCurveEntities) == 0)
                        throw new DomainException("INVALID_GEOMETRY", "The proposed loft reference must resolve to an actual native curve.");
                    return reference;
                }).ToArray();
                if (_rail is int changed)
                {
                    var rails = observed.Rails.ToArray();
                    rails[changed] = _replacement.Select(Observe).ToArray();
                    expected = expected with { Rails = rails };
                }
                else expected = expected with { Path = Observe(_replacement.Single()) };
            }
        }
        _after = expected.Token() ?? throw new DomainException("MODEL_STATE_UNAVAILABLE", "Incomplete guided loft target bindings.");
        _dependencies.ExceptWith(observed.Inputs());
        _dependencies.UnionWith(expected.Inputs());
    }

    internal void CheckCurrent(LoftFeature feature, Action cancel)
    {
        if (!_before.Equals(Read(feature, cancel).Token(), StringComparison.OrdinalIgnoreCase))
            throw new DomainException("PRECONDITION_FAILED", "The loft or its retained bindings changed before the edit.");
    }

    internal void Apply(LoftFeature feature)
    {
        if (_replacement == null) return;
        if (_rail is int index)
        {
            // 3DCore.h SetGuideRailsParams appends outside the range and removes on an empty chain.
            if (index < 0 || index >= feature.GuideRailsCount || _replacement.Length == 0 ||
                !feature.SetGuideRailsParams(index, _replacement))
                throw new DomainException("MODEL_UPDATE_FAILED", "The loft rejected the selected guide rail replacement.");
        }
        else feature.Path = _replacement.Single();
    }

    internal void Verify(LoftFeature feature, Action cancel)
    {
        var actual = Read(feature, cancel);
        if (actual.Token() != _after)
            throw new DomainException("MODEL_UPDATE_FAILED", "The loft changed mode, end conditions, section owners or ordered curve bindings.");
        if (!_dependencies.SetEquals(Links(feature, false, cancel).Select(id => id.ToString())) ||
            !_consumers.SetEquals(Links(feature, true, cancel)))
            throw new DomainException("MODEL_UPDATE_FAILED", "The rebuilt loft lost an expected source or changed an unrelated dependency or consumer.");
    }
}
