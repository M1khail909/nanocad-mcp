using NanoCAD.Contracts;

internal static class SpdsFormatTests
{
    internal static async Task Run(Func<string, Func<Task>, Task> test)
    {
        await test("SPDS formats accept typed properties in Paper space without accepting mixed writes", () =>
        {
            var token = new string('A', 64);
            object Item(string parameter, object before, object after) => new
            {
                operation = SpdsFormat.Operation,
                handles = new[] { "506" },
                expected_format_token = token,
                parameter,
                expected_value = before,
                value = after
            };
            ModifyArguments Parse(params object[] operations) => ModifyValidation.Parse(Wire.Element(new
            {
                bridge_instance_id = Guid.NewGuid(),
                document_id = Guid.NewGuid(),
                operation_id = Guid.NewGuid(),
                expected_revision = "1",
                units = "Millimeters",
                target_space = "paper",
                operations
            }));
            static void Reject(Action action, string? code = null)
            {
                try { action(); }
                catch (DomainException error) when (code == null || error.Error.code == code) { return; }
                throw new Exception("An invalid format edit was accepted.");
            }
            var marks = (SpdsFormatEdit)Parse(Item("centring_marks", false, true)).Operations.Single();
            var sheet = (SpdsFormatEdit)Parse(Item("sheet", 0, 7)).Operations.Single();
            var sheetCount = (SpdsFormatEdit)Parse(Item("sheet_count", 0, 12)).Operations.Single();
            var size = (SpdsFormatEdit)Parse(Item("size", "A4", "A3")).Operations.Single();
            var scale = (SpdsFormatEdit)Parse(Item("dimension_scale", 1, 2.5)).Operations.Single();
            var zone = (SpdsFormatEdit)Parse(Item("first_zone", 1, 2)).Operations.Single();
            if (marks.Value is not true || sheet.Value is not 7 || sheet.ExpectedFormatToken != token || sheetCount.Value is not 12 ||
                size.Value is not "A3" || scale.Value is not 2.5d || zone.Value is not 2 ||
                ((SpdsFormatEdit)Parse(Item("horizontal", false, true)).Operations.Single()).Value is not true)
                throw new Exception("Format properties lost their native types.");
            Reject(() => Parse(Item("centring_marks", "false", "true")));
            Reject(() => Parse(Item("sheet", 1, -2)));
            Reject(() => Parse(Item("sheet_count", 1, 2.5)));
            Reject(() => Parse(Item("first_zone", 1, 0)));
            Reject(() => Parse(Item("dimension_scale", 1, 0)));
            Reject(() => Parse(Item("size", "A4", "Custom")));
            Reject(() => Parse(Item("size", "A4", "A5")));
            Reject(() => Parse(Item("additional_fields", false, 1)));
            Reject(() => Parse(Item("sheet", 0, 7), Item("centring_marks", false, true)), "INVALID_OPERATION_ORDER");
            return Task.CompletedTask;
        });
    }
}
