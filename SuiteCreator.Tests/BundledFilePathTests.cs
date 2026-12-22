using SuiteCreator.Tests.Helpers;
using SuiteCreatorAvalonia.Models.Common;
using SuiteCreatorAvalonia.Models.Common.TreeNodes;
using SuiteCreatorAvalonia.Models.Events;
using SuiteCreatorAvalonia.Models.Package;
using SuiteOperations;
using SuiteOperations.Package;

namespace SuiteCreator.Tests;

/// <summary>
/// A file picked from a package or event's file tree is bundled in the same subfolder it has in that tree, so the
/// built config must keep the subfolder too, or the file isn't found on the device.
/// </summary>
public class BundledFilePathTests
{
    // Two files with the same name, one of them in a folder made in the Creator, which has no path on disk.
    private const string RootSetup = @"C:\Source\setup.exe";
    private const string NestedSetup = @"C:\Elsewhere\setup.exe";
    private const string NestedScript = @"C:\Elsewhere\run.ps1";

    private static List<FileSystemNode> Tree() =>
    [
        new FileSystemNode("PackageRoot",
        [
            new FileSystemNode(RootSetup),
            new FileSystemNode("tools", [new FileSystemNode("x64", [new FileSystemNode(NestedSetup), new FileSystemNode(NestedScript)])]),
        ]),
    ];

    private static List<VariableText> Pick(string path) => [new FileVar(new FileSystemNode(path)), new LiteralText(" /s")];

    private static string? PickedPath(IEnumerable<VariableText>? command) => command!.OfType<RelativeFileVar>().Single().RelativePath;

    [Fact]
    public void Files_picked_from_a_subfolder_of_an_Other_package_keep_the_subfolder()
    {
        SuiteProjectConfig project = new();
        project.Packages.Add(new OtherPkg
        {
            Name = "Other",
            Files = Tree(),
            InstallCommand = Pick(NestedSetup),
            RollbackCommand = Pick(RootSetup),
            Removal = new OtherCMDRemoval { RemoveCommands = [Pick(NestedSetup)] },
            PowerShellScriptPath = NestedScript,
            RollbackPowerShellScriptPath = NestedScript,
            RemovePowerShellScriptPath = NestedScript,
        });

        OtherExec built = Assert.IsType<OtherExec>(Assert.Single(SuitePipeline.Build(project).Packages));

        Assert.Equal(@"tools\x64\setup.exe", PickedPath(built.InstallCommand));
        Assert.Equal("setup.exe", PickedPath(built.RollbackCommand));
        Assert.Equal(@"tools\x64\setup.exe", PickedPath(Assert.IsType<OtherCMDRemoval>(built.Removal).RemoveCommands!.Single()));
        Assert.Equal(@"tools\x64\run.ps1", built.PowerShellScriptPath);
        Assert.Equal(@"tools\x64\run.ps1", built.RollbackPowerShellScriptPath);
        Assert.Equal(@"tools\x64\run.ps1", built.RemovePowerShellScriptPath);
    }

    [Fact]
    public void Files_picked_from_a_subfolder_of_an_Other_Removal_package_keep_the_subfolder()
    {
        SuiteProjectConfig project = new();
        project.Packages.Add(new OtherRemovalPkg
        {
            Name = "Other removal",
            Files = Tree(),
            Removal = new OtherCMDRemoval { RemoveCommands = [Pick(NestedSetup)] },
            PowerShellScriptPath = NestedScript,
        });

        OtherRemovalExec built = Assert.IsType<OtherRemovalExec>(Assert.Single(SuitePipeline.Build(project).Packages));

        Assert.Equal(@"tools\x64\setup.exe", PickedPath(Assert.IsType<OtherCMDRemoval>(built.Removal).RemoveCommands!.Single()));
        Assert.Equal(@"tools\x64\run.ps1", built.PowerShellScriptPath);
    }

    [Fact]
    public async Task A_file_picked_from_a_subfolder_of_an_Executable_event_keeps_the_subfolder_through_build_and_import()
    {
        using TempDir work = new();
        SuiteProjectConfig project = new();
        project.ExecutableEvents.Add(new Executable { TreeNodes = Tree(), Command = Pick(NestedSetup) });

        SuiteExecConfig built = SuitePipeline.Build(project);
        SuiteProjectConfig imported = await SuitePipeline.RoundTripAsync(project, work.Path);

        Assert.Equal(@"tools\x64\setup.exe", PickedPath(built.ExecutableEvents.Single().Command));
        Assert.EndsWith(@"\tools\x64\setup.exe", imported.ExecutableEvents.Single().Command!.OfType<FileVar>().Single().Node.FullPath);
    }

    [Fact]
    public void A_working_directory_browsed_for_in_an_older_project_keeps_its_full_path()
    {
        SuiteProjectConfig project = new();
        project.ExecutableEvents.Add(new Executable
        {
            Command = [new LiteralText("app.exe")],
            WorkingDIR = [new FileVar(new FileSystemNode(@"C:\Tools\App")), new LiteralText(string.Empty)],
        });

        List<VariableText> built = SuitePipeline.Build(project).ExecutableEvents.Single().WorkingDIR!;

        Assert.Equal(@"C:\Tools\App", Assert.IsType<LiteralText>(built[0]).Value);
    }
}
