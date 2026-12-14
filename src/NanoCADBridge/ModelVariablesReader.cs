using System.Globalization;
using System.Runtime.CompilerServices;
using NanoCAD.Contracts;
using Teigha.DatabaseServices;

namespace NanoCADBridge;

internal static class ModelVariablesReader
{
    public static object Read(Arguments args, DocumentState state, Transaction transaction, ObjectId modelId, string instance, CancellationToken cancellationToken, Action? cancel = null, bool reportMissingMetadata = false)
    {
        var loaded = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!loaded.Contains("mapimgd") || !loaded.Contains("MapiBaseTypes"))
            throw new DomainException("CAPABILITY_UNAVAILABLE", "MultiCAD runtime is not already loaded.");
        var bits = unchecked((long)ulong.Parse(args.Handles![0], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        if (!state.Document.Database.TryGetObjectId(new Handle(bits), out var id) || id.IsNull || !id.IsValid)
            throw new DomainException("OBJECT_NOT_FOUND", "The variable source body was not found.");
        if (id.IsErased || id.IsEffectivelyErased) throw new DomainException("OBJECT_ERASED", "The variable source body was erased.");
        if (transaction.GetObject(id, OpenMode.ForRead) is not Entity entity || entity.OwnerId != modelId)
            throw new DomainException("OUT_OF_SCOPE", "Variable source must be a top-level Model Space body.");
        return ReadMultiCad(state, bits, new EntityRef(instance, state.Id, args.Handles[0]), cancellationToken, cancel, args.VariableFeatureId, args.ImpactVariableId, reportMissingMetadata);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object ReadMultiCad(DocumentState state, long handle, EntityRef source, CancellationToken cancellationToken, Action? cancel, string? featureId, string? variableId, bool reportMissingMetadata)
    {
        void Budget()
        {
            cancel?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
        }
        var active = Multicad.DatabaseServices.McDocument.ActiveDocument;
        if (active == null || !state.Document.IsNamedDrawing || !string.Equals(Path.GetFullPath(active.Path), Path.GetFullPath(state.Document.Name), StringComparison.OrdinalIgnoreCase))
            throw new DomainException("DOCUMENT_CONTEXT_MISMATCH", "MultiCAD active document does not match the requested named DWG.");
        var bodyId = Multicad.McObjectId.FromHandle(handle, active.ID);
        var body = bodyId.GetObjectOfType<Multicad.Mc3D.Mc3dSolid>();
        if (body == null) throw new DomainException("UNSUPPORTED_ENTITY_TYPE", "Variable source is not a Mc3dSolid.");
        if (body.ID != bodyId) throw new DomainException("OBJECT_IDENTITY_MISMATCH", "MultiCAD returned a different body identity.");
        // SDK HelloMultiCAD/3dSheetMetal uses the solid's document: the
        // active drawing container need not own the MCS variable network.
        var document = body.DbEntity.Document;
        if (document == null) throw new DomainException("DOCUMENT_CONTEXT_MISMATCH", "The body owner document is unavailable.");
        using var manager = document.GetDocumentVariablesManager(Multicad.DatabaseServices.Constraints.Constraint2dNetType.MCS);
        if (manager == null) throw new DomainException("CAPABILITY_UNAVAILABLE", "The MCS variables manager is unavailable.");
        var ids = manager.GetAllVariables(); Budget();
        if (ids == null) throw new DomainException("VARIABLES_UNAVAILABLE", "The SDK did not return a variable inventory; no empty-inventory claim is made.");
        HashSet<Multicad.McObjectId>? relevant = null;
        var unknownConsumers = new List<string>();
        var impact = variableId == null ? null : new ModelVariableImpact(variableId, ids, body,
            manager.GetDependentOnVariables, manager.GetDependentOn3dObjects, manager.GetDependentOn2dConstraints, Budget);
        if (featureId != null)
        {
            var members = ModelInventoryBudget.History(body, Budget);
            if (!members.Any(member => string.Equals(member.ToString(), featureId, StringComparison.OrdinalIgnoreCase)))
                throw new DomainException("OBJECT_NOT_FOUND", "The selected feature is absent from the current part.");
            relevant = new();
            var upstream = new Dictionary<Multicad.McObjectId, List<Multicad.McObjectId>>();
            foreach (var variable in ids)
            {
                Budget();
                var owner = manager.GetVariableHostObjectId(variable);
                if (!owner.IsNull && string.Equals(owner.ToString(), featureId, StringComparison.OrdinalIgnoreCase)) relevant.Add(variable);
                var children = manager.GetDependentOnVariables(variable);
                if (children == null) { unknownConsumers.Add(variable.ToString()); continue; }
                foreach (var child in children)
                {
                    if (!upstream.TryGetValue(child, out var parents)) upstream[child] = parents = new();
                    parents.Add(variable);
                }
            }
            var pending = new Queue<Multicad.McObjectId>(relevant);
            while (pending.TryDequeue(out var child))
            {
                Budget();
                if (upstream.TryGetValue(child, out var parents))
                    foreach (var parent in parents) if (relevant.Add(parent)) pending.Enqueue(parent);
            }
        }
        string? Id(Multicad.McObjectId id) => id.IsNull ? null : id.ToString();
        string[]? References(List<Multicad.McObjectId>? values)
        {
            if (values == null) return null; // SDK null is unknown, not an empty dependency set.
            return values.Select(x => x.ToString()).ToArray();
        }
        var variables = new List<object>(); var bytes = new ModelInventoryBudget(Budget);
        var dimensions = new Dictionary<Multicad.McObjectId, IReadOnlyDictionary<Multicad.McObjectId, ModelSketchParameter411.UnitBinding>>();
        var featureBindings = new Dictionary<Multicad.McObjectId, Dictionary<Multicad.McObjectId, (string Role, string Unit, double Value)>>();
        var nativeHoleBindings = new Dictionary<Multicad.McObjectId, ModelHoleNativeControl.Binding>();
        var bindingNotes = new List<object>();
        var missing = new List<string>();
        foreach (var id in ids)
        {
            Budget();
            if (relevant != null && !relevant.Contains(id)) continue;
            ModelVariableImpact.Links? traced = null;
            if (impact != null && !impact.Reached.TryGetValue(id, out traced)) continue;
            var info = manager.GetVariableInfo(id);
            // The SDK allows GetVariableInfo to return null even for an ID just
            // enumerated by GetAllVariables. Only public observation can be partial.
            if (info == null)
            {
                string key = id.ToString();
                if (!reportMissingMetadata)
                    throw new DomainException("VARIABLES_UNAVAILABLE", "The current MCS inventory lacks variable metadata required to verify an edit.", false, new { variable_id = key });
                bytes.Add(key);
                missing.Add(key);
                continue;
            }
            bool available = manager.GetVariableValue(id, out double value);
            if (available && !double.IsFinite(value)) throw new DomainException("INVALID_GEOMETRY", "Variable value is non-finite.");
            var host = manager.GetVariableHostObjectId(id); string unit = "native_variable_units";
            if (!host.IsNull && !featureBindings.ContainsKey(host))
            {
                var bindings = new Dictionary<Multicad.McObjectId, (string Role, string Unit, double Value)>();
                try
                {
                    if (host.GetObjectOfType<Multicad.Mc3D.AssocScaleFeature>() is { } scale && !scale.ScaleParamVarID.IsNull)
                        bindings.Add(scale.ScaleParamVarID, ("scale_factor", "dimensionless", scale.AssocScale));
                    else if (host.GetObjectOfType<Multicad.Mc3D.ExtrudeFeature>() is { } extrusion && extrusion.HostSolidID == body.ID)
                    {
                        // Only active finite ends have a dimensional distance driver.
                        if (extrusion.Extent.ToString() == "Dist" && !extrusion.DistanceParamVarID.IsNull)
                            bindings.Add(extrusion.DistanceParamVarID, ("extrusion_distance", "Millimeters", extrusion.Distance));
                        if (extrusion.Extent2.ToString() == "Dist" && !extrusion.Distance2ParamVarID.IsNull)
                        {
                            var second = extrusion.Distance2ParamVarID;
                            if (bindings.ContainsKey(second)) bindings.Remove(second);
                            else bindings.Add(second, ("extrusion_distance2", "Millimeters", extrusion.Distance2));
                        }
                    }
                    else if (host.GetObjectOfType<Multicad.Mc3D.CircularPatternFeature>() is { } pattern &&
                             pattern.HostSolidID == body.ID && pattern.CountParamVarID != pattern.AngleParamVarID)
                    {
                        if (!pattern.CountParamVarID.IsNull)
                            bindings.Add(pattern.CountParamVarID, ("circular_count", "count", pattern.Size));
                        if (!pattern.AngleParamVarID.IsNull)
                            bindings.Add(pattern.AngleParamVarID, ("circular_angle", "degrees", pattern.Angle * 180 / Math.PI));
                    }
                    else if (host.GetObjectOfType<Multicad.Mc3D.ThicknessFeature>() is { } shell)
                        foreach (var binding in ModelShellParameter412.Observe(shell, Budget)) bindings.Add(binding.Variable, (binding.Role, binding.Unit, binding.Value));
                    else if (host.GetObjectOfType<Multicad.Mc3D.HoleFeature>() is { } hole)
                    {
                        foreach (var binding in ModelHoleParameter412.Observe(hole, Budget)) bindings.Add(binding.Variable, (binding.Role, binding.Unit, binding.Value));
                        foreach (var binding in ModelHoleNativeControl.Observe(hole, Budget, (variable, error) =>
                        {
                            var note = new { host_object_id = host.ToString(), variable_id = variable.ToString(), code = error.Error.code, reason = error.Message };
                            bytes.Add(note); bindingNotes.Add(note);
                        }))
                        {
                            if (bindings.ContainsKey(binding.Variable)) continue;
                            bindings.Add(binding.Variable, (binding.Role, binding.Unit, binding.Value));
                            nativeHoleBindings.Add(binding.Variable, binding);
                        }
                    }
                }
                catch (DomainException error)
                {
                    // A missing helper or unsupported role must not hide the
                    // readable owner network or disable unrelated families.
                    var note = new { host_object_id = host.ToString(), code = error.Error.code, reason = error.Message }; bytes.Add(note); bindingNotes.Add(note);
                }
                featureBindings.Add(host, bindings);
            }
            (string Role, string Unit, double Value)? typed = null;
            if (featureBindings.TryGetValue(host, out var known) && known.TryGetValue(id, out var control) && available && ModelParameterSnapshot.Near(control.Value, value)) typed = control;
            if (typed?.Role == "shell_thickness")
            {
                var note = new { host_object_id = host.ToString(), code = "SHELL_NAMED_FORMULA_UNAVAILABLE", reason = ModelShellParameter412.NamedFormulaUnavailableReason }; bytes.Add(note); bindingNotes.Add(note);
            }
            var taper = host.IsNull ? null : ModelTaperParameter412.Observe(host, id, document, Budget);
            if (taper != null && available && ModelParameterSnapshot.Near(taper.Degrees, value)) typed = (taper.Role, "degrees", taper.Degrees);
            ModelSketchParameter411.UnitBinding? dimension = null;
            if (info.Type.ToString().Split(',', StringSplitOptions.TrimEntries).Contains("Dim2DConstraint"))
            {
                if (!dimensions.TryGetValue(host, out var bindings)) { bindings = ModelSketchParameter411.ReadUnits(body, host, Budget); dimensions.Add(host, bindings); }
                bindings.TryGetValue(id, out dimension);
            }
            //215: RotateX/Y/Z variables store degrees but IsAngularValue is false.
            // Bind exact public IDs; names and the generic angular flag are insufficient.
            var rotation = host.IsNull ? null : host.GetObjectOfType<Multicad.Mc3D.AssocRotateFeature>();
            bool placementAngle = rotation != null && new[] { rotation.RotateXParamVarID, rotation.RotateYParamVarID, rotation.RotateZParamVarID }.Contains(id);
            if (dimension != null) unit = (int)state.Document.Database.Insunits == 4 ? "Millimeters" : "native_variable_units";
            else if (typed != null) unit = typed.Value.Unit == "Millimeters" && (int)state.Document.Database.Insunits != 4 ? "native_variable_units" : typed.Value.Unit;
            else if (placementAngle) unit = "degrees";
            else if (manager.IsAngularValue(id))
            {
                //194 native evidence: RevolveFeature.Angle=pi/2 while its MCS
                // variable expression/value are90. IsAngularValue is not a
                // radians guarantee for arbitrary native variables.
                var revolution = host.IsNull ? null : host.GetObjectOfType<Multicad.Mc3D.RevolveFeature>();
                var circular = host.IsNull ? null : host.GetObjectOfType<Multicad.Mc3D.CircularPatternFeature>();
                unit = (revolution != null && revolution.RotationAngleParamVarID == id) || (circular != null && circular.AngleParamVarID == id) ? "degrees" : "native_angular_units_unverified";
            }
            var observed = new
            {
                mc_id = id.ToString(),
                name = info.Name,
                type = info.Type.ToString(),
                expression = info.Expression,
                value = available ? (double?)value : null,
                value_available = available,
                value_unit = unit,
                host_object_id = Id(host),
                owner_kind = dimension != null ? "sketch_dimension" : typed != null ? "feature" : null,
                sketch_id = dimension?.SketchId,
                constraint_id = dimension?.ConstraintId,
                control_kind = dimension?.Kind ?? typed?.Role,
                native_control = typed?.Role == ModelHoleNativeControl.Role && nativeHoleBindings.TryGetValue(id, out var nativeHole) ? ModelHoleNativeControl.Observation(nativeHole) : null,
                downstream_variables = References(traced == null ? manager.GetDependentOnVariables(id) : traced.Variables),
                downstream_objects = References(traced == null ? manager.GetDependentOn3dObjects(id) : traced.Objects)
            };
            bytes.Add(observed); variables.Add(observed);
        }
        Budget();
        var result = new
        {
            network = "MCS",
            identity_scope = "bridge_document_revision",
            dependency_direction = "source_variable_to_direct_consumers",
            value_scope = "native_value_without_requested_recalculation_not_solver_validation",
            mc_document_id = document.ID.ToString(),
            source_ref = source,
            focused_feature_id = featureId,
            selected_metadata_complete = missing.Count == 0,
            unavailable_variable_ids = missing,
            unavailable_consumer_inventories = unknownConsumers,
            variables,
            parameter_binding_notes = bindingNotes
        };
        if (impact == null) return result;
        var focused = System.Text.Json.JsonSerializer.SerializeToNode(result, Wire.Json)!.AsObject();
        focused["parameter_impact"] = System.Text.Json.JsonSerializer.SerializeToNode(impact.Result, Wire.Json);
        return focused;
    }
}
