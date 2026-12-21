using System.Globalization;
using NanoCAD.Contracts;
using NanoCAD.Ipc;
using Teigha.DatabaseServices;

namespace NanoCADBridge;

internal static class CadDraftingHygiene
{
    internal static object Read(GeometryAnalysisArguments args, DocumentState state, Transaction transaction,
        ObjectId modelId, Action cancel)
    {
        var req = args.DraftingHygiene!;
        var segments = new List<DraftingSegment>();
        int skippedCurved = 0;

        foreach (string handle in args.Read.Handles!)
        {
            cancel();
            var bits = ulong.Parse(handle, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            if (!state.Document.Database.TryGetObjectId(new Handle(unchecked((long)bits)), out var id) || id.IsNull || !id.IsValid)
                throw new DomainException("OBJECT_NOT_FOUND", "Analysis handle was not found.", false, new { handle });
            if (id.IsErased || id.IsEffectivelyErased)
                throw new DomainException("OBJECT_ERASED", "Analysis object has been erased.", false, new { handle });
            var item = transaction.GetObject(id, OpenMode.ForRead);
            if (item is not Entity entity || entity.OwnerId != modelId)
                throw new DomainException("OUT_OF_SCOPE", "drafting_hygiene requires top-level Model Space Line or Polyline entities.", false, new { handle });
            string normHandle = Validation.NormalizeHandle(entity.Handle.ToString());
            string layer = entity.Layer ?? "";

            if (item is Line line)
            {
                DraftingHygiene.CheckSize(segments.Count + skippedCurved + 1);
                var p1 = line.StartPoint;
                var p2 = line.EndPoint;
                segments.Add(new(normHandle, 0, layer, p1.X, p1.Y, p1.Z, p2.X, p2.Y, p2.Z));
            }
            else if (item is Polyline polyline)
            {
                int n = polyline.NumberOfVertices;
                int segCount = polyline.Closed ? n : Math.Max(0, n - 1);
                DraftingHygiene.CheckSize(checked(segments.Count + skippedCurved + segCount));
                for (int i = 0; i < segCount; i++)
                {
                    cancel();
                    if (polyline.GetBulgeAt(i) != 0)
                    {
                        skippedCurved++;
                        continue;
                    }
                    var p1 = polyline.GetPoint3dAt(i);
                    var p2 = polyline.GetPoint3dAt((i + 1) % n);
                    segments.Add(new(normHandle, i, layer, p1.X, p1.Y, p1.Z, p2.X, p2.Y, p2.Z));
                }
            }
            else
            {
                throw new DomainException("UNSUPPORTED_ENTITY_TYPE", "drafting_hygiene supports native Line and lightweight Polyline entities.", false, new { handle });
            }
        }

        cancel();
        var audit = DraftingHygiene.Audit(segments, req.Tolerance, req.IgnoreSameEntity, cancel);
        var units = new { name = state.Document.Database.Insunits.ToString(), value = (int)state.Document.Database.Insunits };
        var result = new
        {
            mode = DraftingHygiene.Mode,
            coordinate_system = "WCS",
            units,
            tolerance = req.Tolerance,
            ignore_same_entity = req.IgnoreSameEntity,
            checked_entities = args.Read.Handles!.Length,
            checked_segments = segments.Count,
            skipped_curved_segments = skippedCurved,
            zero_length_count = audit.ZeroLengthSegments.Length,
            overlap_count = audit.Overlaps.Length,
            zero_length_segments = audit.ZeroLengthSegments,
            overlaps = audit.Overlaps
        };
        SerializedCapacity357.Check(result, Wire.PayloadBudget - 8192, cancel);
        return result;
    }
}
