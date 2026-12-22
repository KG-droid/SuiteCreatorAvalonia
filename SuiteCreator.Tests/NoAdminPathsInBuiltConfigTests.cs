using SuiteCreator.Tests.Helpers;
using SuiteCreatorAvalonia.Enums;
using SuiteCreatorAvalonia.Models.Common;
using SuiteCreatorAvalonia.Models.Common.TreeNodes;
using SuiteCreatorAvalonia.Models.Events;
using SuiteCreatorAvalonia.Models.Package;
using PowerShell = SuiteCreatorAvalonia.Models.Events.PowerShell;

namespace SuiteCreator.Tests;

/// <summary>
/// The built SuiteConfig.scfg must never contain the build machine's paths: files are bundled into the suite
/// and SuiteExecutor resolves them from that folder at run time (see CLAUDE.md, "Built suite config").
/// Every file-bearing event here points into a temp "admin" folder, and the serialized config must not mention it.
/// </summary>
public class NoAdminPathsInBuiltConfigTests
{
    [Fact]
    public void Built_config_contains_no_build_machine_paths()
    {
        using TempDir admin = new();
        using TempDir work = new();
        SuiteProjectConfig project = CreateProjectWithEveryFileBearingEvent(admin);

        string json = SuitePipeline.BuildToJson(project, work.Path);

        string jsonEscapedRoot = admin.Path.Replace(@"\", @"\\");
        Assert.DoesNotContain(admin.Path, json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(jsonEscapedRoot, json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(new Uri(admin.Path).AbsoluteUri, json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Names_needed_for_removal_are_derived_before_the_path_is_dropped()
    {
        using TempDir admin = new();
        SuiteProjectConfig project = new();
        project.FontEvents.Add(new SystemFont { Action = FontAction.Install, FontPath = admin.CreateFile(@"Fonts\Brand.ttf") });
        project.DriverEvents.Add(new Driver { Action = DriverAction.Install, InfPath = admin.CreateFile(@"Driver\printer.inf") });

        var exec = SuitePipeline.Build(project);

        Assert.Equal("Brand.ttf", exec.FontEvents!.Single().FontFileName);
        Assert.Null(exec.FontEvents!.Single().FontPath);
        Assert.Equal("printer.inf", exec.DriverEvents!.Single().InfName);
        Assert.Null(exec.DriverEvents!.Single().InfPath);
    }

    private static SuiteProjectConfig CreateProjectWithEveryFileBearingEvent(TempDir admin)
    {
        SuiteProjectConfig project = new();

        project.CertEvents.Add(new Cert
        {
            Action = CertAction.Add,
            Store = CertStore.TrustedRootCA,
            FilePath = admin.CreateFile(@"Certs\root.cer"),
            Thumbprint = "0000000000000000000000000000000000000000",
        });
        project.DriverEvents.Add(new Driver { Action = DriverAction.Install, InfPath = admin.CreateFile(@"Driver\printer.inf") });
        project.FontEvents.Add(new SystemFont { Action = FontAction.Install, FontPath = admin.CreateFile(@"Fonts\Brand.ttf") });
        project.ExtensionEvents.Add(new BrowserExt { Action = ExtAction.Install, ExtPath = admin.CreateFile(@"Ext\extension.crx") });
        project.RegistryEvents.Add(new Registry { Action = RegAction.Import, RegFilePath = new Uri(admin.CreateFile(@"Reg\settings.reg")) });
        project.FileEvents.Add(new FileSysIO
        {
            Action = FileSysIOAction.Deploy,
            FileSysIOType = FileSysIOType.File,
            SourcePath = new List<VariableText> { new LiteralText(admin.CreateFile(@"Files\config.json")) },
            DestinationPath = new List<VariableText> { new LiteralText(@"C:\ProgramData\Contoso") },
        });
        project.PowerShellEvents.Add(new PowerShell { ScriptName = "Setup", ScriptPath = admin.CreateFile(@"Scripts\setup.ps1") });
        project.ShortcutEvents.Add(new Shortcut
        {
            Name = "Contoso",
            ShortAction = ShortcutAction.Create,
            IsManualIcon = true,
            IsPathIcon = true,
            IconPath = admin.CreateFile(@"Icons\app.ico"),
        });
        project.ExecutableEvents.Add(new Executable
        {
            Command = new List<VariableText>
            {
                new FileVar(new FileSystemNode(admin.CreateFile(@"Exe\setup.exe"))),
                new LiteralText(" /s"),
            },
        });
        project.Packages.Add(new OtherPkg
        {
            Name = "Other",
            PowerShellScriptPath = admin.CreateFile(@"Other\install.ps1"),
            RollbackPowerShellScriptPath = admin.CreateFile(@"Other\rollback.ps1"),
            RemovePowerShellScriptPath = admin.CreateFile(@"Other\remove.ps1"),
            InstallCommand = new List<VariableText> { new FileVar(new FileSystemNode(admin.CreateFile(@"Other\setup.exe"))) },
            RollbackCommand = new List<VariableText> { new FileVar(new FileSystemNode(admin.CreateFile(@"Other\undo.exe"))) },
        });
        project.Packages.Add(new OtherRemovalPkg { Name = "OtherRemoval", PowerShellScriptPath = admin.CreateFile(@"OtherRem\remove.ps1") });
        project.Packages.Add(new MSIRemoval
        {
            Name = "MSI removal",
            RepairOldProductOnFailure = true,
            RepairMsiPath = admin.CreateFile(@"Repair\old.msi"),
        });
        project.Packages.Add(new MSIPkg
        {
            Name = "MSI",
            MSIPath = CopyTo(admin, @"Msi\app.msi", TestPackageFiles.Msi),
            TransformsPath = admin.CreateFile(@"Msi\app.mst"),
            PatchPath = admin.CreateFile(@"Msi\app.msp"),
            Rollback = new MSIPkg { Name = "Old MSI", MSIPath = CopyTo(admin, @"Msi\Old\app.msi", TestPackageFiles.Msi) },
        });
        project.Packages.Add(new MSIxPkg
        {
            Name = "MSIX",
            MSIxPath = CopyTo(admin, @"Msix\app.msix", TestPackageFiles.Msix),
            HasDependents = true,
            Dependents = [admin.CreateFile(@"Msix\lib.msix")],
            Rollback = new MSIxPkg
            {
                Name = "Old MSIX",
                MSIxPath = CopyTo(admin, @"Msix\Old\app.msix", TestPackageFiles.Msix),
                HasDependents = true,
                Dependents = [admin.CreateFile(@"Msix\Old\lib.msix")],
            },
        });

        return project;
    }

    private static string CopyTo(TempDir dir, string relativePath, string source)
    {
        string path = dir.CreateFile(relativePath);
        File.Copy(source, path, overwrite: true);
        return path;
    }
}
