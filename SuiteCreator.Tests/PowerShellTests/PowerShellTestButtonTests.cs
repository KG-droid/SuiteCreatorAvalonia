using AvaloniaEdit.Document;
using SuiteCreator.Tests.Helpers;
using SuiteCreatorAvalonia.Enums;
using SuiteCreatorAvalonia.Models.Common.TreeNodes;
using SuiteCreatorAvalonia.Models.Rules;
using SuiteCreatorAvalonia.ViewModels;

namespace SuiteCreator.Tests.PowerShellTests;

// The Test button in the creator's PowerShell window. It runs Windows PowerShell 5.1 the way the suite
// does on the device, so what it shows should match what a rule or step sees there.
public class PowerShellTestButtonTests
{
    private static async Task<PowerShellWindowViewModel> RunAsync(string script, string? args = null, bool ruleMode = false, params string[] supportingFiles)
    {
        PowerShellWindowViewModel vm = new() { ScriptDoc = new TextDocument(script), ScriptArgs = args, IsRuleMode = ruleMode };
        foreach (string file in supportingFiles)
            vm.SupportingFiles.Add(new FileSystemNode(file));

        await vm.TestPowerShellScript();
        return vm;
    }

    [Fact]
    public async Task The_script_output_is_shown_one_item_per_line()
    {
        PowerShellWindowViewModel vm = await RunAsync("'hello'; ''; 1 + 1");

        Assert.Equal($"hello{Environment.NewLine}2", vm.ScriptOutput);
        Assert.True(vm.IsScriptOutputVisible);
        Assert.False(vm.IsScriptRunning);
    }

    [Fact]
    public async Task A_script_with_no_output_reports_success()
    {
        PowerShellWindowViewModel vm = await RunAsync("$x = 5");

        Assert.Equal("Successfully executed", vm.ScriptOutput);
    }

    [Fact]
    public async Task A_script_that_throws_shows_the_error()
    {
        PowerShellWindowViewModel vm = await RunAsync("'before'; throw 'boom'");

        Assert.StartsWith($"before{Environment.NewLine}An error occurred: boom", vm.ScriptOutput);
        Assert.False(vm.IsScriptRunning);
    }

    [Fact]
    public async Task A_non_zero_exit_code_is_shown_as_an_error()
    {
        PowerShellWindowViewModel vm = await RunAsync("exit 3");

        Assert.Equal("An error occurred: the script exited with code 3", vm.ScriptOutput);
    }

    [Fact]
    public async Task Non_terminating_errors_are_shown_even_though_the_script_succeeds()
    {
        PowerShellWindowViewModel vm = await RunAsync("'ok'; Write-Error 'minor problem'");

        Assert.StartsWith($"ok{Environment.NewLine}Errors (the script still exited with 0):", vm.ScriptOutput);
        Assert.Contains("WriteErrorException", vm.ScriptOutput);
    }

    [Fact]
    public async Task It_runs_Windows_PowerShell_5_1_like_the_device()
    {
        PowerShellWindowViewModel vm = await RunAsync("$PSVersionTable.PSVersion.Major");

        Assert.Equal("5", vm.ScriptOutput);
    }

    [Fact]
    public async Task PowerShell_7_only_syntax_fails_here_as_it_would_on_the_device()
    {
        PowerShellWindowViewModel vm = await RunAsync("$v = $null ?? 'fallback'; $v");

        Assert.StartsWith("An error occurred:", vm.ScriptOutput);
    }

    [Fact]
    public async Task Write_Host_lines_are_shown_because_a_rule_on_the_device_reads_them_too()
    {
        const string script = "Write-Host 'checking...'; Write-Output $true";
        PowerShellWindowViewModel vm = await RunAsync(script, ruleMode: true);
        RuleResult rule = PowerShellRuleTests.PsRule(script).IsMet();

        Assert.Equal($"checking...{Environment.NewLine}True", vm.ScriptOutput);
        Assert.False(rule.IsMet);
        Assert.Contains(vm.ScriptOutput!, rule.Summary);
    }

    [Fact]
    public async Task Script_arguments_are_passed_for_an_event_but_not_for_a_rule()
    {
        const string script = "param($Name = 'nobody') \"Hello $Name\"";

        Assert.Equal("Hello World", (await RunAsync(script, "-Name World")).ScriptOutput);
        Assert.Equal("Hello nobody", (await RunAsync(script, "-Name World", ruleMode: true)).ScriptOutput);
    }

    [Fact]
    public async Task Supporting_files_are_available_by_relative_path()
    {
        using TempDir dir = new();
        string data = dir.CreateFile("data.txt", "support file content");

        PowerShellWindowViewModel vm = await RunAsync("Get-Content .\\data.txt", supportingFiles: data);

        Assert.Equal("support file content", vm.ScriptOutput);
        Assert.True(File.Exists(data));
    }

    [Fact]
    public async Task An_empty_script_does_nothing()
    {
        PowerShellWindowViewModel vm = await RunAsync("   ");

        Assert.Null(vm.ScriptOutput);
    }
}
