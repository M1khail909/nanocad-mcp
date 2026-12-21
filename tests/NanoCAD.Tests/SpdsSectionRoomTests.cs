using System.Text.Json.Nodes;
using NanoCAD.McpServer;

internal static class SpdsSectionRoomTests
{
    internal static async Task Run(Func<string, Func<Task>, Task> test)
    {
        await test("SPDS compact inspect output schema exposes room, section_mark and multilayer_note inventories", () =>
        {
            var reference = new JsonObject { ["type"] = "object" };
            var compact = TargetedReadSchema407.CompactEntityOutput(reference);
            var variants = compact["properties"]!["spds"]!["oneOf"]!.AsArray();
            var kinds = variants
                .Select(node => node?["properties"]?["kind"]?["const"]?.GetValue<string>())
                .Where(kind => !string.IsNullOrEmpty(kind))
                .ToHashSet(StringComparer.Ordinal);
            foreach (var expected in new[] { "room", "section_mark", "note" })
            {
                if (!kinds.Contains(expected))
                    throw new Exception($"Missing SPDS inventory schema kind '{expected}'.");
            }

            var room = variants.Single(node => node?["properties"]?["kind"]?["const"]?.GetValue<string>() == "room")!.AsObject();
            var roomProps = room["properties"]!.AsObject();
            foreach (var field in new[] { "number", "description", "floor", "finished_area", "bounds_wcs", "expected_spds_token" })
                if (!roomProps.ContainsKey(field))
                    throw new Exception($"SPDS room schema missing '{field}'.");

            var section = variants.Single(node => node?["properties"]?["kind"]?["const"]?.GetValue<string>() == "section_mark")!.AsObject();
            var sectionProps = section["properties"]!.AsObject();
            foreach (var field in new[] { "points", "direction", "length", "is_section", "bounds_wcs", "expected_spds_token" })
                if (!sectionProps.ContainsKey(field))
                    throw new Exception($"SPDS section_mark schema missing '{field}'.");

            var note = variants.Single(node => node?["properties"]?["kind"]?["const"]?.GetValue<string>() == "note")!.AsObject();
            var noteProps = SpdsSchema.MultilayerNoteInventory()["properties"]!.AsObject();
            if (note["properties"]!["multilayer"] == null || note["properties"]!["expected_spds_token"] == null) throw new Exception("Missing note details or edit token.");
            foreach (var field in new[] { "start", "end", "angle", "units" })
                if (!noteProps.ContainsKey(field))
                    throw new Exception($"SPDS multilayer_note schema missing '{field}'.");

            return Task.CompletedTask;
        });
    }
}
