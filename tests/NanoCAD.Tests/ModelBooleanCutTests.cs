using NanoCAD.Contracts;

internal static class ModelBooleanCutTests
{
    internal static async Task Run(Func<string, Func<Task>, Task> test)
    {
        await test("parametric Boolean cut keeps operand order and independent history anchors in the request ledger", () =>
        {
            var bridge = Guid.NewGuid().ToString("D");
            var document = Guid.NewGuid().ToString("D");
            var operation = Guid.NewGuid().ToString("D");
            string targetLast = Guid.NewGuid().ToString("B"), toolLast = Guid.NewGuid().ToString("B");
            ModifyArguments Parse(string[] handles, string second) => ModifyValidation.Parse(Wire.Element(new
            {
                bridge_instance_id = bridge,
                document_id = document,
                operation_id = operation,
                expected_revision = "4",
                units = "Millimeters",
                operations = new[] { new { operation = "add_model_boolean_cut", handles, expected_last_item_id = targetLast, expected_tool_last_item_id = second } }
            }));
            var cut = Parse(["AD", "BE"], toolLast);
            if (cut.Operations.Single() is not ModelBooleanCutSpec spec || !spec.Handles.SequenceEqual(["AD", "BE"]) ||
                spec.TargetLast != targetLast.ToUpperInvariant() || spec.ToolLast != toolLast.ToUpperInvariant() || !WriteRecovery.NotGuaranteed(cut))
                throw new Exception("The two ordered operands and their individual native anchors must be retained.");
            if (cut.Fingerprint() == Parse(["BE", "AD"], toolLast).Fingerprint() ||
                cut.Fingerprint() == Parse(["AD", "BE"], Guid.NewGuid().ToString("B")).Fingerprint())
                throw new Exception("Reversed operands and changed cutter histories must have different write fingerprints.");
            foreach (var handles in new[] { new[] { "AD" }, new[] { "AD", "ad" } })
            {
                try { Parse(handles, toolLast); } catch (DomainException) { continue; }
                throw new Exception("A Boolean cut requires two distinct operands.");
            }
            return Task.CompletedTask;
        });
    }
}
