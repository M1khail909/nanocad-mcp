using System.Runtime.InteropServices;
using Multicad;
using Multicad.Mc3D;
using NanoCAD.Contracts;

namespace NanoCADBridge;

// Called only on the CAD document thread. The adapter exposes public native
// reads and the immediate rebuild mode, without a recovery or retry loop.
internal static class NativeModelHistory421
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint AbiVersion();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private delegate int TargetedRebuild([MarshalAs(UnmanagedType.LPWStr)] string document,
        [MarshalAs(UnmanagedType.LPWStr)] string body, out int accepted);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    internal delegate int SetHoleExtent(string document, string body, string feature, int through);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    internal delegate int ApplyMeasuredThroughDepth(string document, string body, string feature, double depth);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    internal delegate int ReadHoleControlState(string document, string body, string feature, string variable,
        out uint category, out int extent);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    internal delegate int ReadOwnedAlienDataAssociation(string drawing, string ownerDocument, string topDocument,
        ulong physicalRootHandle, string expectedRootWorkId, string expectedDataWorkId,
        [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2, SizeParamIndex = 7)] char[] ids,
        int idCapacity, out int phase);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    internal delegate int ReadDrawingViewLocalCutData(string drawing, string ownerDocument, string topDocument,
        ulong physicalSketchHandle, string expectedSketchWorkId,
        [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2, SizeParamIndex = 6)] char[] ids,
        int idCapacity, [Out, MarshalAs(UnmanagedType.LPArray, SizeConst = 4)] double[] values, out int phase);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    internal delegate int ReadOwnedDrawingViewLocalCutData(string drawing, string ownerDocument, string topDocument,
        ulong physicalViewHandle, string expectedViewWorkId, string expectedSketchWorkId,
        [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2, SizeParamIndex = 7)] char[] ids,
        int idCapacity, [Out, MarshalAs(UnmanagedType.LPArray, SizeConst = 4)] double[] values, out int phase);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    internal delegate int ReadProjectedDimensionAnchors(string document, string view, int marker,
        [MarshalAs(UnmanagedType.LPArray, SizeConst = 6)] double[] endpoints,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeConst = 2)] double[] parameters,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeConst = 2)] long[] data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private delegate int ReadOriginalMarker(string document, string view, int marker, out long sourceMarker);

    internal static long? OriginalProjectionMarker(string document, string view, int marker)
    {
        if (!NativeLibrary.TryGetExport(Load().Library, "NanoCAD_ReadOriginalProjectionMarker", out var address))
            return null;
        var read = Marshal.GetDelegateForFunctionPointer<ReadOriginalMarker>(address);
        return read(document, view, marker, out long original) == 0 && original > 0 ? original : null;
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    internal delegate int ReadProjectedCircularArcAnchors(string document, string view, int marker,
        [MarshalAs(UnmanagedType.LPArray, SizeConst = 9)] double[] endpointsAndInterior,
        [MarshalAs(UnmanagedType.LPArray, SizeConst = 2)] double[] observedParameters,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeConst = 2)] double[] parameters,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeConst = 2)] long[] data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    internal delegate int ReadProjectedDimensionAssociation(string document, string dimension,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeConst = 5)] int[] state,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeConst = 12)] int[] flags,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeConst = 3)] int[] markers,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeConst = 3)] double[] parameters,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeConst = 3)] long[] data,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeConst = 18)] double[] points,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeConst = 10)] int[] textLengths,
        [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2, SizeParamIndex = 10)] char[] text,
        int textCapacity, out int requiredText);
    private sealed record Api(IntPtr Library, TargetedRebuild Rebuild);
    private static readonly object Sync = new();
    private static Api? loaded;
    private static DomainException Unavailable(string message) => new("CAPABILITY_UNAVAILABLE", message);
    private static Api Load()
    {
        lock (Sync)
        {
            if (loaded != null) return loaded;
            IntPtr library = IntPtr.Zero;
            try
            {
                string directory = Path.GetDirectoryName(typeof(NativeModelHistory421).Assembly.Location)
                    ?? throw Unavailable("The native model-history adapter's bridge directory is unavailable.");
                string path = Path.Combine(directory, "NanoCAD.NativeModelHistory421.dll");
                if (!File.Exists(path)) throw Unavailable("The native model-history adapter is missing beside the bridge.");
                library = NativeLibrary.Load(path, typeof(NativeModelHistory421).Assembly,
                    DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32 | DllImportSearchPath.ApplicationDirectory);
                var version = Marshal.GetDelegateForFunctionPointer<AbiVersion>(NativeLibrary.GetExport(library, "NanoCAD_NativeModelHistoryAbiVersion"));
                if (version() != 1) throw Unavailable("The native model-history adapter has an incompatible ABI.");
                var api = new Api(library, Marshal.GetDelegateForFunctionPointer<TargetedRebuild>(NativeLibrary.GetExport(library, "NanoCAD_TargetedRebuild421")));
                loaded = api; return api;
            }
            catch (Exception error) when (error is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
            { throw Unavailable("The native model-history adapter or its installed CAD dependency could not be loaded."); }
            finally
            {
                if (loaded == null && library != IntPtr.Zero) NativeLibrary.Free(library);
            }
        }
    }
    internal static void EnsureAvailable() => _ = Load();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int ReadLibraryMaterialRoles(IntPtr database, IntPtr dictionaryId, ulong dictionaryHandle,
        out ulong byLayer, out IntPtr byLayerId, out ulong byBlock, out IntPtr byBlockId, out ulong global, out IntPtr globalId);
    internal static ReadLibraryMaterialRoles LoadLibraryMaterialRoles()
    {
        if (!NativeLibrary.TryGetExport(Load().Library, "NanoCAD_ReadLibraryMaterialRolesV1", out var address))
            throw Unavailable("The native adapter does not expose the DWG library material role reader.");
        return Marshal.GetDelegateForFunctionPointer<ReadLibraryMaterialRoles>(address);
    }
    internal static T SectionFrontExport<T>(string name) where T : Delegate
    {
        if (!NativeLibrary.TryGetExport(Load().Library, name, out var address))
            throw Unavailable("The native model-history adapter does not expose section front lines.");
        return Marshal.GetDelegateForFunctionPointer<T>(address);
    }
    internal static NativeSolidReplacement409.InvokeNative LoadSolidReplacement409()
    {
        var library = Load().Library;
        if (!NativeLibrary.TryGetExport(library, "NanoCAD_SolidReplacement409AbiVersion", out var abiAddress) ||
            !NativeLibrary.TryGetExport(library, "NanoCAD_SolidReplacement409", out var address))
            throw Unavailable("The native model-history adapter does not expose owning solid replacement.");
        if (Marshal.GetDelegateForFunctionPointer<AbiVersion>(abiAddress)() != 1)
            throw Unavailable("The native solid-replacement adapter has an incompatible ABI.");
        return Marshal.GetDelegateForFunctionPointer<NativeSolidReplacement409.InvokeNative>(address);
    }
    internal static SetHoleExtent LoadHoleExtent()
    {
        if (!NativeLibrary.TryGetExport(Load().Library, "NanoCAD_SetHoleExtent", out var address))
            throw Unavailable("The native model-history adapter does not expose the hole extent setter.");
        return Marshal.GetDelegateForFunctionPointer<SetHoleExtent>(address);
    }
    internal static ApplyMeasuredThroughDepth LoadMeasuredThroughDepth()
    {
        if (!NativeLibrary.TryGetExport(Load().Library, "NanoCAD_ApplyMeasuredThroughDepth", out var address))
            throw Unavailable("The native model-history adapter does not expose the measured through-hole depth setter.");
        return Marshal.GetDelegateForFunctionPointer<ApplyMeasuredThroughDepth>(address);
    }
    internal static ReadProjectedDimensionAnchors LoadProjectedDimensionAnchors()
    {
        if (!NativeLibrary.TryGetExport(Load().Library, "NanoCAD_ReadProjectedDimensionAnchors", out var address))
            throw Unavailable("The native model-history adapter does not expose the projected dimension anchors.");
        return Marshal.GetDelegateForFunctionPointer<ReadProjectedDimensionAnchors>(address);
    }

    internal static ReadProjectedDimensionAnchors LoadProjectedDiameterAnchors()
    {
        if (!NativeLibrary.TryGetExport(Load().Library, "NanoCAD_ReadProjectedDiameterAnchors", out var address))
            throw Unavailable("The native model-history adapter does not expose the projected diameter anchors.");
        return Marshal.GetDelegateForFunctionPointer<ReadProjectedDimensionAnchors>(address);
    }

    internal static ReadProjectedCircularArcAnchors LoadProjectedCircularArcAnchors()
    {
        if (!NativeLibrary.TryGetExport(Load().Library, "NanoCAD_ReadProjectedCircularArcAnchors", out var address))
            throw Unavailable("The native model-history adapter does not expose circular-arc projection anchors.");
        return Marshal.GetDelegateForFunctionPointer<ReadProjectedCircularArcAnchors>(address);
    }

    internal static ReadProjectedDimensionAssociation LoadProjectedDimensionAssociation()
    {
        if (!NativeLibrary.TryGetExport(Load().Library, "NanoCAD_ReadProjectedDimensionAssociationV2", out var address))
            throw Unavailable("The native model-history adapter does not expose stored projected dimension associations.");
        return Marshal.GetDelegateForFunctionPointer<ReadProjectedDimensionAssociation>(address);
    }

    internal static ReadHoleControlState LoadHoleControlState()
    {
        if (!NativeLibrary.TryGetExport(Load().Library, "NanoCAD_ReadHoleControlState", out var address))
            throw Unavailable("The native model-history adapter does not expose the Hole control state reader.");
        return Marshal.GetDelegateForFunctionPointer<ReadHoleControlState>(address);
    }

    internal static ReadOwnedAlienDataAssociation LoadOwnedAlienDataAssociation()
    {
        if (!NativeLibrary.TryGetExport(Load().Library, "NanoCAD_ReadOwnedAlienDataAssociation", out var address))
            throw Unavailable("The native model-history adapter does not expose the owning AlienSolidData association reader.");
        return Marshal.GetDelegateForFunctionPointer<ReadOwnedAlienDataAssociation>(address);
    }

    internal static ReadDrawingViewLocalCutData LoadDrawingViewLocalCutData()
    {
        if (!NativeLibrary.TryGetExport(Load().Library, "NanoCAD_ReadDrawingViewLocalCutData", out var address))
            throw Unavailable("The native model-history adapter does not expose the local-cut data reader.");
        return Marshal.GetDelegateForFunctionPointer<ReadDrawingViewLocalCutData>(address);
    }

    internal static ReadOwnedDrawingViewLocalCutData LoadOwnedDrawingViewLocalCutData()
    {
        if (!NativeLibrary.TryGetExport(Load().Library, "NanoCAD_ReadOwnedDrawingViewLocalCutData", out var address))
            throw Unavailable("The native model-history adapter does not expose the view-owned local-cut data reader.");
        return Marshal.GetDelegateForFunctionPointer<ReadOwnedDrawingViewLocalCutData>(address);
    }

    internal static bool Rebuild(Mc3dSolid body)
    {
        if (body == null || body.ID.IsNull || body.ID.QueryObjectType() != typeof(Mc3dSolid))
            throw new DomainException("OBJECT_IDENTITY_MISMATCH", "Immediate rebuild requires the exact current native part object.");
        var owner = body.DbEntity.Document;
        if (owner == null || owner.ID.IsNull)
            throw new DomainException("DOCUMENT_CONTEXT_MISMATCH", "Immediate rebuild requires the part's actual native owner document.");
        string document = owner.ID.ToString(), identity = body.ID.ToString();
        int status = Load().Rebuild(document, identity, out int accepted);
        if (status < 0 || accepted is not (0 or 1))
            throw new DomainException("MODEL_UPDATE_FAILED", "The public native immediate rebuild could not complete its exact identity/owner/policy observations.", false,
                new
                {
                    native_hresult = "0x" + unchecked((uint)status).ToString("X8"),
                    native_rebuild_accepted = accepted is 0 or 1 ? (bool?)(accepted == 1) : null,
                    owner_document_id = document,
                    body_mc_id = identity
                });
        return accepted == 1;
    }
}
