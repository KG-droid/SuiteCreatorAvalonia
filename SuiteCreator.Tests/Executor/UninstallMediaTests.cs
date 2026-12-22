using AvaloniaEdit.Document;
using SuiteCreator.Tests.Helpers;
using SuiteCreator.Tests.UserPopup;
using SuiteCreatorAvalonia.Enums;
using SuiteCreatorAvalonia.Models.Common;
using SuiteCreatorAvalonia.Models.Common.TreeNodes;
using SuiteCreatorAvalonia.Models.Events;
using SuiteCreatorAvalonia.Models.Package;
using SuiteCreatorAvalonia.Models.Rules;
using SuiteExecutor;
using SuiteOperations;
using SuiteOperations.Events;
using SuiteOperations.Package;
using ExecSuiteAction = SuiteExecutor.SuiteAction;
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
        _mediaDir = Path.Combine(_dir.Path, "Uninstall Media"); // The real one is under Program Files, so has a space too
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

    /// <summary>Creates the media, removes the suite's own folder, and returns the config the uninstall would load.</summary>
    private SuiteExecConfig DeployThenLoadUninstall()
    {
        SuitePipeline.BuildToJson(_project, _suiteDir);
        Suite deployment = new(Path.Combine(_suiteDir, "SuiteConfig.scfg"));
        deployment.ResolveExtractedPaths();
        deployment.CreateUninstallMedia(_mediaDir);

        Suite uninstall = new(Path.Combine(_mediaDir, "SuiteConfig.scfg"));
        Directory.Delete(_suiteDir, recursive: true);
        uninstall.Action = ExecSuiteAction.Removal;
        uninstall.ResolveExtractedPaths();
        return uninstall.Config;
    }

    [Fact]
    public Task A_script_scheduled_for_uninstall_keeps_its_script_file_supporting_files_and_linked_package() => OnUiThread(() =>
    {
        PowerShell script = AddScript("Clean up", Sequence.DuringRemoveBeforeStage);
        script.LinkedPackageId = _package.Id;
        AddSuiteFile($@"PowerShell\{script.Id}\cleanup.ps1", "script");
        AddSuiteFile($@"PowerShell\{script.Id}\Support\sub\data.txt", "data");
        AddSuiteFile($@"Package\{_package.Id}\conf\app.txt", "config");

        PowerShellExecEvent loaded = Assert.Single(DeployThenLoadUninstall().PowerShellEvents);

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

        Assert.Empty(DeployThenLoadUninstall().PowerShellEvents);
        Assert.False(Directory.Exists(Path.Combine(_mediaDir, "PowerShell")));
    });

    [Fact]
    public Task Files_left_by_a_previous_version_of_the_suite_are_cleared() => OnUiThread(() =>
    {
        PowerShell nowTyped = AddScript("Now typed", Sequence.DuringRemoveBeforeStage, text: "Write-Output 'typed'");
        PowerShell renamed = AddScript("Renamed", Sequence.DuringRemoveBeforeStage);
        AddSuiteFile($@"PowerShell\{renamed.Id}\new.ps1", "new");
        _dir.CreateFile($@"Uninstall Media\PowerShell\{nowTyped.Id}\old.ps1", "old");
        _dir.CreateFile($@"Uninstall Media\PowerShell\{renamed.Id}\a-old.ps1", "old");

        List<PowerShellExecEvent> loaded = DeployThenLoadUninstall().PowerShellEvents;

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
        PowerShellExecEvent loaded = Assert.Single(DeployThenLoadUninstall().PowerShellEvents);

        loaded.ExecuteEvent();

        Assert.Equal("new", File.ReadAllText(Path.Combine(loaded.LinkedPackageDir!, "app.txt")).Trim());
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task A_bundled_exe_scheduled_for_uninstall_runs_from_the_uninstall_media(bool quotedByPackager) => OnUiThread(() =>
    {
        FileVar file = new(new FileSystemNode(@"C:\Source\cleanup.cmd"));
        Executable exe = new()
        {
            Command = quotedByPackager
                ? [new LiteralText("\""), file, new LiteralText("\" /silent")]
                : [file, new LiteralText(" /silent")],
            Schedules = [new Schedule { EventStageId = _package.Id, StageSequence = Sequence.DuringRemoveAfterStage }],
        };
        _project.ExecutableEvents.Add(exe);
        AddSuiteFile($@"Executable\{exe.Id}\cleanup.cmd", "@echo %1> \"%~dp0ran.txt\"");

        ExecutableExecEvent loaded = Assert.Single(DeployThenLoadUninstall().ExecutableEvents);
        loaded.ExecuteEvent();

        Assert.Equal("/silent", File.ReadAllText(Path.Combine(_mediaDir, "Executable", exe.Id.ToString(), "ran.txt")).Trim());
    });

    [Fact]
    public Task An_exe_already_on_the_device_is_left_as_it_was_typed() => OnUiThread(() =>
    {
        _project.ExecutableEvents.Add(new Executable
        {
            Command = [new LiteralText(@"C:\Windows\System32\cmd.exe /c exit 0")],
            Schedules = [new Schedule { EventStageId = _package.Id, StageSequence = Sequence.DuringRemoveAfterStage }],
        });

        ExecutableExecEvent loaded = Assert.Single(DeployThenLoadUninstall().ExecutableEvents);

        Assert.Equal(@"C:\Windows\System32\cmd.exe /c exit 0", Assert.Single(loaded.Command!).GetValue());
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task A_package_uninstalls_with_its_own_files_from_the_uninstall_media(bool quotedByPackager) => OnUiThread(() =>
    {
        FileVar uninstaller = new(new FileSystemNode(@"C:\Source\uninstall.cmd"));
        FileVar argument = new(new FileSystemNode(@"C:\Source\second.cmd"));
        LiteralText quote = new("\"");
        _package.Files = [new FileSystemNode("PackageRoot", [uninstaller.Node, new FileSystemNode("tools", [argument.Node])])];
        _package.RemovalType = OtherRemovalType.CMD;
        _package.Removal = new OtherCMDRemoval
        {
            RemoveCommands = quotedByPackager
                ? [[quote, uninstaller, new LiteralText("\" /silent")], [new LiteralText("cmd.exe /d /c \""), argument, new LiteralText("\" /quiet")]]
                : [[uninstaller, new LiteralText(" /silent")], [new LiteralText("cmd.exe /d /c "), argument, new LiteralText(" /quiet")]],
        };
        // The uninstall waits until the package is no longer detected, so look for something that's never there.
        RuleSet detection = new("Detection");
        detection.Rules.Add(new Rule
        {
            Type = RuleType.File,
            DetectionType = DetectionTypes.Exists,
            BasePath = [new LiteralText(Path.Combine(_dir.Path, "never.exe"))],
        });
        _project.RuleSets.Add(detection);
        _package.DetectionRuleSetId = detection.Id;
        AddSuiteFile($@"Package\{_package.Id}\uninstall.cmd", "@echo %1> \"%~dp0first.txt\"");
        AddSuiteFile($@"Package\{_package.Id}\tools\second.cmd", "@echo %1> \"%~dp0second.txt\"");

        OtherExec loaded = Assert.IsType<OtherExec>(Assert.Single(DeployThenLoadUninstall().Packages));
        loaded.ExecuteUninstall();

        Assert.StartsWith(_mediaDir, loaded.SourceDir);
        Assert.Equal("/silent", File.ReadAllText(Path.Combine(loaded.SourceDir!, "first.txt")).Trim());
        Assert.Equal("/quiet", File.ReadAllText(Path.Combine(loaded.SourceDir!, "tools", "second.txt")).Trim());
    });

    public void Dispose()
    {
        // Suite makes its own folder the current directory, which would stop that folder being deleted.
        Directory.SetCurrentDirectory(_originalDirectory);
        _dir.Dispose();
    }
}
