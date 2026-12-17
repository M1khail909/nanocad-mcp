using System.ComponentModel;
using System.Reflection;
using Multicad.Architecture;
using NanoCAD.Contracts;
using NanoCAD.Ipc;
using Db = Teigha.DatabaseServices;

namespace NanoCADBridge;

internal static partial class CadSpdsDimensions
{
    private sealed record CatalogSnapshot(OpeningState opening, SpdsOpeningCatalogField[] fields, string[] unavailable_fields);
    private sealed record CatalogPreparation(CatalogSnapshot Before, QueryEnvelope? Bounds);

    private static readonly IReadOnlyDictionary<string, string> CatalogNames = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Template"] = "template_name",
        ["Floor"] = "floor",
        ["wallOpeningMark"] = "number",
        ["sPosition"] = "position",
        ["sFillType"] = "fill_type",
        ["sDesignation"] = "name",
        ["sNote"] = "note",
        ["Facade"] = "facade",
        ["sStandart"] = "designation",
        ["massa"] = "mass",
        ["rHfloor"] = "height_from_floor",
        ["Elevation"] = "elevation",
        ["Label"] = "label",
        ["rLength"] = "width",
        ["H1"] = "height",
        ["rS"] = "area",
        ["Representation"] = "representation",
        ["hh"] = "frame_offset",
        ["rDisp"] = "offset",
        ["l1"] = "frame_thickness",
        ["l2"] = "second_frame_thickness",
        ["ang"] = "opening_angle",
        ["Lch"] = "quarter_length",
        ["Hch"] = "quarter_width",
        ["sFloor"] = "floor_description",
        ["rLength1"] = "first_leaf_width",
        ["rLength2"] = "second_leaf_width",
        ["Producer"] = "manufacturer",
        ["Finishing"] = "finish",
        ["Handles"] = "handles",
        ["Lock"] = "lock",
        ["Closer"] = "closer",
        ["Hinges"] = "hinges",
        ["Threshold"] = "threshold",
        ["Ei"] = "fire_rating",
        ["Canvastype"] = "leaf_type",
        ["Acs"] = "access_control",
        ["Status"] = "procurement_status"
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
        internal static readonly MethodInfo StringChoices = Method(Descriptor, "GetStandardStringValues");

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
        if (parameter is "opening_angle" or "show_swing_radius" or "first_leaf_width" or "second_leaf_width" && opening.kind != "door" ||
            parameter is "frame_thickness" or "second_frame_thickness" or "quarter_length" or "quarter_width" && opening.kind != "window")
            return "SPDS_CATALOG_OPENING_KIND";
        if (parameter is "height_from_floor" or "floor" && opening.wall_handle != null) return "SPDS_CATALOG_LINKED_ELEVATION";
        if (parameter == "template_name" && opening.wall_handle != null) return "SPDS_CATALOG_LINKED_TEMPLATE";
        return OpeningBlockReason(opening, "catalog");
    }

    private static CatalogSnapshot ObserveCatalog(McPTWallObjectBase native, OpeningState opening, Action cancel) =>
        WithCatalog(native, properties =>
        {
            if (CatalogPropertyApi.Names.Invoke(properties, null) is not IEnumerable<string> names)
                throw new DomainException("SPDS_CATALOG_PROPERTIES_UNAVAILABLE", "The native catalog returned no enumerable property names.");
            var fields = new List<SpdsOpeningCatalogField>();
            var unavailable = new List<string>();
            var budget = new ModelInventoryBudget(cancel);
            foreach (string key in names.Where(key => !string.IsNullOrEmpty(key)).Distinct(StringComparer.Ordinal).OrderBy(key => key, StringComparer.Ordinal))
            {
                cancel();
                SpdsOpeningCatalogField? field;
                try { field = ReadCatalogField(properties, opening, key); }
                catch (Exception error) when (error is TargetInvocationException or NullReferenceException or InvalidCastException)
                {
                    field = null;
                }
                if (field == null) { budget.Add(key); unavailable.Add(key); continue; }
                budget.Add(field);
                fields.Add(field);
            }
            if (fields.Count == 0)
                throw new DomainException("SPDS_CATALOG_PROPERTIES_UNAVAILABLE", "The opening exposed no observable scalar catalog properties.");
            var snapshot = new CatalogSnapshot(opening, fields.ToArray(), unavailable.ToArray());
            SerializedCapacity357.Check(snapshot, Wire.PayloadBudget - 16384, cancel);
            return snapshot;
        });

    private static SpdsOpeningCatalogField? ReadCatalogField(object properties, OpeningState opening, string key)
    {
        if (CatalogPropertyApi.Property.Invoke(properties, [key]) is not PropertyDescriptor property) return null;
        var raw = CatalogPropertyApi.Read.Invoke(property, null);
        object? value = raw switch
        {
            string or bool => raw,
            byte or short or int or long or float or double => Convert.ToDouble(raw, System.Globalization.CultureInfo.InvariantCulture),
            _ => null
        };
        if (value == null || value is double d && !double.IsFinite(d)) return null;
        string kind = value is bool ? "boolean" : value is double ? "number" : "string";
        string label = property.DisplayName;
        string parameter = key == "hid" && label is "\u0420\u0430\u0434\u0438\u0443\u0441" or "Radius" ? "show_swing_radius" :
            CatalogNames.TryGetValue(key, out var known) ? known : "native:" + key;
        string? blocked = CatalogBlock(opening, parameter, kind, property.IsReadOnly);
        if (blocked == null && (kind == "number" ? property.PropertyType != typeof(double) : property.PropertyType != value.GetType()))
            blocked = "SPDS_CATALOG_FIELD_TYPE_CHANGED";
        string[] choices = key is "Template" or "Floor" or "ang" or "Label" &&
            CatalogPropertyApi.StringChoices.Invoke(property, null) is IEnumerable<string> options
            ? options.Distinct(StringComparer.Ordinal).ToArray() : [];
        if (parameter is "floor" or "template_name" && choices.Length == 0) blocked ??= "SPDS_CATALOG_CHOICES_UNAVAILABLE";
        return new(parameter, key, label, kind, value, blocked == null, blocked, choices);
    }

    private static (object? Data, string? Error) ReadCatalog(McPTWallObjectBase native, OpeningState opening, Action cancel)
    {
        if (Detached(opening.template_id)) return (null, null);
        try
        {
            var catalog = ObserveCatalog(native, opening, cancel);
            return (new { catalog.fields, catalog.unavailable_fields, expected_catalog_token = SpdsAxisLabels.Token(catalog) }, null);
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
        if (edit.Parameter is "floor" or "template_name" && !Equals(edit.ExpectedValue, edit.Value) &&
            !field.choices.Contains((string)edit.Value, StringComparer.Ordinal))
            throw new DomainException("SPDS_CATALOG_VALUE_NOT_OFFERED", "Choose a value offered by the native catalog for this opening.",
                false, new { choices = field.choices });
        if (edit.Parameter is "first_leaf_width" or "second_leaf_width")
        {
            double first = (double)CatalogField(catalog, "first_leaf_width").value;
            double second = (double)CatalogField(catalog, "second_leaf_width").value;
            if (!CatalogField(catalog, "first_leaf_width").editable || first <= 0 || second <= 0 ||
                !Near(first + second, opening.width) || (double)edit.Value >= opening.width)
                throw new DomainException("SPDS_CATALOG_LEAF_WIDTH_RANGE", "Both door leaves must have positive widths within the current opening width.",
                    false, new { opening_width = opening.width });
        }
        if (edit.Parameter == "quarter_length" && (double)edit.Value >= opening.width / 2 ||
            edit.Parameter == "quarter_width" && (double)edit.Value >= opening.length)
            throw new DomainException("SPDS_CATALOG_QUARTER_RANGE", "The quarter dimensions must fit within the observed opening geometry.",
                false, new { opening_width = opening.width, opening_depth = opening.length });
        return new(catalog, CadTargetedRead407.ReadBounds(entity, cancel));
    }

    private static void SetCatalogProperty(McPTWallObjectBase native, SpdsOpeningCatalogEdit edit, CatalogPreparation prepared)
    {
        var target = CatalogField(prepared.Before, edit.Parameter == "second_leaf_width" ? "first_leaf_width" : edit.Parameter);
        WithCatalog(native, properties =>
        {
            if (CatalogPropertyApi.Property.Invoke(properties, [target.native_key]) is not PropertyDescriptor property || property.IsReadOnly)
                throw new DomainException("SPDS_CATALOG_FIELD_NOT_EDITABLE", "The native catalog property is absent or read-only.");
            object value = edit.Parameter == "second_leaf_width" ? prepared.Before.opening.width - (double)edit.Value : edit.Value;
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
        if (changed && edit.Parameter == "template_name")
            return VerifyCatalogTemplate(before, after, edit, field);
        var observed = after.fields.ToDictionary(item => item.parameter, StringComparer.Ordinal);
        var expected = changed ? before.fields.Select(item =>
        {
            var requested = ExpectedCatalogField(item, edit, before.opening.width);
            if (!ReferenceEquals(item, requested) && requested.value is double target &&
                observed.TryGetValue(item.parameter, out var nativeField) && nativeField.value is double actual && Near(target, actual))
                return requested with { value = actual };
            return requested;
        }).ToArray() : before.fields;
        bool geometryMayChange = edit.Parameter is "opening_angle" or "show_swing_radius" or "frame_thickness" or "second_frame_thickness" or
            "quarter_length" or "quarter_width" or "first_leaf_width" or "second_leaf_width";
        bool boundsMatch = changed && geometryMayChange || CadTargetedRead407.ReadBounds(entity, cancel) == prepared.Bounds;
        var token = SpdsAxisLabels.Token(after);
        if (!boundsMatch || token != SpdsAxisLabels.Token(before with { fields = expected }))
        {
            var mismatches = ChangedFields(expected, after.fields);
            throw new DomainException("SPDS_CATALOG_READBACK_MISMATCH", "Native readback did not confirm the requested catalog value and retained opening.",
                false, new
                {
                    mismatches,
                    bounds_match = boundsMatch,
                    retained_opening = SpdsAxisLabels.Token(opening) == SpdsAxisLabels.Token(before.opening)
                });
        }
        string[] changedFields = ChangedFields(after.fields, before.fields);
        return new(opening.@ref, opening.kind, edit.Parameter, edit.ExpectedValue, field.value, token, changedFields);
    }

    private static SpdsOpeningCatalogChange VerifyCatalogTemplate(CatalogSnapshot before, CatalogSnapshot after,
        SpdsOpeningCatalogEdit edit, SpdsOpeningCatalogField field)
    {
        var current = after.opening;
        var retained = before.opening with { template_id = current.template_id, length = current.length, panel_position = current.panel_position };
        string[] retainedParameters = ["width", "height", "number", "position", "fill_type", "name", "note", "facade", "floor",
            "designation", "mass", "height_from_floor", "elevation", "representation", "label"];
        var values = after.fields.ToDictionary(item => item.parameter, item => item.value, StringComparer.Ordinal);
        string[] mismatches = before.fields.Where(item => retainedParameters.Contains(item.parameter)
            && (!values.TryGetValue(item.parameter, out var value) || !Equals(item.value, value))).Select(item => item.parameter).ToArray();
        bool retainedOpening = SpdsAxisLabels.Token(retained) == SpdsAxisLabels.Token(current);
        if (!Equals(field.value, edit.Value) || current.template_id == before.opening.template_id ||
            Detached(current.template_id) || current.length <= 0 || !retainedOpening || mismatches.Length != 0)
            throw new DomainException("SPDS_CATALOG_TEMPLATE_READBACK_MISMATCH",
                "The requested template and retained opening state could not be verified.", false,
                new { actual_name = field.value, native_template_id = TemplateId(current.template_id), retained_opening = retainedOpening, mismatches });
        var changed = ChangedFields(after.fields, before.fields).Concat(ChangedFields(before.fields, after.fields))
            .Distinct(StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal).ToArray();
        return new(current.@ref, current.kind, edit.Parameter, edit.ExpectedValue, field.value, SpdsAxisLabels.Token(after), changed);
    }

    private static SpdsOpeningCatalogField ExpectedCatalogField(SpdsOpeningCatalogField field, SpdsOpeningCatalogEdit edit, double width)
    {
        if (field.parameter == edit.Parameter || edit.Parameter == "height_from_floor" && field.parameter == "elevation" ||
            edit.Parameter == "floor" && field.parameter == "floor_description")
            return field with { value = edit.Value };
        if (field.parameter == "first_leaf_width" && edit.Parameter == "second_leaf_width" ||
            field.parameter == "second_leaf_width" && edit.Parameter == "first_leaf_width")
            return field with { value = width - (double)edit.Value };
        return field;
    }

    private static string[] ChangedFields(SpdsOpeningCatalogField[] fields, SpdsOpeningCatalogField[] compared)
    {
        var expected = compared.ToDictionary(field => field.parameter, SpdsAxisLabels.Token, StringComparer.Ordinal);
        return fields.Where(field => !expected.TryGetValue(field.parameter, out var token) || token != SpdsAxisLabels.Token(field))
            .Select(field => field.parameter).ToArray();
    }
}
