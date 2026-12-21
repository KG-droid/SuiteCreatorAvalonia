using AvaloniaEdit.Document;
using Logger;
using SuiteCreator.Tests.Helpers;
using SuiteCreatorAvalonia.Enums;
using SuiteOperations.Events;

namespace SuiteCreator.Tests.PowerShellTests;

// The event SuiteExecutor runs for a PowerShell step. The System context relaunches powershell.exe with
// "runas", which only runs without a UAC prompt from an elevated process, so those tests need admin.
// The User context runs the script in each logged-on user's session, which needs SYSTEM, so it isn't covered.
public sealed class PowerShellEventTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly string _logPath;
    private readonly string _supportDir;

    public PowerShellEventTests()
    {
        _logPath = Path.Combine(_dir.Path, "suite.log");
        _supportDir = Path.Combine(_dir.Path, "Support");
        Directory.CreateDirectory(_supportDir);
    }

    private PowerShellExecEvent Event(string? script, string? args = null, string? scriptPath = null) => new(new Log(_logPath))
    {
        ScriptName = "Test script",
        ScriptDoc = script is null ? null : new TextDocument(script),
        ScriptPath = scriptPath,
        ScriptArgs = args,
        SupportFilesDir = _supportDir,
        Context = Contexts.System,
    };

    private string LogText => File.Exists(_logPath) ? File.ReadAllText(_logPath) : string.Empty;

    [Fact]
    public void Without_a_script_the_event_fails_before_starting_PowerShell()
    {
        PowerShellExecEvent ev = Event(script: null);

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(ev.ExecuteEvent);
        Assert.Equal("No PowerShell script provided.", ex.Message);
    }

    [AdminFact]
    public void An_embedded_script_runs_with_its_arguments_in_the_support_folder_and_its_output_is_logged()
    {
        File.WriteAllText(Path.Combine(_supportDir, "data.txt"), "support file content");
        PowerShellExecEvent ev = Event(
            "param($Name)\nWrite-Output \"Hello $Name\"\nGet-Content .\\data.txt | Set-Content .\\copied.txt\nWrite-Output 'second line'",
            args: "-Name World");

        ev.ExecuteEvent();

        Assert.Contains("Hello World", LogText);
        Assert.Contains("second line", LogText);
        Assert.Contains("PowerShell script completed successfully", LogText);
        Assert.Equal("support file content", File.ReadAllText(Path.Combine(_supportDir, "copied.txt")).Trim());
        Assert.Equal(["copied.txt", "data.txt"], Directory.GetFiles(_supportDir).Select(Path.GetFileName).Order());
    }

    [AdminFact]
    public void A_linked_script_file_is_run_instead_of_the_embedded_text()
    {
        string linked = Path.Combine(_dir.Path, "linked.ps1");
        File.WriteAllText(linked, "Write-Output 'from the linked file'");
        PowerShellExecEvent ev = Event("Write-Output 'from the editor'", scriptPath: linked);

        ev.ExecuteEvent();

        Assert.Contains("from the linked file", LogText);
        Assert.DoesNotContain("from the editor", LogText);
        Assert.True(File.Exists(linked));
    }

    [AdminFact]
    public void A_non_zero_exit_code_fails_the_event()
    {
        PowerShellExecEvent ev = Event("Write-Output 'about to fail'\nexit 3");

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(ev.ExecuteEvent);
        Assert.Contains("exited with code 3", ex.Message);
        Assert.Contains("about to fail", LogText);
    }

    public void Dispose() => _dir.Dispose();
}
