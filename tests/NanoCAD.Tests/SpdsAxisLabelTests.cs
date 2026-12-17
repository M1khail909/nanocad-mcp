using System.Text.Json;
using NanoCAD.Contracts;
using NanoCAD.McpServer;

internal static class SpdsAxisLabelTests
{
    internal static async Task Run(Func<string, Func<Task>, Task> test)
    {
        var token = new string('A', 64);
        object Labels(string direction, int axisIndex, int markerIndex, string label = "\u0411") => new
        {
            operation = SpdsAxisLabels.Operation,
            handles = new[] { "579" },
            expected_axis_token = token,
            direction,
            axis_index = axisIndex,
            marker_index = markerIndex,
            expected_label = "\u0410",
            label
        };
        ModifyArguments Parse(string space, params object[] operations) => ModifyValidation.Parse(Wire.Element(new
        {
            bridge_instance_id = Guid.NewGuid(),
            document_id = Guid.NewGuid(),
            operation_id = Guid.NewGuid(),
            expected_revision = "1",
            units = "Millimeters",
            target_space = space,
            operations
        }));
        void Reject(Action action, string? code = null)
        {
            try { action(); }
            catch (DomainException error) when (code == null || error.Error.code == code) { return; }
            throw new Exception("The invalid SPDS edit was accepted.");
        }

        await test("SPDS marker editing publishes a focused single-label operation", () =>
        {
            var edit = (SpdsAxisLabelEdit)Parse("model", Labels("y", 1, 0)).Operations.Single();
            if (edit.Handle != "579" || edit.Direction != "y" || edit.AxisIndex != 1 || edit.ExpectedLabel != "\u0410" || edit.Label != "\u0411")
                throw new Exception("Axis marker binding did not round-trip.");
            Reject(() => Parse("model", Labels("standalone", 1, 0)));
            Reject(() => Parse("model", Labels("x", 0, -1)));
            Reject(() => Parse("model", Labels("x", 0, 0, "\u0411\n\u0412")));
            Reject(() => Parse("paper", Labels("standalone", 0, 0)), "OUT_OF_SCOPE");
            Reject(() => Parse("model", Labels("x", 0, 0), Labels("x", 0, 1)), "INVALID_OPERATION_ORDER");

            var inspect = ToolCatalog.Tools.Single(tool => tool.Name == "nanocad.inspect_objects").InputSchema;
            if (!inspect.GetProperty("properties").GetProperty("sections").GetProperty("items").GetProperty("enum")
                .EnumerateArray().Any(section => section.GetString() == SpdsAxisLabels.InspectSection))
                throw new Exception("Missing native SPDS inspection route.");
            var modify = ToolCatalog.Tools.Single(tool => tool.Name == "nanocad.modify_entities").InputSchema;
            if (!modify.GetProperty("properties").GetProperty("operations").GetProperty("items").GetProperty("oneOf").EnumerateArray()
                .Any(branch => branch.GetProperty("properties").GetProperty("operation") is JsonElement operation &&
                    operation.TryGetProperty("const", out var name) && name.GetString() == SpdsAxisLabels.Operation))
                throw new Exception("Missing native SPDS edit route.");
            return Task.CompletedTask;
        });

        await test("SPDS marker editing preserves geometry and other markers and rejects stale text", () =>
        {
            SpdsAxisItem[] before = [new("x", 0, "linear", [5, 0, 5], true, false,
                [new(0, "\u0410", [0, 0, 0], 5), new(1, "\u04101", [0, 5, 0], 5)]),
                new("y", 0, "linear", [2, 0, 1], true, false, [new(0, "1", [1, 0, 0], 5)])];
            var edit = (SpdsAxisLabelEdit)Parse("model", Labels("x", 0, 0)).Operations[0];
            var after = SpdsAxisLabels.ExpectedAxes(before, edit);
            if (after[0].markers[0].label != "\u0411" || before[0].markers[0].label != "\u0410" ||
                after[0].markers[1] != before[0].markers[1] || after[0].geometry != before[0].geometry || after[1] != before[1] ||
                SpdsAxisLabels.Token(before) == SpdsAxisLabels.Token(after))
                throw new Exception("Unexpected marker or axis geometry change.");
            Reject(() => SpdsAxisLabels.ExpectedAxes(before, edit with { ExpectedLabel = "\u0411" }), "PRECONDITION_FAILED");
            Reject(() => SpdsAxisLabels.ExpectedAxes(before, edit with { MarkerIndex = 5 }), "SPDS_AXIS_MARKER_NOT_FOUND");
            var automatic = new[] { before[0] with { naming_mode = "automatic_from_start" },
                before[0] with { index = 1, naming_mode = "automatic_from_start" }, before[1] with { naming_mode = "automatic_from_end" } };
            Reject(() => SpdsAxisLabels.ExpectedAxes(automatic, edit), "SPDS_AUTOMATIC_NUMBERING");
            var manual = SpdsAxisLabels.ExpectedAxes(automatic, edit with { AllowManualNumbering = true });
            if (manual[0].naming_mode != "manual" || manual[0].markers[0].label != "\u0411" || manual[1].naming_mode != "manual" ||
                manual[1].markers != automatic[1].markers || manual[2] != automatic[2])
                throw new Exception("Manual numbering changed another direction or label.");
            return Task.CompletedTask;
        });

        await test("SPDS axis property edits distinguish visibility from rectangular grid pitch", () =>
        {
            object Property(string field, string direction, int index, object before, object after) => new
            {
                operation = SpdsAxisProperties.Operation,
                handles = new[] { "579" },
                expected_axis_token = token,
                direction,
                axis_index = index,
                parameter = field,
                expected_value = before,
                value = after
            };
            const string spacing = "spacing_from_previous";
            var edit = (SpdsAxisPropertyEdit)Parse("model", Property(spacing, "x", 1, 4800, 5400)).Operations.Single();
            if (edit.ExpectedValue is not 4800d || edit.Value is not 5400d ||
                ((SpdsAxisPropertyEdit)Parse("model", Property("back_markers_hidden", "standalone", 0, true, false)).Operations.Single()).Value
                    is not false)
                throw new Exception("Axis property values lost their native types.");
            Reject(() => Parse("model", Property(spacing, "x", 0, 4800, 5400)));
            Reject(() => Parse("model", Property(spacing, "angular", 1, 4800, 5400)));
            Reject(() => Parse("model", Property(spacing, "y", 1, 4800, 0)));
            Reject(() => Parse("model", Property("visible", "x", 1, "true", false)));
            Reject(() => Parse("model", Labels("x", 0, 0), Property(spacing, "x", 1, 4800, 5400)), "INVALID_OPERATION_ORDER");
            Reject(() => Parse("paper", Property("visible", "x", 1, true, false)), "OUT_OF_SCOPE");
            return Task.CompletedTask;
        });
    }
}
