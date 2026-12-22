using AvaloniaEdit.Document;
using SuiteCreator.Tests.Helpers;
using SuiteCreator.Tests.UserPopup;
using SuiteCreatorAvalonia.Enums;
using SuiteCreatorAvalonia.Models.Common;
using SuiteCreatorAvalonia.Models.Package;
using SuiteExecutor;
using SuiteOperations.Events;
using PowerShell = SuiteCreatorAvalonia.Models.Events.PowerShell;

namespace SuiteCreator.Tests.Executor;

/// <summary>
/// The uninstall media a deployment leaves behind must hold everything the later uninstall needs, because the
/// suite's own cache folder has gone by then. These build a config, lay out the extracted suite folder as the
/// builder does, create the media, delete the suite folder and then load the media as an uninstall would.
/// </summary>
// Suite loads script text on Avalonia's UI thread and changes the process's current directory, so these run on
// the headless app's dispatcher, in the collection that never runs alongside other tests.
[Collection("Popup UI")]
public sealed class UninstallMediaTests : IDisposable
{
    private readonly PopupSessionFixture _fixture;
    private readonly TempDir _dir = new();
    private readonly string _originalDirectory = Directory.GetCurrentDirectory();
    private readonly string _suiteDir;
    private readonly string _mediaDir;
    private readonly SuiteProjectConfig _project = new();
    private readonly OtherPkg _package = new() { Name = "Other", InstallCommand = [new LiteralText("setup.exe")] };

    public UninstallMediaTests(PopupSessionFixture fixture)
    {
        _fixture = fixture;
        _suiteDir = Path.Combine(_dir.Path, "Suite");
        _mediaDir = Path.Combine(_dir.Path, "Media");
        Directory.CreateDirectory(_suiteDir);
        _project.BuildSettings.LogDir = Path.Combine(_dir.Path, "Logs");
        _project.Packages.Add(_package);
    }

    private Task OnUiThread(Action body) => _fixture.Session.Dispatch(body, CancellationToken.None);

    private PowerShell AddScript(string name, Sequence sequence, string? text = null)
    {
        PowerShell script = new()
        {
            ScriptName = name,
            ScriptDoc = text == null ? null : new TextDocument(text),
            Context = Contexts.System,
            Schedules = [new Schedule { EventStageId = _package.Id, StageSequence = sequence }],
        };
        _project.PowerShellEvents.Add(script);
        return script;
    }

    private void AddSuiteFile(string relativePath, string content) => _dir.CreateFile(Path.Combine("Suite", relativePath), content);

    /// <summary>Creates the media, removes the suite's own folder, and returns the scripts the uninstall would load.</summary>
    private List<PowerShellExecEvent> DeployThenLoadUninstall()
    {
        SuitePipeline.BuildToJson(_project, _suiteDir);
        Suite deployment = new(Path.Combine(_suiteDir, "SuiteConfig.scfg"));
        deployment.ResolveExtractedPaths();
        deployment.CreateUninstallMedia(_mediaDir);

        Suite uninstall = new(Path.Combine(_mediaDir, "SuiteConfig.scfg"));
        Directory.Delete(_suiteDir, recursive: true);
        uninstall.ResolveExtractedPaths();
        return uninstall.Config.PowerShellEvents;
    }

    [Fact]
    public Task A_script_scheduled_for_uninstall_keeps_its_script_file_supporting_files_and_linked_package() => OnUiThread(() =>
    {
        PowerShell script = AddScript("Clean up", Sequence.DuringRemoveBeforeStage);
        script.LinkedPackageId = _package.Id;
        AddSuiteFile($@"PowerShell\{script.Id}\cleanup.ps1", "script");
        AddSuiteFile($@"PowerShell\{script.Id}\Support\sub\data.txt", "data");
        AddSuiteFile($@"Package\{_package.Id}\conf\app.txt", "config");

        PowerShellExecEvent loaded = Assert.Single(DeployThenLoadUninstall());

        Assert.StartsWith(_mediaDir, loaded.ScriptPath);
        Assert.Equal("script", File.ReadAllText(loaded.ScriptPath!));
        Assert.Equal("data", File.ReadAllText(Path.Combine(loaded.SupportFilesDir!, "sub", "data.txt")));
        Assert.Equal("config", File.ReadAllText(Path.Combine(loaded.LinkedPackageDir!, "conf", "app.txt")));
    });

    [Fact]
    public Task Files_of_a_script_that_only_runs_during_install_are_not_kept() => OnUiThread(() =>
    {
        PowerShell script = AddScript("Install only", Sequence.DuringInstallBeforeStage);
        AddSuiteFile($@"PowerShell\{script.Id}\install.ps1", "script");

        Assert.Empty(DeployThenLoadUninstall());
        Assert.False(Directory.Exists(Path.Combine(_mediaDir, "PowerShell")));
    });

    [Fact]
    public Task Files_left_by_a_previous_version_of_the_suite_are_cleared() => OnUiThread(() =>
    {
        PowerShell nowTyped = AddScript("Now typed", Sequence.DuringRemoveBeforeStage, text: "Write-Output 'typed'");
        PowerShell renamed = AddScript("Renamed", Sequence.DuringRemoveBeforeStage);
        AddSuiteFile($@"PowerShell\{renamed.Id}\new.ps1", "new");
        _dir.CreateFile($@"Media\PowerShell\{nowTyped.Id}\old.ps1", "old");
        _dir.CreateFile($@"Media\PowerShell\{renamed.Id}\a-old.ps1", "old");

        List<PowerShellExecEvent> loaded = DeployThenLoadUninstall();

        Assert.True(string.IsNullOrEmpty(loaded.Single(e => e.Id == nowTyped.Id).ScriptPath));
        Assert.Equal("new.ps1", Path.GetFileName(loaded.Single(e => e.Id == renamed.Id).ScriptPath));
    });

    [AdminFact]
    public Task A_linked_script_file_runs_from_the_uninstall_media() => OnUiThread(() =>
    {
        PowerShell script = AddScript("Clean up", Sequence.DuringRemoveBeforeStage);
        script.LinkedPackageId = _package.Id;
        AddSuiteFile($@"PowerShell\{script.Id}\cleanup.ps1", "Get-Content \"$PSScriptRoot\\new.txt\" | Set-Content .\\app.txt");
        AddSuiteFile($@"PowerShell\{script.Id}\Support\new.txt", "new");
        AddSuiteFile($@"Package\{_package.Id}\app.txt", "old");
        PowerShellExecEvent loaded = Assert.Single(DeployThenLoadUninstall());

        loaded.ExecuteEvent();

        Assert.Equal("new", File.ReadAllText(Path.Combine(loaded.LinkedPackageDir!, "app.txt")).Trim());
    });

    public void Dispose()
    {
        // Suite makes its own folder the current directory, which would stop that folder being deleted.
        Directory.SetCurrentDirectory(_originalDirectory);
        _dir.Dispose();
    }
}
