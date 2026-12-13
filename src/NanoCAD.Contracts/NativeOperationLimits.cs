namespace NanoCAD.Contracts;

// Observed kernel results on the tested platform. A different implementation
// may support the operation, so this is advisory at both discovery and preflight.
public static class NativeOperationLimits
{
    public const string Summary = "The tested nanoCAD 26 host returned NotImplementedYet for transform_faces, remove_faces, extrude_faces_along_path and imprint_solid. Validation only checks inputs and available preflight.";

    public static string? Warning(string operation) => operation switch
    {
        "transform_faces" or "remove_faces" or "extrude_faces_along_path" or "imprint_solid" =>
            $"The tested nanoCAD 26 host returned NotImplementedYet for {operation}. A validated result covers inputs and available preflight only. Execution is unconfirmed.",
        _ => null
    };

    public static IEnumerable<string> Warnings(ModifyArguments request) =>
        request.Operations.Select(edit => Warning(edit.Operation)).OfType<string>().Distinct(StringComparer.Ordinal);
}
