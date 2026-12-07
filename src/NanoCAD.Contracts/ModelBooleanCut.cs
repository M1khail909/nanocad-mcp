using System.Text.Json;

namespace NanoCAD.Contracts;

public sealed record ModelBooleanCutSpec(string[] Targets, string TargetLast, string ToolLast)
    : EditSpec("add_model_boolean_cut", Targets);
public sealed record ModelBooleanCutChange(EntityRef target, EntityRef tool, EntityRef result, string feature_id,
    string first_body_id, string tool_body_id, string result_body_id, double volume_before, double volume_after);

public static partial class ModifyValidation
{
    private static ModelBooleanCutSpec ParseModelBooleanCut(JsonElement item, string path, string[] handles)
    {
        Shape(item, path, "operation", "handles", "expected_last_item_id", "expected_tool_last_item_id");
        if (handles.Length != 2) throw Invalid(path + ".handles", "Select two different bodies in target, tool order.");
        string Anchor(string field)
        {
            if (!Guid.TryParseExact(Text(item, field, path, 38), "B", out var id) || id == Guid.Empty)
                throw Invalid(path + "." + field, "Read the operand's last_item_id from inspect_model_history.");
            return id.ToString("B").ToUpperInvariant();
        }
        return new(handles, Anchor("expected_last_item_id"), Anchor("expected_tool_last_item_id"));
    }
}
