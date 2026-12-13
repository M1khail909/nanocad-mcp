using System.Text.Json;

namespace NanoCAD.Contracts;

public record ModelBooleanFeatureSpec(string Operation, string[] Targets, string TargetLast, string ToolLast)
    : EditSpec(Operation, Targets);
public sealed record ModelBooleanCutSpec(string[] Targets, string TargetLast, string ToolLast)
    : ModelBooleanFeatureSpec("add_model_boolean_cut", Targets, TargetLast, ToolLast);
public sealed record ModelBooleanCutChange(EntityRef target, EntityRef tool, EntityRef result, string feature_id,
    string first_body_id, string tool_body_id, string result_body_id, double volume_before, double volume_after);
public sealed record ModelBooleanFeatureChange(string operation, EntityRef target, EntityRef tool, EntityRef result, string feature_id,
    string first_body_id, string tool_body_id, string result_body_id, double volume_before, double tool_volume, double volume_after);

public static partial class ModifyValidation
{
    private static ModelBooleanFeatureSpec ParseModelBooleanFeature(JsonElement item, string path, string[] handles)
    {
        Shape(item, path, "operation", "handles", "expected_last_item_id", "expected_tool_last_item_id");
        if (handles.Length != 2) throw Invalid(path + ".handles", "Select two different bodies in target, tool order.");
        string Anchor(string field)
        {
            if (!Guid.TryParseExact(Text(item, field, path, 38), "B", out var id) || id == Guid.Empty)
                throw Invalid(path + "." + field, "Read the operand's last_item_id from inspect_model_history.");
            return id.ToString("B").ToUpperInvariant();
        }
        var first = Anchor("expected_last_item_id");
        var other = Anchor("expected_tool_last_item_id");
        string operation = Text(item, "operation", path);
        return operation == "add_model_boolean_cut"
            ? new ModelBooleanCutSpec(handles, first, other)
            : new ModelBooleanFeatureSpec(operation, handles, first, other);
    }
}
