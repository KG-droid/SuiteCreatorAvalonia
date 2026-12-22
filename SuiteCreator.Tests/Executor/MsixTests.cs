using System.Runtime.InteropServices;
using Logger;
using SuiteCreator.Tests.Helpers;
using SuiteCreator.Tests.UserPopup;
using SuiteCreatorAvalonia.Models.Common;
using SuiteCreatorAvalonia.Models.Package;
using SuiteCreatorAvalonia.Services;
using SuiteExecutor;
using SuiteOperations;
using SuiteOperations.Package;
using SuiteTools;
using Windows.Management.Deployment;
using MSIx = SuiteTools.MSIx;

namespace SuiteCreator.Tests.Executor;

public class MsixVersionTests
{
    [Theory]
    [InlineData("1.0.0.0", MSIxVersionMatch.Any, true)]
    [InlineData("1.0.0.0", MSIxVersionMatch.SameOrNewer, false)] // An older version still needs the upgrade
    [InlineData("1.10.0.0", MSIxVersionMatch.SameOrNewer, true)] // Compared as numbers, not text
    [InlineData("1.10.0.0", MSIxVersionMatch.Exact, false)]
    [InlineData("1.9.0.0", MSIxVersionMatch.SameOrNewer, true)]
    [InlineData("1.9.0.0", MSIxVersionMatch.Exact, true)]
    public void Installed_versions_are_matched_against_the_package(string installed, MSIxVersionMatch match, bool expected)
    {
        Assert.Equal(expected, MSIxTools.IsVersionMatch($"Contoso.App_{installed}_x64__8wekyb3d8bbwe", "Contoso.App_1.9.0.0_x64__8wekyb3d8bbwe", match));
    }
}

// Suite needs Avalonia's UI thread and changes the current directory (see UninstallMediaTests).
[Collection("Popup UI")]
public sealed class MsixTests(PopupSessionFixture fixture) : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly string _originalDirectory = Directory.GetCurrentDirectory();

    /// <summary>A package and rollback that each have a dependency, two of them with the same file name.</summary>
    private MSIxPkg PackageWithDependencies() => new()
    {
        Name = "MSIX",
        MSIxPath = TestPackageFiles.Msix,
        HasDependents = true,
        Dependents = [_dir.CreateFile(@"Source\x64\lib.msix"), _dir.CreateFile(@"Source\x86\lib.msix")],
        Rollback = new MSIxPkg
        {
            Name = "Old MSIX",
            MSIxPath = TestPackageFiles.Msix,
            HasDependents = true,
            Dependents = [_dir.CreateFile(@"Source\old\lib.msix")],
        },
    };

    [Fact]
    public Task Dependencies_are_found_in_the_suite_s_own_folder() => fixture.Session.Dispatch(() =>
    {
        MSIxPkg package = PackageWithDependencies();
        SuiteProjectConfig project = new();
        project.BuildSettings.LogDir = Path.Combine(_dir.Path, "Logs");
        project.Packages.Add(package);
        SuitePipeline.BuildToJson(project, _dir.Path);
        string packageDir = Path.Combine(_dir.Path, "Package", package.Id.ToString());
        Directory.CreateDirectory(Path.Combine(packageDir, "Rollback"));
        File.Copy(TestPackageFiles.Msix, Path.Combine(packageDir, "Test.msix"));
        File.Copy(TestPackageFiles.Msix, Path.Combine(packageDir, "Rollback", "Test.msix"));

        Suite suite = new(Path.Combine(_dir.Path, "SuiteConfig.scfg"));
        suite.ResolveExtractedPaths();

        MSIxExec loaded = Assert.IsType<MSIxExec>(Assert.Single(suite.Config.Packages));
        Assert.Equal([Path.Combine(packageDir, @"Dependencies\1\lib.msix"), Path.Combine(packageDir, @"Dependencies\2\lib.msix")], loaded.Dependents!);
        Assert.Equal([Path.Combine(packageDir, @"Rollback\Dependencies\1\lib.msix")], loaded.Rollback!.Dependents!);
        Assert.Equal(Path.Combine(packageDir, "Test.msix"), loaded.MSIxFile);
    }, CancellationToken.None);

    [Fact]
    public async Task Importing_a_suite_points_the_dependencies_at_the_extracted_files()
    {
        MSIxPkg package = PackageWithDependencies();
        SuiteProjectConfig project = new();
        project.Packages.Add(package);

        SuiteProjectConfig imported = await SuiteImport.CreateProjectConfigAsync(SuitePipeline.Build(project), _dir.Path);

        string packageDir = Path.Combine(_dir.Path, "Package", package.Id.ToString());
        MSIxPkg result = Assert.IsType<MSIxPkg>(Assert.Single(imported.Packages));
        Assert.Equal([Path.Combine(packageDir, @"Dependencies\1\lib.msix"), Path.Combine(packageDir, @"Dependencies\2\lib.msix")], result.Dependents!);
        Assert.Equal([Path.Combine(packageDir, @"Rollback\Dependencies\1\lib.msix")], result.Rollback!.Dependents!);
    }

    [Fact]
    public void An_MSIX_rollback_counts_when_checking_events_scheduled_for_rollback()
    {
        MSIxPkg package = new() { MSIxPath = TestPackageFiles.Msix };
        Assert.False(SuiteBuilder.PackageHasRollbackConfigured(package));

        package.Rollback = new MSIxPkg { MSIxPath = TestPackageFiles.Msix };
        Assert.True(SuiteBuilder.PackageHasRollbackConfigured(package));
    }

    /// <summary>
    /// Runs the real thing on GitHub's runner. That isn't SYSTEM, so users are registered through the current user
    /// rather than each signed-in one, but it's the same calls in the same order.
    /// </summary>
    [CiFact]
    public void A_real_package_upgrades_rolls_back_and_uninstalls()
    {
        using SignedTestMsix signed = new();
        MSIxExec v1 = Load(signed.Create("1.0.0.0"));
        MSIxExec v2 = Load(signed.Create("2.0.0.0"));
        string family = v2.PackageFamilyName!;
        string appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages", family, "LocalState", "keep.txt");
        try
        {
            Run("install 1.0", v1.ExecuteInstall);
            Assert.True(v1.IsDetected().Result, "1.0 isn't detected after installing it");
            Assert.False(v2.IsDetected().Result, "2.0 counts as installed when only 1.0 is, so the upgrade would be skipped");
            Directory.CreateDirectory(Path.GetDirectoryName(appData)!);
            File.WriteAllText(appData, "keep");

            Assert.True(v2.IsDetectedForRemoval().Result, "an older version should still be found when removing");
            Assert.True(new MSIxRemovalExec { PFN = family }.IsRemovalRequired().Result, "an MSIX removal doesn't find the package");

            Run("upgrade to 2.0", v2.ExecuteInstall);
            Assert.Equal("2.0.0.0", CurrentUserVersion(family));
            Assert.True(v1.IsDetected().Result, "a newer version should count as 1.0 being installed, so it's left alone");
            Assert.True(File.Exists(appData), "the upgrade lost the user's app data");

            v1.IsForceThisVersion = true;
            Run("force 1.0 over 2.0", v1.ExecuteInstall);
            Assert.Equal("1.0.0.0", CurrentUserVersion(family));
            Assert.False(MSIxTools.IsMSIxOnDevice(v2.PackageFullName!, MSIxVersionMatch.Exact), "2.0 is still on the device, so the next sign-in would bring it back");
            Assert.True(File.Exists(appData), "forcing the version lost the user's app data");
            v1.IsForceThisVersion = false;
            Run("upgrade to 2.0 before the rollback", v2.ExecuteInstall);

            v2.Rollback = v1;
            Run("roll back to 1.0", v2.ExecuteRollback);
            Assert.Equal("1.0.0.0", CurrentUserVersion(family));
            Assert.True(v1.IsRollbackDetected().Result, "the rollback isn't detected");
            Assert.False(MSIxTools.IsMSIxOnDevice(v2.PackageFullName!, MSIxVersionMatch.Exact), "2.0 is still on the device, so the next sign-in would undo the rollback");
            Assert.True(IsProvisioned(family), "new users no longer get the app after the rollback");

            v2.Rollback = null;
            Run("upgrade to 2.0 again", v2.ExecuteInstall);
            Run("roll back with no earlier version", v2.ExecuteRollback);
            Assert.Null(CurrentUserVersion(family));
            Assert.False(v2.IsDetectedForRemoval().Result, "the package is still detected after it was uninstalled");
            Assert.False(new MSIxRemovalExec { PFN = family }.IsRemovalRequired().Result, "an MSIX removal still finds the package after it was uninstalled");
            Assert.False(IsProvisioned(family), "new users would still get the app after it was uninstalled");
        }
        finally
        {
            try { MSIxTools.UninstallMSIxPackageAsync(family, false).GetAwaiter().GetResult(); } catch (COMException) { }
        }
    }

    private MSIxExec Load(string path)
    {
        using MSIx msix = new(path);
        return new MSIxExec(new Log(Path.Combine(_dir.Path, "msix.log")))
        {
            MSIxFile = path,
            IsForceCloseFamily = true,
            PackageFamilyName = msix.PackageFamilyName,
            PackageFullName = msix.PackageFullName,
        };
    }

    private static void Run(string step, Action action)
    {
        try
        {
            action();
        }
        catch (COMException ex)
        {
            Assert.Fail($"Failed to {step}: {ex.Data["ErrorText"] ?? ex.Message}");
        }
    }

    private static string? CurrentUserVersion(string family) =>
        new PackageManager().FindPackagesForUser(string.Empty, family).Select(p => p.Id.FullName.Split('_')[1]).SingleOrDefault();

    private static bool IsProvisioned(string family) =>
        new PackageManager().FindProvisionedPackages().Any(p => p.Id.FamilyName.Equals(family, StringComparison.OrdinalIgnoreCase));

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_originalDirectory);
        _dir.Dispose();
    }
}
