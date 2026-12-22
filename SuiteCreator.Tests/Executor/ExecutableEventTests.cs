using Logger;
using SuiteCreator.Tests.Helpers;
using SuiteCreatorAvalonia.Models.Common;
using SuiteCreatorModels.Enums;
using SuiteOperations.Events;

namespace SuiteCreator.Tests.Executor;

public sealed class ExecutableEventTests : IDisposable
{
    private readonly TempDir _dir = new();

    /// <summary>Runs a command that prints its current directory, and returns the suite log.</summary>
    private string LogOfCommandRunIn(List<VariableText>? workingDir)
    {
        string logPath = Path.Combine(_dir.Path, "suite.log");
        ExecutableExecEvent ev = new(new Log(logPath))
        {
            Command = [new LiteralText(Path.Combine(Environment.SystemDirectory, "cmd.exe") + " /d /c cd")],
            WorkingDIR = workingDir,
        };
        ev.ExecuteEvent();
        return File.ReadAllText(logPath);
    }

    [Theory]
    [InlineData(@"\Common Files")]
    [InlineData("Common Files")]
    public void A_working_directory_can_start_with_a_variable(string rest)
    {
        string expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Common Files");

        string log = LogOfCommandRunIn([new SpecialDIR(SpecialFolderVar.ProgramFiles), new LiteralText(rest)]);

        Assert.Contains($"Output: {expected}", log);
    }

    [Fact]
    public void A_typed_working_directory_is_used_as_it_is()
    {
        Assert.Contains($"Output: {_dir.Path}", LogOfCommandRunIn([new LiteralText(_dir.Path)]));
    }

    [Fact]
    public void Without_a_working_directory_the_folder_of_the_exe_is_used()
    {
        Assert.Contains($"Output: {Environment.SystemDirectory}", LogOfCommandRunIn(null), StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose() => _dir.Dispose();
}
