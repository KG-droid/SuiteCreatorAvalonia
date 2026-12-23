using SuiteCreator.Tests.Helpers;
using SuiteCreator.Tests.UserPopup;
using SuiteCreatorAvalonia.Enums;
using SuiteCreatorAvalonia.Models.Common;
using SuiteCreatorAvalonia.Models.Package;
using SuiteCreatorAvalonia.Services;
using SuiteExecutor;
using SuiteOperations;
using SuiteOperations.Package;
using PowerShell = SuiteCreatorAvalonia.Models.Events.PowerShell;
using SuiteAction = SuiteExecutor.SuiteAction;

namespace SuiteCreator.Tests.Executor;

/// <summary>
/// An MSI's folder can hold other MSI, transforms and patch files when its adjacent files are included. The device
/// and an import must use the ones the packager picked, whatever else is there. The others here sort first by name.
/// </summary>
// Suite needs Avalonia's UI thread and changes the current directory (see UninstallMediaTests).
[Collection("Popup UI")]
public sealed class MsiFileTests : IDisposable
{
    private const string PickedCode = "{11111111-1111-1111-1111-111111111111}";
    private const string RollbackCode = "{22222222-2222-2222-2222-222222222222}";
    private const string OtherCode = "{99999999-9999-9999-9999-999999999999}";

    private readonly PopupSessionFixture _fixture;
    private readonly TempDir _dir = new();
    private readonly string _originalDirectory = Directory.GetCurrentDirectory();
    private readonly SuiteProjectConfig _project = new();
    private readonly MSIPkg _package;

    public MsiFileTests(PopupSessionFixture fixture)
    {
        _fixture = fixture;
        _project.BuildSettings.LogDir = Path.Combine(_dir.Path, "Logs");
        _package = new MSIPkg { Name = "MSI", Context = Contexts.System, IncludeAdjacentFiles = true, MSIPath = TestMsi.Create(Source("New", "picked.msi"), PickedCode) };
        _project.Packages.Add(_package);
    }

    private string Source(string folder, string file) => Path.Combine(_dir.Path, "Source", folder, file);
    private string Bundled(params string[] path) => Path.Combine([_dir.Path, "Package", _package.Id.ToString(), .. path]);
    private Task OnUiThread(Action body) => _fixture.Session.Dispatch(body, CancellationToken.None);

    private void AddRollback() => _package.Rollback = new MSIPkg
    {
        Name = "Old MSI",
        Context = Contexts.System,
        MSIPath = TestMsi.Create(Source("Old", "picked-old.msi"), RollbackCode),
    };

    /// <summary>Lays out the package's folder in the extracted suite, with other files next to the picked ones.</summary>
    private void AddBundledFiles()
    {
        TestMsi.Create(Bundled("a-other.msi"), OtherCode);
        File.WriteAllText(Bundled("a-other.mst"), string.Empty);
        File.WriteAllText(Bundled("a-other.msp"), string.Empty);
        File.Copy(_package.MSIPath!, Bundled("picked.msi"));
        if (_package.Rollback is MSIPkg rollback)
        {
            TestMsi.Create(Bundled("Rollback", "a-other-old.msi"), OtherCode);
            File.Copy(rollback.MSIPath!, Bundled("Rollback", "picked-old.msi"));
        }
    }

    private MSIExec LoadOnDevice()
    {
        Suite suite = new(Path.Combine(_dir.Path, "SuiteConfig.scfg"));
        suite.ResolveExtractedPaths();
        return Assert.IsType<MSIExec>(Assert.Single(suite.Config.Packages));
    }

    [Fact]
    public Task Only_the_picked_MSI_is_used_when_others_are_next_to_it() => OnUiThread(() =>
    {
        SuitePipeline.BuildToJson(_project, _dir.Path);
        AddBundledFiles();

        MSIExec loaded = LoadOnDevice();

        Assert.Equal(Bundled("picked.msi"), loaded.MSIFile);
        Assert.Null(loaded.TransformsFile);
        Assert.Null(loaded.PatchFile);
    });

    [Fact]
    public Task The_picked_transforms_patch_and_rollback_are_used() => OnUiThread(() =>
    {
        _package.TransformsPath = Source("New", "picked.mst");
        _package.PatchPath = Source("New", "picked.msp");
        AddRollback();
        SuitePipeline.BuildToJson(_project, _dir.Path);
        AddBundledFiles();

        MSIExec loaded = LoadOnDevice();

        Assert.Equal(Bundled("picked.mst"), loaded.TransformsFile);
        Assert.Equal(Bundled("picked.msp"), loaded.PatchFile);
        Assert.Equal(Bundled("Rollback", "picked-old.msi"), loaded.RollbackMSIFile);
        Assert.Null(loaded.RollbackTransformsFile);
        Assert.Equal(RollbackCode, Assert.IsType<MSIExec>(loaded.Rollback).ProductCode);
    });

    [Fact]
    public Task A_suite_built_before_the_names_were_stored_still_finds_its_files() => OnUiThread(() =>
    {
        SuiteExecConfig config = SuitePipeline.Build(_project);
        MSIExec built = (MSIExec)config.Packages.Single();
        built.MSIFile = null;
        config.ToJson(Path.Combine(_dir.Path, "SuiteConfig.scfg"));
        _dir.CreateFile(Path.Combine("Package", _package.Id.ToString(), "app.msi"));
        _dir.CreateFile(Path.Combine("Package", _package.Id.ToString(), "app.mst"));

        MSIExec loaded = LoadOnDevice();

        Assert.Equal(Bundled("app.msi"), loaded.MSIFile);
        Assert.Equal(Bundled("app.mst"), loaded.TransformsFile);
    });

    [Theory]
    [InlineData(SuiteAction.Deployment, false)]
    [InlineData(SuiteAction.Rollback, true)]
    public Task A_linked_script_runs_in_the_folder_of_the_version_being_installed(SuiteAction action, bool usesRollbackFolder) => OnUiThread(() =>
    {
        AddRollback();
        _project.PowerShellEvents.Add(new PowerShell { ScriptName = "Amend config", LinkedPackageId = _package.Id });
        SuitePipeline.BuildToJson(_project, _dir.Path);
        AddBundledFiles();

        Suite suite = new(Path.Combine(_dir.Path, "SuiteConfig.scfg")) { Action = action };
        suite.ResolveExtractedPaths();

        Assert.Equal(usesRollbackFolder ? Bundled("Rollback") : Bundled(), Assert.Single(suite.Config.PowerShellEvents).LinkedPackageDir);
    });

    [Fact]
    public async Task Importing_the_suite_restores_the_picked_files_and_not_the_rollback_folder_as_adjacent()
    {
        AddRollback();
        SuiteExecConfig built = SuitePipeline.Build(_project);
        AddBundledFiles();

        SuiteProjectConfig imported = await SuiteImport.CreateProjectConfigAsync(built, _dir.Path);

        MSIPkg package = Assert.IsType<MSIPkg>(Assert.Single(imported.Packages));
        MSIPkg rollback = Assert.IsType<MSIPkg>(package.Rollback);
        Assert.Equal(Bundled("picked.msi"), package.MSIPath);
        Assert.Null(package.TransformsPath);
        Assert.Equal(["a-other.msi", "a-other.msp", "a-other.mst"], package.GetAdjacentNodes().Select(n => n.Name).Order());
        Assert.Equal(Bundled("Rollback", "picked-old.msi"), rollback.MSIPath);
        Assert.True(package.IncludeAdjacentFiles);
        Assert.True(rollback.IncludeAdjacentFiles);
    }

    [Fact]
    public void A_patch_file_passes_the_build_check()
    {
        _package.PatchPath = _dir.CreateFile("fix.msp");
        Assert.Null(_package.Validate());

        _package.PatchPath = Path.Combine(_dir.Path, "missing.msp");
        Assert.Equal("The specified patch file does not exist.", _package.Validate());
    }

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_originalDirectory);
        _dir.Dispose();
    }
}
