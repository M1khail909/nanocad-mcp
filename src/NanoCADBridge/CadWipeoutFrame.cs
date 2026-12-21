using NanoCAD.Contracts;
using NanoCAD.Ipc;
using Application = HostMgd.ApplicationServices.Application;

namespace NanoCADBridge;

internal static class CadWipeoutFrame
{
    internal static short? Read()
    {
        try { return Application.GetSystemVariable("WIPEOUTFRAME") is short mode and >= 0 and <= 2 ? mode : null; }
        catch (Teigha.Runtime.Exception) { return null; }
    }

    internal static void Check(WipeoutFrameEdit edit)
    {
        if (Read() != edit.Expected)
            throw new DomainException("PRECONDITION_FAILED", "Read the current drawing's wipeout_frame before changing frame display.");
    }

    internal static Result Execute(WipeoutFrameEdit edit, DocumentState state, WriteJob job, ReadContext context)
    {
        Check(edit);
        job.CheckCancellation();
        job.BeginCommit();
        try
        {
            Application.SetSystemVariable("WIPEOUTFRAME", edit.Value);
            state.Document.Editor.Regen();
            if (Read() != edit.Value) throw new InvalidOperationException();
            var receipt = Result.Ok(job.OriginalRequestId,
                new ModifiedEntities(job.OperationId, "committed", false, [], [], [], [], "not_guaranteed"),
                context, $"Drawing-wide WIPEOUTFRAME changed from {edit.Expected} to {edit.Value}. All masks are affected.");
            job.RecordCommit(receipt);
            return receipt;
        }
        catch (Exception)
        {
            return job.Error("WRITE_OUTCOME_UNKNOWN", "Read wipeout_frame again before retrying.", "unknown", context);
        }
    }
}
