using System.Text.Json;
using NanoCAD.Contracts;
using NanoCAD.McpServer;

internal static class SpdsDimensionTests
{
    internal static async Task Run(Func<string, Func<Task>, Task> test)
    {
        await test("SPDS wall dimensions require one current dimensional edit in Model Space", () =>
        {
            var token = new string('A', 64);
            object Item(string parameter = "height", double value = 3200, object? allowTemplateDetach = null) => new
            {
                operation = SpdsDimensions.WallOperation, handles = new[] { "636" }, expected_spds_token = token,
                parameter, expected_value = 3000, value, allow_template_detach = allowTemplateDetach ?? false
            };
            ModifyArguments Parse(string space, params object[] operations) => ModifyValidation.Parse(Wire.Element(new
            {
                bridge_instance_id = Guid.NewGuid(), document_id = Guid.NewGuid(), operation_id = Guid.NewGuid(),
                expected_revision = "1", units = "Millimeters", target_space = space, operations
            }));
            static void Reject(Action action, string? code = null)
            {
                try { action(); }
                catch (DomainException error) when (code == null || error.Error.code == code) { return; }
                throw new Exception("The invalid wall edit was accepted.");
            }
            var edit = (SpdsDimensionEdit)Parse("model", Item()).Operations.Single();
            if (edit.Handle != "636" || edit.ExpectedSpdsToken != token || edit.ExpectedValue != 3000 || edit.Value != 3200 || edit.AllowTemplateDetach)
                throw new Exception("The guarded native dimensions did not round-trip.");
            if (!((SpdsDimensionEdit)Parse("model", Item(allowTemplateDetach: true)).Operations.Single()).AllowTemplateDetach)
                throw new Exception("Explicit template detach permission was discarded.");
            Reject(() => Parse("model", Item(allowTemplateDetach: "true")));
            Reject(() => Parse("model", Item("length")));
            Reject(() => Parse("model", Item(value: 0)));
            Reject(() => Parse("model", Item(value: SpdsDimensions.Maximum + 1)));
            Reject(() => Parse("model", Item(), Item("thickness", 300)), "INVALID_OPERATION_ORDER");
            Reject(() => Parse("paper", Item()), "OUT_OF_SCOPE");

            var tool = ToolCatalog.Tools.Single(tool => tool.Name == "nanocad.modify_entities");
            var schema = tool.InputSchema.GetProperty("properties").GetProperty("operations").GetProperty("items").GetProperty("oneOf");
            if (!schema.EnumerateArray().Any(branch => branch.GetProperty("properties").GetProperty("operation") is JsonElement operation &&
                    operation.TryGetProperty("const", out var name) && name.GetString() == SpdsDimensions.WallOperation))
                throw new Exception("Missing published native wall operation.");
            return Task.CompletedTask;
        });

        await test("SPDS stair dimensions accept width and tread depth, with zero permitted only for rise", () =>
        {
            ModifyArguments Parse(string parameter, double value) => ModifyValidation.Parse(Wire.Element(new
            {
                bridge_instance_id = Guid.NewGuid(), document_id = Guid.NewGuid(), operation_id = Guid.NewGuid(),
                expected_revision = "1", units = "Millimeters", target_space = "model",
                operations = new[] { new { operation = SpdsDimensions.StairOperation, handles = new[] { "12EB" },
                    expected_spds_token = new string('B', 64), parameter, expected_value = parameter == "step_count" ? 11 : 1200, value } }
            }));
            var edit = (SpdsDimensionEdit)Parse("height", 0).Operations.Single();
            if (edit.OperationName != SpdsDimensions.StairOperation || edit.Parameter != "height" || edit.Value != 0 ||
                ((SpdsDimensionEdit)Parse("width", 1250).Operations.Single()).Value != 1250 ||
                ((SpdsDimensionEdit)Parse("step_depth", 320).Operations.Single()).Value != 320 ||
                ((SpdsDimensionEdit)Parse("step_count", 12).Operations.Single()).Value != 12)
                throw new Exception("The stair writer lost the requested dimension.");
            foreach (var incorrect in new[] { ("thickness", 1250d), ("width", 0d), ("height", -1d), ("step_depth", 0d), ("step_count", 12.5d) })
            {
                try { Parse(incorrect.Item1, incorrect.Item2); }
                catch (DomainException) { continue; }
                throw new Exception("An invalid stair operation was accepted.");
            }
            return Task.CompletedTask;
        });

        await test("SPDS openings distinguish sill elevation from strictly positive width and height", () =>
        {
            ModifyArguments Parse(string parameter, double value) => ModifyValidation.Parse(Wire.Element(new
            {
                bridge_instance_id = Guid.NewGuid(), document_id = Guid.NewGuid(), operation_id = Guid.NewGuid(),
                expected_revision = "1", units = "Millimeters", target_space = "model",
                operations = new[] { new { operation = SpdsDimensions.OpeningOperation, handles = new[] { "40FF" },
                    expected_spds_token = new string('C', 64), parameter, expected_value = 900, value } }
            }));
            var edit = (SpdsDimensionEdit)Parse("sill_height", 0).Operations.Single();
            if (edit.OperationName != SpdsDimensions.OpeningOperation || edit.Parameter != "sill_height" || edit.Value != 0 ||
                ((SpdsDimensionEdit)Parse("height", 1100).Operations.Single()).Value != 1100 ||
                ((SpdsDimensionEdit)Parse("width", 1250).Operations.Single()).Value != 1250)
                throw new Exception("The opening dimensions did not round-trip.");
            foreach (var incorrect in new[] { ("width", 0d), ("height", 0d), ("sill_height", -1d) })
            {
                try { Parse(incorrect.Item1, incorrect.Item2); }
                catch (DomainException) { continue; }
                throw new Exception("An invalid opening operation was accepted.");
            }
            return Task.CompletedTask;
        });
    }
}
