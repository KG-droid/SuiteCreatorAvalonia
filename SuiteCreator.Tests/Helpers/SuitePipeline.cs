using SuiteCreatorAvalonia.Models.Common;
using SuiteCreatorAvalonia.Services;
using SuiteOperations;

namespace SuiteCreator.Tests.Helpers;

/// <summary>
/// Runs a project through the same config mapping and JSON serialization a real build and import use,
/// without the UI, the file copying or the SFX exe.
/// </summary>
internal static class SuitePipeline
{
    public static SuiteExecConfig Build(SuiteProjectConfig project, string? globalPopupCondition = null)
    {
        SuiteCoreManager manager = new();
        manager.ReplaceProjectConfig(project);
        return SuiteBuilder.CreateSuiteExecConfig(manager, globalPopupCondition);
    }

    public static string BuildToJson(SuiteProjectConfig project, string workDir)
    {
        string scfgPath = Path.Combine(workDir, "SuiteConfig.scfg");
        Build(project).ToJson(scfgPath);
        return File.ReadAllText(scfgPath);
    }

    /// <summary>Build, serialize, then import back from an extracted folder with no bundled files.</summary>
    public static async Task<SuiteProjectConfig> RoundTripAsync(SuiteProjectConfig project, string workDir)
    {
        string json = BuildToJson(project, workDir);
        SuiteExecConfig execConfig = SuiteImport.DeserializeExecConfig(json);
        return await SuiteImport.CreateProjectConfigAsync(execConfig, workDir);
    }
}
