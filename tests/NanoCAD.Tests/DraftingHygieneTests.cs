using NanoCAD.Contracts;

internal static class DraftingHygieneTests
{
    internal static async Task Run(Func<string, Func<Task>, Task> test)
    {
        await test("drafting_hygiene validates arguments and detects zero-length, exact duplicates and collinear overlaps", () =>
        {
            var parsed = GeometryAnalysisValidation.Parse(Wire.Element(new
            {
                bridge_instance_id = Guid.NewGuid(),
                document_id = Guid.NewGuid(),
                expected_revision = "5",
                mode = DraftingHygiene.Mode,
                handles = new[] { "1A", "2B" },
                tolerance = 0.01,
                ignore_same_entity = false
            }));
            if (parsed.Mode != DraftingHygiene.Mode || parsed.DraftingHygiene is not { Tolerance: 0.01, IgnoreSameEntity: false })
                throw new Exception("drafting_hygiene arguments were not parsed accurately.");

            static void Reject(object payload)
            {
                try { GeometryAnalysisValidation.Parse(Wire.Element(payload)); }
                catch (DomainException) { return; }
                throw new Exception("Invalid drafting_hygiene payload was accepted.");
            }
            Reject(new { bridge_instance_id = Guid.NewGuid(), document_id = Guid.NewGuid(), expected_revision = "5", mode = DraftingHygiene.Mode, handles = new[] { "1A" }, tolerance = 0.0 });
            Reject(new { bridge_instance_id = Guid.NewGuid(), document_id = Guid.NewGuid(), expected_revision = "5", mode = DraftingHygiene.Mode, handles = new[] { "1A" }, unknown = 1 });

            var segments = new List<DraftingSegment>
            {
                // Exact duplicate (reversed direction, different layer)
                new("10", 0, "WALLS", 0, 0, 0, 1000, 0, 0),
                new("11", 0, "VISIBLE", 1000, 0, 0, 0, 0, 0),
                // Partial collinear overlap with 10 and 11 on [500, 1000]
                new("12", 0, "AXIS", 500, 0, 0, 1500, 0, 0),
                // Touching collinear endpoint at (1500, 0) -> NOT an overlap
                new("13", 0, "AXIS", 1500, 0, 0, 2000, 0, 0),
                // Parallel non-collinear (y = 5) -> NOT an overlap
                new("14", 0, "WALLS", 0, 5, 0, 1000, 5, 0),
                // Zero-length degenerate segment
                new("15", 0, "HATCH", 300, 200, 0, 300.0001, 200, 0)
            };

            var result = DraftingHygiene.Audit(segments, tolerance: 1e-3, ignoreSameEntity: true);
            if (result.ZeroLengthSegments.Length != 1 || result.ZeroLengthSegments[0].handle != "15")
                throw new Exception($"Expected 1 zero-length finding on handle 15, got {result.ZeroLengthSegments.Length}.");

            var exact = result.Overlaps.Where(o => o.kind == "exact_duplicate").ToArray();
            if (exact.Length != 1 || Math.Abs(exact[0].overlap_length - 1000.0) > 1e-6)
                throw new Exception($"Expected 1 exact_duplicate of length 1000, got {exact.Length}.");

            var partial = result.Overlaps.Where(o => o.kind == "collinear_overlap").ToArray();
            if (partial.Length != 2 || partial.Any(p => Math.Abs(p.overlap_length - 500.0) > 1e-6))
                throw new Exception($"Expected 2 collinear_overlap findings of length 500, got {partial.Length}.");

            if (result.Overlaps.Any(o => o.first_handle is "13" or "14" || o.second_handle is "13" or "14"))
                throw new Exception("Touching or parallel non-collinear segments were falsely reported as overlaps.");

            static void ExpectLimit(DraftingSegment[] input)
            {
                try { DraftingHygiene.Audit(input, ignoreSameEntity: false); }
                catch (DomainException e) when (e.Error.code == "RESULT_TOO_LARGE") { return; }
                throw new Exception("Unbounded audit.");
            }
            ExpectLimit(Enumerable.Repeat(segments[0], DraftingHygiene.MaxSegments + 1).ToArray());
            ExpectLimit(Enumerable.Repeat(segments[0], 50).ToArray());
            bool cancelled = false;
            try { DraftingHygiene.Audit(segments, cancel: () => throw new OperationCanceledException()); }
            catch (OperationCanceledException) { cancelled = true; }
            if (!cancelled) throw new Exception("Audit ignored cancellation.");
            return Task.CompletedTask;
        });
    }
}
