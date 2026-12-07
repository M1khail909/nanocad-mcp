using System.Runtime.InteropServices;
using Multicad.Mc3D;
using NanoCAD.Contracts;

namespace NanoCADBridge;

internal static class NativeSectionFrontLine
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private delegate int ReadPath(string owner, string section, [Out] double[]? coordinates, int capacityPoints, out int requiredPoints);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private delegate int WritePath(string owner, string section, [In] double[] coordinates, int pointCount);

    private static readonly Lazy<ReadPath> Reader = new(() => NativeModelHistory421.SectionFrontExport<ReadPath>("NanoCAD_ReadSectionFrontLine"));
    private static readonly Lazy<WritePath> Writer = new(() => NativeModelHistory421.SectionFrontExport<WritePath>("NanoCAD_SetSectionFrontLine"));

    internal static void RequireWriter()
    {
        _ = Reader.Value;
        _ = Writer.Value;
    }

    private static void Check(int status, string action)
    {
        if (status != 0)
            throw new DomainException("SECTION_FRONT_LINE_UNAVAILABLE", $"Native Section {action} failed (HRESULT 0x{status:X8}).");
    }

    internal static double[][] Read(Section section)
    {
        string owner = section.DbEntity.DocumentID.ToString(), id = section.ID.ToString();
        Check(Reader.Value(owner, id, null, 0, out int count), "front-line inspection");
        if (count == 0) return [];
        // Each JSON XYZ tuple needs at least eight bytes even with single-digit coordinates.
        if (count < 0 || 8L * count > Wire.PayloadBudget)
            throw new DomainException("RESPONSE_LIMIT_EXCEEDED", "The native section front line exceeds the response budget.");
        var values = new double[checked(count * 3)];
        Check(Reader.Value(owner, id, values, count, out int actual), "front-line read");
        if (count != actual) throw new DomainException("MODEL_STATE_UNAVAILABLE", "The native section front line changed during inspection.");
        var points = new double[count][];
        for (int i = 0; i < count; i++) points[i] = [values[i * 3], values[i * 3 + 1], values[i * 3 + 2]];
        return points;
    }

    internal static void Set(Section section, Point3[] points)
    {
        var values = new double[checked(points.Length * 3)];
        for (int i = 0; i < points.Length; i++)
        {
            values[3 * i] = points[i].X;
            values[3 * i + 1] = points[i].Y;
            values[3 * i + 2] = points[i].Z;
        }
        Check(Writer.Value(section.DbEntity.DocumentID.ToString(), section.ID.ToString(), values, points.Length), "front-line assignment");
    }
}
