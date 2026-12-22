using SuiteCreator.Tests.Helpers;
using SuiteCreatorAvalonia.Models.Common;
using SuiteCreatorAvalonia.Models.Package;
using SuiteCreatorAvalonia.Services;
using SuiteOperations;
using SuiteOperations.Package;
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
        project.Packages.Add(new MSIPkg { Name = "MSI with adjacent files", IncludeAdjacentFiles = true });
        project.Packages.Add(new MSIxPkg { Name = "MSIX" });
        project.Packages.Add(new OtherPkg { Name = "Other" });
        project.Packages.Add(new OtherRemovalPkg { Name = "Other removal" });

        Assert.Equal(["MSI with adjacent files", "Other", "Other removal"], ManagerWith(project).GetLinkablePackages().Select(p => p.Name));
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

    [Fact]
    public void An_MSI_offers_its_own_files_and_those_next_to_it_but_not_subfolders()
    {
        using TempDir dir = new();
        dir.CreateFile("config.xml");
        dir.CreateFile(@"sub\other.txt"); // The builder only bundles files directly next to the MSI
        MSIPkg msi = new() { Name = "MSI", MSIPath = dir.CreateFile("app.msi"), TransformsPath = dir.CreateFile("app.mst"), IncludeAdjacentFiles = true };
        SuiteProjectConfig project = new();
        project.Packages.Add(msi);

        LinkablePackage package = Assert.Single(ManagerWith(project).GetLinkablePackages());

        Assert.Equal(["app.msi", "app.mst", "config.xml"], package.Files.Select(f => f.Name).Order());
        Assert.Equal("config.xml", package.GetRelativePath(package.Files.Single(f => f.Name == "config.xml")));
    }

    [Fact]
    public void Turning_adjacent_files_off_keeps_the_link_but_fails_the_build()
    {
        using TempDir dir = new();
        MSIPkg msi = new() { Name = "Contoso", MSIPath = dir.CreateFile("app.msi"), IncludeAdjacentFiles = true };
        PowerShell script = new() { ScriptName = "Amend config", LinkedPackageId = msi.Id };
        SuiteProjectConfig project = new();
        project.Packages.Add(msi);
        SuiteCoreManager manager = ManagerWith(project);
        Assert.Null(SuiteBuilder.ValidateLinkedPackage(script, manager));

        msi.IncludeAdjacentFiles = false;

        Assert.Empty(manager.GetLinkablePackages());
        Assert.Equal(msi.Id, Assert.Single(manager.GetLinkablePackages(msi.Id)).Id);
        Assert.Contains("Contoso", SuiteBuilder.ValidateLinkedPackage(script, manager));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Importing_a_built_suite_restores_the_adjacent_files_option(bool hasAdjacentFile)
    {
        using TempDir dir = new();
        SuiteExecConfig built = new();
        MSIExec msi = new() { Name = "MSI" };
        built.Packages.Add(msi);
        dir.CreateFile($@"Package\{msi.Id}\app.msi");
        dir.CreateFile($@"Package\{msi.Id}\app.mst");
        if (hasAdjacentFile) dir.CreateFile($@"Package\{msi.Id}\config.xml");

        SuiteProjectConfig imported = await SuiteImport.CreateProjectConfigAsync(built, dir.Path);

        Assert.Equal(hasAdjacentFile, Assert.IsType<MSIPkg>(Assert.Single(imported.Packages)).IncludeAdjacentFiles);
    }
}
