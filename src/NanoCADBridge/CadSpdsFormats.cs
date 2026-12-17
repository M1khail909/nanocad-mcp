using System.Globalization;
using System.Runtime.CompilerServices;
using Multicad;
using Multicad.DatabaseServices;
using Multicad.Symbols;
using NanoCAD.Contracts;
using NanoCAD.Ipc;
using Db = Teigha.DatabaseServices;

namespace NanoCADBridge;

internal static class CadSpdsFormats
{
    private sealed record Snapshot(string kind, EntityRef @ref, string native_id, string native_document, string owner,
        string layer, string parent, string[] children, string[] reactors, string designation, bool centring_marks,
        string size, string format_type, int width, int height, int multiplicity, double template, bool horizontal,
        double[] origin, double[] direction, bool autonumber, bool first, bool start, int sheet, int sheet_count,
        string? sheet_text, string? sheet_count_text, bool zones, int first_zone, int last_zone,
        bool additional_fields, string? text_style, double dimension_scale, int print_area, string roughness);
    private sealed record Binding(Db.ObjectId Id, Db.ObjectId Model, Db.ObjectId Owner, Snapshot Expected);

    internal static bool Handles(ModifyArguments args) => args.Operations is [SpdsFormatEdit];

    private static Snapshot Observe(Db.Entity entity, McFormat format, DocumentState state, string instance, Action cancel)
    {
        cancel();
        var db = format.DbEntity;
        var origin = format.Origin;
        var direction = format.Direction;
        var result = new Snapshot("format", new(instance, state.Id, entity.Handle.ToString()), format.ID.ToString(),
            db.DocumentID.ToString(), entity.OwnerId.Handle.ToString(), entity.LayerId.Handle.ToString(), db.ParentId.ToString(),
            db.ChildrenIds.Select(id => id.ToString()).OrderBy(id => id, StringComparer.Ordinal).ToArray(), CadSpdsNative.ReactorHandles(entity),
            format.Name ?? "", format.CentringMarks, format.Format.ToString(), format.Type.ToString(), format.Width, format.Height,
            format.Multiplicity, format.Template, format.Horizontal, [origin.X, origin.Y, origin.Z], [direction.X, direction.Y, direction.Z],
            format.Autonum, format.First, format.Start, format.Sheet, format.SheetCount, format.SheetEx, format.SheetCountEx,
            format.Zones, format.FirstZone, format.LastZone, format.AdditionalFields, format.TextStyle, format.DimScale, format.PrintAreaIndex,
            format.Roughness.ToString());
        if (!double.IsFinite(result.template) || !double.IsFinite(result.dimension_scale) ||
            result.origin.Any(value => !double.IsFinite(value)) || result.direction.Any(value => !double.IsFinite(value)))
            throw new DomainException("SPDS_GEOMETRY_UNAVAILABLE", "The native sheet format reported invalid geometry or scale.");
        SerializedCapacity357.Check(result, Wire.PayloadBudget - 16384, cancel);
        return result;
    }

    internal static object Read(Db.Entity entity, McFormat native, DocumentState state, string instance, Action cancel)
    {
        var format = Observe(entity, native, state, instance, cancel);
        var editable = new List<string>();
        if (CanSetNumber(format, false)) editable.Add("sheet");
        if (CanSetNumber(format, true)) editable.Add("sheet_count");
        editable.AddRange(["centring_marks", "zones", "additional_fields"]);
        if (format.dimension_scale > 0 && format.dimension_scale <= SpdsDimensions.Maximum) editable.Add("dimension_scale");
        if (format.multiplicity == 1 && StandardDimensions(format.size) is { } standard && MatchesFormatDimensions(format, standard))
            editable.AddRange(["horizontal", "size"]);
        if (format.first_zone > 0 && format.last_zone >= format.first_zone) editable.Add("first_zone");
        return new
        {
            format.kind,
            format.@ref,
            format.designation,
            format.centring_marks,
            format.size,
            format.format_type,
            format.width,
            format.height,
            format.horizontal,
            format.origin,
            format.direction,
            format.autonumber,
            format.sheet,
            format.sheet_count,
            format.sheet_text,
            format.sheet_count_text,
            format.dimension_scale,
            format.zones,
            format.first_zone,
            format.last_zone,
            format.template,
            format.additional_fields,
            format.text_style,
            format.print_area,
            editable_parameters = editable,
            expected_format_token = SpdsAxisLabels.Token(format)
        };
    }

    private static bool CanSetNumber(Snapshot format, bool total)
    {
        var value = total ? format.sheet_count : format.sheet;
        var text = total ? format.sheet_count_text : format.sheet_text;
        return !format.autonumber && value >= 0 && (string.IsNullOrEmpty(text) || text == value.ToString(CultureInfo.InvariantCulture));
    }

    private static string NumberText(int number) => number == 0 ? "" : number.ToString(CultureInfo.InvariantCulture);

    private static (int Short, int Long)? StandardDimensions(string size) => size switch
    {
        "A0" => (841, 1189),
        "A1" => (594, 841),
        "A2" => (420, 594),
        "A3" => (297, 420),
        "A4" => (210, 297),
        _ => null
    };

    private static bool MatchesFormatDimensions(Snapshot format, (int Short, int Long) dimensions) =>
        format.width == (format.horizontal ? dimensions.Long : dimensions.Short) &&
        format.height == (format.horizontal ? dimensions.Short : dimensions.Long);

    internal static void Preflight(ModifyArguments args, DocumentState state, Db.Transaction tr, Action cancel)
    {
        CadSpdsNative.RequireRuntime();
        Prepare(args, state, tr, cancel);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Binding Prepare(ModifyArguments args, DocumentState state, Db.Transaction tr, Action cancel)
    {
        cancel();
        var edit = (SpdsFormatEdit)args.Operations[0];
        var (entity, owner) = CadSpdsNative.EditableEntity(tr, state, edit.Handle, args.TargetSpace);
        var table = (Db.BlockTable)tr.GetObject(state.Document.Database.BlockTableId, Db.OpenMode.ForRead);
        var model = table[Db.BlockTableRecord.ModelSpace];
        using var native = CadSpdsNative.Bind(entity, model, state, id => id.GetObjectOfType<McFormat>(), owner);
        var before = Observe(entity, native, state, args.BridgeId, cancel);
        object current = edit.Parameter switch
        {
            "sheet" => before.sheet,
            "sheet_count" => before.sheet_count,
            "centring_marks" => before.centring_marks,
            "horizontal" => before.horizontal,
            "zones" => before.zones,
            "additional_fields" => before.additional_fields,
            "dimension_scale" => before.dimension_scale,
            "first_zone" => before.first_zone,
            "size" => before.size,
            _ => throw new InvalidOperationException("Unsupported native format property.")
        };
        if (SpdsAxisLabels.Token(before) != edit.ExpectedFormatToken || !Equals(current, edit.ExpectedValue))
            throw new DomainException("PRECONDITION_FAILED", "The selected native format or its property changed. Inspect it again.");
        var expected = before;
        if (edit.Parameter is "sheet" or "sheet_count")
        {
            bool total = edit.Parameter == "sheet_count";
            int number = (int)edit.Value;
            if (!CanSetNumber(before, total))
                throw new DomainException("SPDS_FORMAT_SHEET_NUMBER_SCOPE", "Editing the sheet requires manual numbering and an ordinary numeric value.");
            int sheet = total ? before.sheet : number;
            int sheetCount = total ? number : before.sheet_count;
            if (sheetCount > 0 && sheet > sheetCount)
                throw new DomainException("SPDS_FORMAT_SHEET_COUNT", "The sheet number exceeds the current sheet count.");
            if (!Equals(current, number))
                expected = total ? before with { sheet_count = number, sheet_count_text = NumberText(number) }
                    : before with { sheet = number, sheet_text = NumberText(number) };
        }
        else if (edit.Parameter is "horizontal" or "size")
        {
            if (before.multiplicity != 1 || StandardDimensions(before.size) is not { } standard || !MatchesFormatDimensions(before, standard))
                throw new DomainException("SPDS_FORMAT_STANDARD_SIZE_SCOPE", "This edit requires an observed, single standard A0–A4 sheet.");
            if (!Equals(current, edit.Value))
            {
                string size = edit.Parameter == "size" ? (string)edit.Value : before.size;
                bool horizontal = edit.Parameter == "horizontal" ? (bool)edit.Value : before.horizontal;
                var (shortSide, longSide) = StandardDimensions(size)!.Value;
                expected = before with
                {
                    horizontal = horizontal,
                    size = size,
                    designation = edit.Parameter == "size" ? size : before.designation,
                    width = horizontal ? longSide : shortSide,
                    height = horizontal ? shortSide : longSide
                };
            }
        }
        else if (edit.Parameter == "first_zone")
        {
            long lastZone = (long)before.last_zone - before.first_zone + (int)edit.Value;
            if (before.first_zone <= 0 || before.last_zone < before.first_zone || lastZone > int.MaxValue)
                throw new DomainException("SPDS_FORMAT_ZONE_SCOPE", "The first zone requires an observed, representable zone range.");
            expected = before with { first_zone = (int)edit.Value, last_zone = (int)lastZone };
        }
        else expected = edit.Parameter switch
        {
            "centring_marks" => before with { centring_marks = (bool)edit.Value },
            "zones" => before with { zones = (bool)edit.Value },
            "additional_fields" => before with { additional_fields = (bool)edit.Value },
            "dimension_scale" => before with { dimension_scale = (double)edit.Value },
            _ => throw new InvalidOperationException("Unsupported native format property.")
        };
        return new(entity.ObjectId, model, owner, expected);
    }

    private static void SetNative(McFormat native, SpdsFormatEdit edit)
    {
        switch (edit.Parameter)
        {
            case "sheet":
                int sheet = (int)edit.Value;
                native.Sheet = sheet;
                if (sheet == 0) native.SheetEx = "";
                break;
            case "sheet_count":
                int count = (int)edit.Value;
                native.SheetCount = count;
                if (count == 0) native.SheetCountEx = "";
                break;
            case "centring_marks": native.CentringMarks = (bool)edit.Value; break;
            case "horizontal": native.Horizontal = (bool)edit.Value; break;
            case "zones": native.Zones = (bool)edit.Value; break;
            case "additional_fields": native.AdditionalFields = (bool)edit.Value; break;
            case "dimension_scale": native.DimScale = (double)edit.Value; break;
            case "first_zone": native.FirstZone = (int)edit.Value; break;
            case "size": native.Format = Enum.Parse<McFormat.FormatSize>((string)edit.Value); break;
            default: throw new InvalidOperationException("Unsupported native format property.");
        }
    }

    internal static Result Execute(ModifyArguments args, DocumentState state, WriteJob job, ReadContext context)
    {
        var edit = (SpdsFormatEdit)args.Operations[0];
        bool changed = !Equals(edit.Value, edit.ExpectedValue), started = false;
        Result Fail(Exception error)
        {
            if (job.CommittedResult is { } committed) return committed;
            var domain = (error as DomainException)?.Error;
            string cause = domain?.code ?? (error is OperationCanceledException ? "CANCELLED" : "SPDS_FORMAT_UPDATE_FAILED");
            return job.Error(started ? "WRITE_OUTCOME_UNKNOWN" : cause,
                started ? "Inspect the current native format before any further edit." : error.Message,
                started ? "unknown" : "not_started", context, new { cause, handle = edit.Handle, details = domain?.details }) with
            { warnings = started ? [WriteRecovery.Warning] : [] };
        }

        try
        {
            CadSpdsNative.RequireRuntime();
            var transactions = state.Document.Database.TransactionManager;
            Binding binding;
            using (var tr = transactions.StartTransaction()) binding = Prepare(args, state, tr, job.CheckCancellation);
            if (changed)
            {
                using var undo = new McUndoPoint(false);
                undo.Start();
                try
                {
                    using var tr = transactions.StartTransaction();
                    var entity = (Db.Entity)tr.GetObject(binding.Id, Db.OpenMode.ForRead);
                    using var native = CadSpdsNative.Bind(entity, binding.Model, state, id => id.GetObjectOfType<McFormat>(), binding.Owner);
                    job.CheckCancellation();
                    started = true;
                    native.TryModify((uint)McDbObject.ObjChangesType.Geom);
                    SetNative(native, edit);
                    if (!native.DbEntity.Update())
                        throw new DomainException("SPDS_FORMAT_UPDATE_FAILED", "The native format did not confirm regeneration.");
                    tr.Commit();
                }
                finally { undo.Stop(); }
            }
            job.CheckCancellation();
            job.BeginCommit();
            return NativePostCommandVerification422.Defer(job, () =>
            {
                using var tr = transactions.StartTransaction();
                var entity = (Db.Entity)tr.GetObject(binding.Id, Db.OpenMode.ForRead);
                using var native = CadSpdsNative.Bind(entity, binding.Model, state, id => id.GetObjectOfType<McFormat>(), binding.Owner);
                var after = Observe(entity, native, state, args.BridgeId, job.CheckCancellation);
                var token = SpdsAxisLabels.Token(after);
                var expected = binding.Expected;
                if (changed && edit.Parameter is "size" or "horizontal" or "zones" && after.last_zone >= expected.first_zone)
                    expected = expected with { last_zone = after.last_zone };
                if (token != SpdsAxisLabels.Token(expected))
                {
                    var observed = Wire.Element(after);
                    var fields = Wire.Element(expected).EnumerateObject().Where(field =>
                        field.Value.GetRawText() != observed.GetProperty(field.Name).GetRawText()).Select(field => field.Name).ToArray();
                    throw new DomainException("SPDS_FORMAT_READBACK_MISMATCH", "Native readback did not confirm the requested property and retained format data.",
                        false, new { changed_fields = fields });
                }
                var result = Result.Ok(job.OriginalRequestId, new ModifiedEntities(args.OperationId, "committed", false,
                    changed ? [after.@ref] : [], [], [], [], "not_guaranteed")
                {
                    spds_format_change = new(after.@ref, edit.Parameter, edit.ExpectedValue, edit.Value, token)
                }, context, WriteRecovery.Warning);
                job.RecordCommit(result);
                return result;
            }, Fail);
        }
        catch (Exception error) { return Fail(error); }
    }
}
