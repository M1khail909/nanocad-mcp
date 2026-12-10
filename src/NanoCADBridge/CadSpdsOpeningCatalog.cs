using System.ComponentModel;
using System.Reflection;
using Multicad.Architecture;
using NanoCAD.Contracts;
using NanoCAD.Ipc;
using Db = Teigha.DatabaseServices;

namespace NanoCADBridge;

internal static partial class CadSpdsDimensions
{
    private sealed record CatalogSnapshot(OpeningState opening, SpdsOpeningCatalogField[] fields);
    private sealed record CatalogPreparation(CatalogSnapshot Before, QueryEnvelope? Bounds);

    private static readonly IReadOnlyDictionary<string, string> CatalogNames = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Template"] = "template_name", ["Floor"] = "floor", ["wallOpeningMark"] = "number", ["sPosition"] = "position",
        ["sFillType"] = "fill_type", ["sDesignation"] = "name", ["sNote"] = "note", ["Facade"] = "facade",
        ["sStandart"] = "designation", ["massa"] = "mass", ["rHfloor"] = "height_from_floor", ["Elevation"] = "elevation",
        ["Label"] = "label", ["rLength"] = "width", ["H1"] = "height", ["rS"] = "area",
        ["Representation"] = "representation", ["hh"] = "frame_offset", ["rDisp"] = "offset",
        ["l1"] = "frame_thickness", ["l2"] = "second_frame_thickness", ["ang"] = "opening_angle", ["hid"] = "show_swing_radius"
    };

    private static class CatalogPropertyApi
    {
        // Resolve the public MultiCAD methods on demand. Some installations load the mixed-mode
        // property provider after the bridge DLL, even when the architecture wrappers are already available.
        private static readonly Assembly Runtime = typeof(McPTWallObjectBase).Assembly;
        private static readonly Type SourceType = Runtime.GetType("Multicad.McPropertySource", throwOnError: true)!;
        private static readonly Type PropertiesType = Runtime.GetType("Multicad.McProperties", throwOnError: true)!;
        private static readonly Type PropertyKind = PropertiesType.GetNestedType("PropertyType") ??
            throw new TypeLoadException("MultiCAD property kind is unavailable.");
        internal static readonly object ObjectProperties = Enum.Parse(PropertyKind, "Object");
        internal static readonly MethodInfo Source = Method(SourceType, "GetPropertySource", typeof(object));
        internal static readonly MethodInfo Properties = Method(SourceType, "GetProperties", PropertyKind);
        internal static readonly MethodInfo Names = Method(PropertiesType, "GetNames");
        internal static readonly MethodInfo Property = Method(PropertiesType, "GetProperty", typeof(string));
        private static readonly Type Descriptor = Property.ReturnType;
        internal static readonly MethodInfo Read = Method(Descriptor, "GetValue");
        internal static readonly MethodInfo Write = Method(Descriptor, "SetValue", typeof(object));

        private static MethodInfo Method(Type owner, string name, params Type[] signature) =>
            owner.GetMethod(name, signature) ?? throw new MissingMethodException(owner.FullName, name);
    }

    private static T WithCatalog<T>(McPTWallObjectBase native, Func<object, T> action)
    {
        try
        {
            using var source = CatalogPropertyApi.Source.Invoke(null, [native]) as IDisposable;
            if (source == null || CatalogPropertyApi.Properties.Invoke(source, [CatalogPropertyApi.ObjectProperties]) is not { } properties)
                throw new DomainException("SPDS_CATALOG_PROPERTIES_UNAVAILABLE", "The native catalog property source is unavailable.");
            return action(properties);
        }
        catch (TargetInvocationException error)
        {
            throw new DomainException("SPDS_CATALOG_PROPERTY_API_FAILED", "The native catalog property source rejected the request.",
                false, new { error_type = error.InnerException?.GetType().Name });
        }
        catch (TypeInitializationException error) when (error.InnerException is TypeLoadException or MissingMethodException or ArgumentException)
        {
            throw new DomainException("SPDS_CATALOG_PROPERTIES_UNAVAILABLE", "The installed MultiCAD runtime does not expose the expected catalog property interface.");
        }
    }

    private static string? CatalogBlock(OpeningState opening, string parameter, string kind, bool readOnly)
    {
        if (readOnly) return "NATIVE_READ_ONLY";
        if (SpdsOpeningCatalog.ValueType(parameter) != kind) return "SPDS_CATALOG_WRITE_UNVERIFIED";
        if (parameter is "opening_angle" or "show_swing_radius" && opening.kind != "door" ||
            parameter is "frame_thickness" or "second_frame_thickness" && opening.kind != "window")
            return "SPDS_CATALOG_OPENING_KIND";
        if (parameter == "height_from_floor" && opening.wall_handle != null) return "SPDS_CATALOG_LINKED_ELEVATION";
        return OpeningBlockReason(opening, "catalog");
    }

    private static CatalogSnapshot ObserveCatalog(McPTWallObjectBase native, OpeningState opening, Action cancel) =>
        WithCatalog(native, properties =>
        {
            if (CatalogPropertyApi.Names.Invoke(properties, null) is not IEnumerable<string> names)
                throw new DomainException("SPDS_CATALOG_PROPERTIES_UNAVAILABLE", "The native catalog returned no enumerable property names.");
            var fields = new List<SpdsOpeningCatalogField>();
            var budget = new ModelInventoryBudget(cancel);
            foreach (string key in names.Distinct(StringComparer.Ordinal).OrderBy(key => key, StringComparer.Ordinal))
            {
                cancel();
                if (CatalogPropertyApi.Property.Invoke(properties, [key]) is not PropertyDescriptor property) continue;
                var raw = CatalogPropertyApi.Read.Invoke(property, null);
                object? value = raw switch
                {
                    string or bool => raw,
                    byte or short or int or long or float or double => Convert.ToDouble(raw, System.Globalization.CultureInfo.InvariantCulture),
                    _ => null
                };
                if (value == null || value is double d && !double.IsFinite(d)) continue;
                string kind = value is bool ? "boolean" : value is double ? "number" : "string";
                string parameter = CatalogNames.TryGetValue(key, out var known) ? known : "native:" + key;
                string? blocked = CatalogBlock(opening, parameter, kind, property.IsReadOnly);
                if (blocked == null && (kind == "number" ? property.PropertyType != typeof(double) : property.PropertyType != value.GetType()))
                    blocked = "SPDS_CATALOG_FIELD_TYPE_CHANGED";
                var field = new SpdsOpeningCatalogField(parameter, key, property.DisplayName, kind, value, blocked == null, blocked);
                budget.Add(field);
                fields.Add(field);
            }
            if (fields.Count == 0)
                throw new DomainException("SPDS_CATALOG_PROPERTIES_UNAVAILABLE", "The opening exposed no observable scalar catalog properties.");
            var snapshot = new CatalogSnapshot(opening, fields.ToArray());
            SerializedCapacity357.Check(snapshot, Wire.PayloadBudget - 16384, cancel);
            return snapshot;
        });

    private static (object? Data, string? Error) ReadCatalog(McPTWallObjectBase native, OpeningState opening, Action cancel)
    {
        if (Detached(opening.template_id)) return (null, null);
        try
        {
            var catalog = ObserveCatalog(native, opening, cancel);
            return (new { fields = catalog.fields, expected_catalog_token = SpdsAxisLabels.Token(catalog) }, null);
        }
        catch (DomainException error) when (error.Error.code is "SPDS_CATALOG_PROPERTIES_UNAVAILABLE" or "SPDS_CATALOG_PROPERTY_API_FAILED")
        {
            return (null, error.Error.code);
        }
    }

    private static SpdsOpeningCatalogField CatalogField(CatalogSnapshot catalog, string parameter) =>
        catalog.fields.SingleOrDefault(field => field.parameter == parameter) ??
        throw new DomainException("SPDS_CATALOG_FIELD_UNAVAILABLE", "The selected template does not expose this catalog field.");

    private static CatalogPreparation PrepareCatalog(McPTWallObjectBase native, OpeningState opening, Db.Entity entity,
        SpdsOpeningCatalogEdit edit, Action cancel)
    {
        if (Detached(opening.template_id))
            throw new DomainException("SPDS_CATALOG_TEMPLATE_REQUIRED", "Select an opening with an observed catalog template.");
        var catalog = ObserveCatalog(native, opening, cancel);
        var field = CatalogField(catalog, edit.Parameter);
        if (SpdsAxisLabels.Token(catalog) != edit.ExpectedCatalogToken || !Equals(field.value, edit.ExpectedValue))
            throw new DomainException("PRECONDITION_FAILED", "The catalog field or observed opening changed. Inspect it again.");
        if (!field.editable)
            throw new DomainException("SPDS_CATALOG_FIELD_NOT_EDITABLE", "The catalog field is outside the verified native write scope.",
                false, new { reason = field.blocked_reason });
        if (edit.Parameter == "height_from_floor" && catalog.fields.FirstOrDefault(item => item.parameter == "elevation") is { } elevation &&
            !Equals(elevation.value, field.value))
            throw new DomainException("SPDS_CATALOG_LINKED_ELEVATION", "The opening has a separate reference elevation.");
        return new(catalog, CadTargetedRead407.ReadBounds(entity, cancel));
    }

    private static void SetCatalogProperty(McPTWallObjectBase native, SpdsOpeningCatalogEdit edit, CatalogPreparation prepared)
    {
        var expected = CatalogField(prepared.Before, edit.Parameter);
        WithCatalog(native, properties =>
        {
            if (CatalogPropertyApi.Property.Invoke(properties, [expected.native_key]) is not PropertyDescriptor property || property.IsReadOnly)
                throw new DomainException("SPDS_CATALOG_FIELD_NOT_EDITABLE", "The native catalog property is absent or read-only.");
            object value = edit.Value;
            if (value is double && property.PropertyType != typeof(double))
                throw new DomainException("SPDS_CATALOG_FIELD_TYPE_CHANGED", "The native catalog field no longer has the verified numeric type.");
            CatalogPropertyApi.Write.Invoke(property, [value]);
            return true;
        });
    }

    private static SpdsOpeningCatalogChange VerifyCatalog(McPTWallObjectBase native, OpeningState opening, Db.Entity entity,
        SpdsOpeningCatalogEdit edit, CatalogPreparation prepared, bool changed, Action cancel)
    {
        var before = prepared.Before;
        var after = ObserveCatalog(native, opening, cancel);
        var field = CatalogField(after, edit.Parameter);
        var expected = before.fields.Select(item =>
            changed && (item.parameter == edit.Parameter || edit.Parameter == "height_from_floor" && item.parameter == "elevation")
                ? item with { value = edit.Value } : item).ToArray();
        bool geometryMayChange = edit.Parameter is "opening_angle" or "show_swing_radius" or "frame_thickness" or "second_frame_thickness";
        bool boundsMatch = changed && geometryMayChange || CadTargetedRead407.ReadBounds(entity, cancel) == prepared.Bounds;
        var token = SpdsAxisLabels.Token(after);
        if (!boundsMatch || token != SpdsAxisLabels.Token(before with { fields = expected }))
        {
            var mismatches = expected.Where(item => !after.fields.Contains(item)).Select(item => item.parameter).ToArray();
            throw new DomainException("SPDS_CATALOG_READBACK_MISMATCH", "Native readback did not confirm the requested catalog value and retained opening.",
                false, new { mismatches, bounds_match = boundsMatch,
                    retained_opening = SpdsAxisLabels.Token(opening) == SpdsAxisLabels.Token(before.opening) });
        }
        string[] changedFields = after.fields.Where(item => !before.fields.Contains(item)).Select(item => item.parameter).ToArray();
        return new(opening.@ref, opening.kind, edit.Parameter, edit.ExpectedValue, field.value, token, changedFields);
    }
}
