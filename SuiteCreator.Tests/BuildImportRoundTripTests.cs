using AvaloniaEdit.Document;
using SuiteCreator.Tests.Helpers;
using SuiteCreatorAvalonia.Enums;
using SuiteCreatorAvalonia.Models.Common;
using SuiteCreatorAvalonia.Models.Events;
using SuiteCreatorAvalonia.Models.Package;
using SuiteCreatorAvalonia.Models.Rules;
using SuiteOperations.Events;
using SuiteOperations.Package;
using System.Reflection;
using Environment = SuiteCreatorAvalonia.Models.Events.Environment;
using PowerShell = SuiteCreatorAvalonia.Models.Events.PowerShell;

namespace SuiteCreator.Tests;

/// <summary>
/// Builds each event and package type through SuiteBuilder's config mapping, serializes it as SuiteConfig.scfg,
/// and imports it back through SuiteImport, then checks every property survived. A property added to a model
/// but missed in SuiteBuilder.cs or SuiteImport.cs fails here.
///
/// NotRoundTripped lists properties that are meant to differ, with the reason. Add to it only when the
/// difference is by design (a bundled path, a value derived at build time, runtime-only state).
/// </summary>
public class BuildImportRoundTripTests
{
    private const string BundledPath = "a path resolved from the bundled suite folder, never stored";
    private const string RuntimeState = "set by the executor at run time";
    private const string DerivedAtBuild = "derived at build time from other fields";
    private const string NotUsedByRemoval = "shared with install packages through OtherCore, but OtherRemovalExec never reads it";

    public sealed record Case(
        Func<object> Create,
        Action<SuiteProjectConfig, object> Add,
        Func<SuiteProjectConfig, object> GetImported,
        Type ExecType,
        Dictionary<string, string> NotRoundTripped);

    private static readonly Dictionary<string, Case> Cases = new()
    {
        ["Environment"] = new(
            () => ModelFiller.Fill(new Environment()),
            (c, o) => c.EnvironmentEvents.Add((Environment)o),
            c => c.EnvironmentEvents.Single(),
            typeof(EnvExecEvent),
            new()),

        ["ProcessClosure"] = new(
            () => ModelFiller.Fill(new ProcessClosure()),
            (c, o) => c.ProcClosureEvents.Add((ProcessClosure)o),
            c => c.ProcClosureEvents.Single(),
            typeof(ProcClosureExecEvent),
            new()),

        ["ServiceClosure"] = new(
            () => ModelFiller.Fill(new ServiceClosure()),
            (c, o) => c.ServiceClosureEvents.Add((ServiceClosure)o),
            c => c.ServiceClosureEvents.Single(),
            typeof(ServiceClosureExecEvent),
            new()),

        ["Registry"] = new(
            () => { var r = ModelFiller.Fill(new Registry()); r.Action = RegAction.AddAmend; return r; },
            (c, o) => c.RegistryEvents.Add((Registry)o),
            c => c.RegistryEvents.Single(),
            typeof(RegExecEvent),
            new() { ["RegFilePath"] = BundledPath, ["KeyAlreadyExisted"] = RuntimeState }),

        ["Cert"] = new(
            () => { var x = ModelFiller.Fill(new Cert { Action = CertAction.Remove, Store = default }); x.Action = CertAction.Remove; return x; },
            (c, o) => c.CertEvents.Add((Cert)o),
            c => c.CertEvents.Single(),
            typeof(CertExecEvent),
            new() { ["FilePath"] = BundledPath }),

        ["Driver"] = new(
            () => { var d = ModelFiller.Fill(new Driver { Action = DriverAction.Remove }); d.Action = DriverAction.Remove; return d; },
            (c, o) => c.DriverEvents.Add((Driver)o),
            c => c.DriverEvents.Single(),
            typeof(DriverExecEvent),
            new() { ["InfPath"] = BundledPath }),

        ["SystemFont"] = new(
            () => { var f = ModelFiller.Fill(new SystemFont { Action = FontAction.Remove }); f.Action = FontAction.Remove; return f; },
            (c, o) => c.FontEvents.Add((SystemFont)o),
            c => c.FontEvents.Single(),
            typeof(FontExecEvent),
            new() { ["FontPath"] = BundledPath }),

        ["BrowserExt"] = new(
            () => { var b = ModelFiller.Fill(new BrowserExt()); b.Action = ExtAction.Uninstall; return b; },
            (c, o) => c.ExtensionEvents.Add((BrowserExt)o),
            c => c.ExtensionEvents.Single(),
            typeof(BrowserExExecEvent),
            new() { ["ExtPath"] = BundledPath }),

        ["Shortcut"] = new(
            () => { var s = ModelFiller.Fill(new Shortcut()); s.IsPathIcon = false; return s; },
            (c, o) => c.ShortcutEvents.Add((Shortcut)o),
            c => c.ShortcutEvents.Single(),
            typeof(ShortcutExecEvent),
            new() { ["IconPath"] = BundledPath }),

        ["FileSysIO"] = new(
            () =>
            {
                var f = ModelFiller.Fill(new FileSysIO());
                f.Action = FileSysIOAction.Copy;
                f.SourcePath = new List<VariableText> { new LiteralText(@"C:\Source\file.txt") };
                f.DestinationPath = new List<VariableText> { new LiteralText(@"C:\Destination") };
                return f;
            },
            (c, o) => c.FileEvents.Add((FileSysIO)o),
            c => c.FileEvents.Single(),
            typeof(FileExecEvent),
            new() { ["TargetsName"] = DerivedAtBuild }),

        ["Executable"] = new(
            () =>
            {
                var e = ModelFiller.Fill(new Executable());
                e.Command = new List<VariableText> { new LiteralText("cmd.exe /c exit 0") };
                return e;
            },
            (c, o) => c.ExecutableEvents.Add((Executable)o),
            c => c.ExecutableEvents.Single(),
            typeof(ExecutableExecEvent),
            new()),

        ["PowerShell"] = new(
            () =>
            {
                var ps = ModelFiller.Fill(new PowerShell());
                ps.ScriptDoc = new TextDocument("Write-Output 'round trip'");
                return ps;
            },
            (c, o) => c.PowerShellEvents.Add((PowerShell)o),
            c => c.PowerShellEvents.Single(),
            typeof(PowerShellExecEvent),
            new() { ["ScriptPath"] = BundledPath, ["SupportFilesDir"] = RuntimeState }),

        ["MSIRemoval"] = new(
            () => ModelFiller.Fill(new MSIRemoval()),
            (c, o) => c.Packages.Add((PackageBase)o),
            c => c.Packages.Single(),
            typeof(MSIRemovalExec),
            new() { ["RepairMsiPath"] = BundledPath }),

        ["MSIxRemoval"] = new(
            () => ModelFiller.Fill(new MSIxRemoval()),
            (c, o) => c.Packages.Add((PackageBase)o),
            c => c.Packages.Single(),
            typeof(MSIxRemovalExec),
            new()),

        ["OtherPkg"] = new(
            () =>
            {
                var p = ModelFiller.Fill(new OtherPkg());
                p.InstallCommand = new List<VariableText> { new LiteralText("setup.exe /quiet") };
                return p;
            },
            (c, o) => c.Packages.Add((PackageBase)o),
            c => c.Packages.Single(),
            typeof(OtherExec),
            new()
            {
                ["PowerShellScriptPath"] = BundledPath,
                ["RollbackPowerShellScriptPath"] = BundledPath,
                ["RemovePowerShellScriptPath"] = BundledPath,
            }),

        ["OtherRemovalPkg"] = new(
            () => ModelFiller.Fill(new OtherRemovalPkg()),
            (c, o) => c.Packages.Add((PackageBase)o),
            c => c.Packages.Single(),
            typeof(OtherRemovalExec),
            new()
            {
                ["PowerShellScriptPath"] = BundledPath,
                ["RollbackDetectionRuleSetId"] = NotUsedByRemoval,
                ["InstallType"] = NotUsedByRemoval,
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
    public async Task Every_property_survives_build_and_import(string caseName)
    {
        Case testCase = Cases[caseName];
        using TempDir work = new();
        SuiteProjectConfig project = new();
        object original = testCase.Create();
        testCase.Add(project, original);
        AddRuleSetsReferencedBy(original, project);

        SuiteProjectConfig imported = await SuitePipeline.RoundTripAsync(project, work.Path);

        object result = testCase.GetImported(imported);
        Assert.IsType(original.GetType(), result);
        Type compareAs = PropertyComparer.CommonBase(original.GetType(), testCase.ExecType);
        List<string> diffs = PropertyComparer.Differences(original, result, compareAs, testCase.NotRoundTripped.Keys);
        Assert.True(diffs.Count == 0,
            $"{caseName} lost data in build -> import (compared as {compareAs.Name}):\n  " + string.Join("\n  ", diffs));
    }

    // The builder resolves rule set names for packages, so every referenced id must exist in the project.
    private static void AddRuleSetsReferencedBy(object model, SuiteProjectConfig project)
    {
        foreach (PropertyInfo prop in model.GetType().GetProperties().Where(p => p.Name.EndsWith("RuleSetId")))
        {
            if (prop.GetValue(model) is Guid id)
                project.RuleSets.Add(new RuleSet($"{prop.Name} rules") { Id = id });
        }
    }

    [Fact]
    public async Task Project_name_rule_sets_and_build_settings_survive()
    {
        using TempDir work = new();
        SuiteProjectConfig project = new() { ProjectName = "Round trip suite" };

        SuiteProjectConfig imported = await SuitePipeline.RoundTripAsync(project, work.Path);

        Assert.Equal(project.ProjectName, imported.ProjectName);
        Assert.Empty(PropertyComparer.Differences(project.BuildSettings, imported.BuildSettings, typeof(Build), []));
        Assert.Empty(PropertyComparer.Differences(project.PopupSettings, imported.PopupSettings, typeof(Popup), []));
    }

    [Fact]
    public void Global_popup_condition_is_baked_into_the_exec_config()
    {
        var exec = SuitePipeline.Build(new SuiteProjectConfig(), globalPopupCondition: "$true");

        Assert.True(exec.HasGlobalPSCondition);
        Assert.Equal("$true", exec.GlobalPSCondition);
    }
}
