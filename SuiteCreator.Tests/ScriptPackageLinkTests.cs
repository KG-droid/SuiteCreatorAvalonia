using SuiteCreatorAvalonia.Models.Common;
using SuiteCreatorAvalonia.Models.Package;
using SuiteCreatorAvalonia.Services;
using PowerShell = SuiteCreatorAvalonia.Models.Events.PowerShell;

namespace SuiteCreator.Tests;

/// <summary>Linking a PowerShell script to a package, so that it runs in that package's folder.</summary>
public class ScriptPackageLinkTests
{
    private static SuiteCoreManager ManagerWith(SuiteProjectConfig project)
    {
        SuiteCoreManager manager = new();
        manager.ReplaceProjectConfig(project);
        return manager;
    }

    [Fact]
    public void Only_packages_that_hold_a_set_of_files_can_be_linked_to()
    {
        SuiteProjectConfig project = new();
        project.Packages.Add(new MSIPkg { Name = "MSI" });
        project.Packages.Add(new MSIxPkg { Name = "MSIX" });
        project.Packages.Add(new OtherPkg { Name = "Other" });
        project.Packages.Add(new OtherRemovalPkg { Name = "Other removal" });

        Assert.Equal(["Other", "Other removal"], ManagerWith(project).GetLinkablePackages().Select(p => p.Name));
    }

    [Fact]
    public void A_package_cannot_be_removed_while_a_script_is_linked_to_it()
    {
        OtherPkg package = new() { Name = "Other" };
        SuiteProjectConfig project = new();
        project.Packages.Add(package);
        project.PowerShellEvents.Add(new PowerShell { ScriptName = "Amend config", LinkedPackageId = package.Id });
        SuiteCoreManager manager = ManagerWith(project);

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => manager.RemovePackage(package));

        Assert.Contains("Amend config", ex.Message);
        Assert.Single(manager.GetPackages());
    }
}
