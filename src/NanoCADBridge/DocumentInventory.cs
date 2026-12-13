using Teigha.DatabaseServices;

namespace NanoCADBridge;

internal static class DocumentInventory
{
    // Verification metadata must not serialize one string per object into an IPC frame.
    internal static object Fingerprint(BlockTableRecord model, ObjectId? newAnchor = null)
    {
        IEnumerable<(long Handle, bool Anchor)> Active()
        {
            foreach (ObjectId id in model)
            {
                if (id.IsErased || id.IsEffectivelyErased) continue;
                yield return (id.Handle.Value, newAnchor.HasValue && id == newAnchor.Value);
            }
        }
        return RetainedHistoryChecks.Fingerprint(Active(), newAnchor.HasValue);
    }
}
