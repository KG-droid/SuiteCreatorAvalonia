using AvaloniaEdit.Document;
using SuiteCreator.Tests.Helpers;
using SuiteCreator.Tests.UserPopup;
using SuiteCreatorAvalonia.Enums;
using SuiteCreatorAvalonia.Models.Common;
using SuiteCreatorAvalonia.Models.Events;
using SuiteCreatorAvalonia.Models.Package;
using SuiteCreatorAvalonia.Models.Rules;
using SuiteCreatorAvalonia.Services;
using Environment = SuiteCreatorAvalonia.Models.Events.Environment;
using PowerShell = SuiteCreatorAvalonia.Models.Events.PowerShell;

namespace SuiteCreator.Tests;

/// <summary>
/// Follows what an editor in the Creator does with each event and package: add it, fill in every field on the
/// copy the editor is given, send it back through SuiteCoreManager's Update method, save the project file, then
/// open the file in a fresh SuiteCoreManager and check every field came back. A property missed in a model's
/// Clone or UpdateFrom, or one that doesn't serialize, fails here.
///
/// This covers everything from the editor's copy to the .sctp file. It doesn't check that each field in the
/// window is bound to the right property.
/// </summary>
// SuiteCoreManager saves and loads a PowerShell script or rule's TextDocument on Avalonia's UI thread,
// so these run on the headless app's dispatcher; without one they wait forever.
[Collection("Popup UI")]
public class ProjectSaveLoadTests(PopupSessionFixture fixture)
{
    // Only the Func<Task<TResult>> overload of Dispatch keeps the dispatcher running until the body finishes; a bare
    // Func<Task> binds to Func<TResult> and returns at the first await, so Load's UI-thread work never runs.
    private Task OnUiThread(Func<Task> body) => fixture.Session.Dispatch(async () => { await body(); return true; }, CancellationToken.None);

    private const string RuntimeState = "set by the executor at run time, never by the editor";
    private const string DerivedAtBuild = "derived by SuiteBuilder at build time";
    private const string NotUsedByRemoval = "inherited from OtherCore, but a removal package has no field for it";

    // NotSaved lists properties that are meant to be dropped, with the reason. Add to it only when that's by design.
    public sealed record Case(
        Func<SuiteCoreManager, object> New,
        Action<object> SetComplexFields,
        Action<SuiteCoreManager, object> Update,
        Func<SuiteCoreManager, object> GetSaved,
        Dictionary<string, string>? NotSaved = null);

    private static Case Pkg<T>(Action<T>? complex = null, Dictionary<string, string>? notSaved = null) where T : PackageBase => new(
        m => m.NewPackage(typeof(T), "Package"),
        o => complex?.Invoke((T)o),
        (m, o) => m.UpdatePackage((PackageBase)o),
        m => m.GetPackages().Single(),
        notSaved);

    private static readonly Dictionary<string, Case> Cases = new()
    {
        ["Cert"] = new(m => m.NewCertEvent(), _ => { }, (m, o) => m.UpdateCertEvent((Cert)o), m => m.GetCertEvents().Single()),
        ["SystemFont"] = new(m => m.NewFontEvent(), _ => { }, (m, o) => m.UpdateFontEvent((SystemFont)o), m => m.GetFontEvents().Single()),
        ["Driver"] = new(m => m.NewDriverEvent(), _ => { }, (m, o) => m.UpdateDriverEvent((Driver)o), m => m.GetDriverEvents().Single()),
        ["Environment"] = new(m => m.NewEnvironmentEvent(), _ => { }, (m, o) => m.UpdateEnvironmentEvent((Environment)o), m => m.GetEnvironmentEvents().Single()),
        ["Executable"] = new(m => m.NewExecutableEvent(),
            o => ((Executable)o).Command = new List<VariableText> { new LiteralText("cmd.exe /c exit 0") },
            (m, o) => m.UpdateExecutableEvent((Executable)o), m => m.GetExecutableEvents().Single()),
        ["BrowserExt"] = new(m => m.NewExtensionEvent(), _ => { }, (m, o) => m.UpdateExtensionEvent((BrowserExt)o), m => m.GetExtensionEvents().Single()),
        ["FileSysIO"] = new(m => m.NewFileEvent(),
            o =>
            {
                FileSysIO f = (FileSysIO)o;
                f.SourcePath = new List<VariableText> { new LiteralText(@"C:\Source\file.txt") };
                f.DestinationPath = new List<VariableText> { new LiteralText(@"C:\Destination") };
            },
            (m, o) => m.UpdateFileEvent((FileSysIO)o), m => m.GetFileEvents().Single(),
            new() { ["TargetsName"] = DerivedAtBuild }),
        ["PowerShell"] = new(m => m.NewPowerShellEvent(),
            o => ((PowerShell)o).ScriptDoc = new TextDocument("Write-Output 'saved'"),
            (m, o) => m.UpdatePowerShellEvent((PowerShell)o), m => m.GetPowerShellEvents().Single(),
            new() { ["SupportFilesDir"] = RuntimeState }),
        ["Registry"] = new(m => m.NewRegistryEvent(), _ => { }, (m, o) => m.UpdateRegistryEvent((Registry)o), m => m.GetRegistryEvents().Single()),
        ["ServiceClosure"] = new(m => m.NewServiceClosureEvent(), _ => { }, (m, o) => m.UpdateServiceClosureEvent((ServiceClosure)o), m => m.GetServiceClosureEvents().Single()),
        ["ProcessClosure"] = new(m => m.NewProcessClosureEvent(), _ => { }, (m, o) => m.UpdateProcessClosureEvent((ProcessClosure)o), m => m.GetProcessClosureEvents().Single()),
        ["Shortcut"] = new(m => m.NewShortcutEvent(), _ => { }, (m, o) => m.UpdateShortcutEvent((Shortcut)o), m => m.GetShortcutEvents().Single()),

        ["MSIPkg"] = Pkg<MSIPkg>(),
        ["MSIRemoval"] = Pkg<MSIRemoval>(),
        // MSIxFile is derived from MSIxPath (its file name), as the editor sets it.
        ["MSIxPkg"] = Pkg<MSIxPkg>(p => p.MSIxPath = @"C:\Packages\Contoso.msix"),
        ["MSIxRemoval"] = Pkg<MSIxRemoval>(),
        ["OtherPkg"] = Pkg<OtherPkg>(p => p.InstallCommand = new List<VariableText> { new LiteralText("setup.exe /quiet") }),
        ["OtherRemovalPkg"] = Pkg<OtherRemovalPkg>(notSaved: new()
        {
            ["RollbackDetectionRuleSetId"] = NotUsedByRemoval,
            ["RollbackInstallType"] = NotUsedByRemoval,
            ["RollbackPowerShellScriptPath"] = NotUsedByRemoval,
            ["RollbackPowerShellScriptArgs"] = NotUsedByRemoval,
            ["RemovePowerShellScriptPath"] = NotUsedByRemoval,
            ["RemovePowerShellScriptArgs"] = NotUsedByRemoval,
        }),
    };

    public static TheoryData<string> CaseNames()
    {
        TheoryData<string> data = new();
        foreach (string name in Cases.Keys) data.Add(name);
        return data;
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public Task Every_field_entered_in_the_editor_is_saved_to_the_project_file(string caseName) => OnUiThread(async () =>
    {
        Case testCase = Cases[caseName];
        using TempDir dir = new();
        string projectFile = Path.Combine(dir.Path, "Project.sctp");
        SuiteCoreManager manager = new();

        try
        {
            object edited = testCase.New(manager);
            FillKeepingId(edited);
            testCase.SetComplexFields(edited);
            testCase.Update(manager, edited);
            Assert.True(manager.HasUnsavedChanges, "Editing the fields didn't mark the project as changed.");

            await manager.SaveAsync(projectFile);
            Assert.False(manager.HasUnsavedChanges);

            SuiteCoreManager reopened = new();
            await reopened.LoadAsync(projectFile);
            object saved = testCase.GetSaved(reopened);

            Assert.IsType(edited.GetType(), saved);
            List<string> diffs = PropertyComparer.Differences(edited, saved, edited.GetType(), testCase.NotSaved?.Keys.ToList() ?? []);
            Assert.True(diffs.Count == 0, $"{caseName} lost data between the editor and the project file:\n  " + string.Join("\n  ", diffs));
        }
        finally
        {
            await DiscardAsync(manager, dir);
        }
    });

    [Fact]
    public Task Build_and_popup_settings_are_saved_to_the_project_file() => OnUiThread(async () =>
    {
        using TempDir dir = new();
        string projectFile = Path.Combine(dir.Path, "Project.sctp");
        SuiteCoreManager manager = new();

        try
        {
            Build build = ModelFiller.Fill(manager.GetBuildSettings());
            Popup popup = ModelFiller.Fill(manager.GetPopupSettings());
            manager.UpdateBuildSettings(build);
            manager.UpdatePopupSettings(popup);
            await manager.SaveAsync(projectFile);

            SuiteCoreManager reopened = new();
            await reopened.LoadAsync(projectFile);

            List<string> diffs = PropertyComparer.Differences(build, reopened.GetBuildSettings(), typeof(Build), []).Select(d => "Build." + d)
                .Concat(PropertyComparer.Differences(popup, reopened.GetPopupSettings(), typeof(Popup), []).Select(d => "Popup." + d))
                .ToList();
            Assert.True(diffs.Count == 0, "Settings lost between the editor and the project file:\n  " + string.Join("\n  ", diffs));
        }
        finally
        {
            await DiscardAsync(manager, dir);
        }
    });

    [Fact]
    public Task Rule_sets_and_every_rule_field_are_saved_to_the_project_file() => OnUiThread(async () =>
    {
        using TempDir dir = new();
        string projectFile = Path.Combine(dir.Path, "Project.sctp");
        SuiteCoreManager manager = new();

        try
        {
            RuleSet edited = manager.NewRuleSet("Detection");
            Rule fileRule = ModelFiller.Fill(new Rule());
            fileRule.Type = RuleType.File;
            fileRule.BasePath = new List<VariableText> { new LiteralText(@"C:\Program Files\Contoso\app.exe") };
            Rule psRule = ModelFiller.Fill(new Rule());
            psRule.Type = RuleType.PowerShell;
            psRule.Script = new TextDocument("Write-Output $true");
            edited.Rules.Add(fileRule);
            edited.Rules.Add(new RuleOperator { Type = RuleType.OR });
            edited.Rules.Add(psRule);
            manager.UpdateRuleSet(edited);
            await manager.SaveAsync(projectFile);

            SuiteCoreManager reopened = new();
            await reopened.LoadAsync(projectFile);
            RuleSet saved = reopened.GetRuleSets().Single(r => r.Id == edited.Id);

            Assert.Equal("Detection", saved.Name);
            Assert.Equal(edited.Rules.Select(r => (r.GetType(), r.Type, r.Id)), saved.Rules.Select(r => (r.GetType(), r.Type, r.Id)));
            // A File rule has no script, and an empty script document loads back empty rather than null.
            List<string> diffs = PropertyComparer.Differences(fileRule, saved.Rules[0], typeof(Rule), ["Script"]).Select(d => "File rule." + d)
                .Concat(PropertyComparer.Differences(psRule, saved.Rules[2], typeof(Rule), []).Select(d => "PowerShell rule." + d))
                .ToList();
            Assert.True(diffs.Count == 0, "Rules lost between the editor and the project file:\n  " + string.Join("\n  ", diffs));
        }
        finally
        {
            await DiscardAsync(manager, dir);
        }
    });

    [Fact]
    public Task Undoing_an_edit_clears_the_unsaved_changes_flag() => OnUiThread(async () =>
    {
        using TempDir dir = new();
        SuiteCoreManager manager = new();

        try
        {
            Cert original = manager.NewCertEvent();
            await manager.SaveAsync(Path.Combine(dir.Path, "Project.sctp"));

            Cert edited = original.Clone();
            edited.Thumbprint = "ABCDEF";
            manager.UpdateCertEvent(edited);
            Assert.True(manager.HasUnsavedChanges);

            manager.UpdateCertEvent(original);
            Assert.False(manager.HasUnsavedChanges);
        }
        finally
        {
            await DiscardAsync(manager, dir);
        }
    });

    [Fact]
    public Task Every_project_event_and_package_type_has_a_save_case() => OnUiThread(async () =>
    {
        using TempDir dir = new();
        SuiteCoreManager manager = new();
        HashSet<Type> covered;
        try
        {
            covered = Cases.Values.Select(c => c.New(manager).GetType()).ToHashSet();
        }
        finally
        {
            await DiscardAsync(manager, dir);
        }

        List<string> missing = BuildImportRoundTripTests.ProjectModelTypes()
            .Where(t => !covered.Contains(t))
            .Select(t => t.FullName!)
            .ToList();

        Assert.True(missing.Count == 0, "Add a case to ProjectSaveLoadTests.Cases for:\n  " + string.Join("\n  ", missing));
    });

    // The editor's copy keeps the id it was given; that's how Update finds the item to change.
    private static void FillKeepingId(object model)
    {
        var idProp = model.GetType().GetProperty("Id")!;
        object? id = idProp.GetValue(model);
        ModelFiller.Fill(model);
        idProp.SetValue(model, id);
    }

    // Saving cancels the pending auto-save and deletes the auto-save file, so a failed test can't leave a
    // recovery prompt behind in the real %LOCALAPPDATA%\SuiteCreator\AutoSaves folder.
    private static async Task DiscardAsync(SuiteCoreManager manager, TempDir dir) =>
        await manager.SaveAsync(Path.Combine(dir.Path, "Discard.sctp"));
}
