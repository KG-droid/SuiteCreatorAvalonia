using System.Diagnostics;
using System.Security.Principal;
using System.Xml.Linq;
using SuiteCreator.Tests.Helpers;
using SuiteExecutor;
using ExecSuiteAction = SuiteExecutor.SuiteAction;

namespace SuiteCreator.Tests.Executor;

public class DeferralReminderTaskTests
{
    private static readonly XNamespace T = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private const string TaskName = "SuiteReminder_3f2504e0-4f89-11d3-9a0c-0305e82c3301";
    private const string SfxPath = @"C:\Windows\SuiteInstallerCache\3f2504e0-4f89-11d3-9a0c-0305e82c3301\Setup.exe";
    private const string ConfigPath = @"C:\Windows\SuiteInstallerCache\3f2504e0-4f89-11d3-9a0c-0305e82c3301\SuiteConfig.scfg";
    private static readonly DateTime Trigger = new(2026, 3, 10, 14, 30, 0);

    [Theory]
    [InlineData("2026-03-10T09:00:00", 14, 30, "2026-03-10T14:30:00")] // later today
    [InlineData("2026-03-10T09:00:00", 8, 15, "2026-03-11T08:15:00")]  // already passed, so tomorrow
    [InlineData("2026-03-10T09:00:00", 9, 0, "2026-03-11T09:00:00")]   // right now counts as passed
    [InlineData("2026-03-31T23:00:00", 7, 0, "2026-04-01T07:00:00")]   // month rollover
    public void The_reminder_is_the_next_time_that_clock_time_comes_round(string now, int hour, int minute, string expected)
    {
        DateTime next = Suite.GetNextReminderTime(new TimeOnly(hour, minute), DateTime.Parse(now));

        Assert.Equal(DateTime.Parse(expected), next);
    }

    [Fact]
    public void The_task_fires_at_the_chosen_time_and_on_boot_until_it_expires_a_week_later()
    {
        XElement task = BuildTask();

        XElement time = task.Element(T + "Triggers")!.Element(T + "TimeTrigger")!;
        Assert.Equal("2026-03-10T14:30:00", time.Element(T + "StartBoundary")!.Value);
        Assert.Equal("2026-03-17T14:30:00", time.Element(T + "EndBoundary")!.Value);

        XElement boot = task.Element(T + "Triggers")!.Element(T + "BootTrigger")!;
        Assert.Equal("PT5M", boot.Element(T + "Delay")!.Value);
        Assert.Equal("2026-03-17T14:30:00", boot.Element(T + "EndBoundary")!.Value);

        XElement settings = task.Element(T + "Settings")!;
        Assert.Equal("true", settings.Element(T + "StartWhenAvailable")!.Value);
        Assert.Equal("PT0S", settings.Element(T + "DeleteExpiredTaskAfter")!.Value);
        Assert.Equal("false", settings.Element(T + "DisallowStartIfOnBatteries")!.Value);
    }

    [Fact]
    public void The_task_runs_as_SYSTEM_with_highest_privileges()
    {
        XElement principal = BuildTask().Element(T + "Principals")!.Element(T + "Principal")!;

        Assert.Equal("S-1-5-18", principal.Element(T + "UserId")!.Value);
        Assert.Equal("HighestAvailable", principal.Element(T + "RunLevel")!.Value);
    }

    [Theory]
    [InlineData(ExecSuiteAction.Deployment, "deploy")]
    [InlineData(ExecSuiteAction.Removal, "remove")]
    [InlineData(ExecSuiteAction.Rollback, "rollback")]
    public void The_task_reruns_the_cached_installer_as_a_reminder_for_the_same_action(ExecSuiteAction action, string verb)
    {
        XElement exec = BuildTask(action).Element(T + "Actions")!.Element(T + "Exec")!;

        Assert.Equal($"\"{SfxPath}\"", exec.Element(T + "Command")!.Value);
        Assert.Equal($"{verb} --Config \"{ConfigPath}\" --reminder --reminder-task \"{TaskName}\"", exec.Element(T + "Arguments")!.Value);
    }

    [Fact]
    public void Without_a_config_path_the_task_leaves_out_the_Config_switch()
    {
        XElement exec = BuildTask(configPath: null).Element(T + "Actions")!.Element(T + "Exec")!;

        Assert.Equal($"deploy --reminder --reminder-task \"{TaskName}\"", exec.Element(T + "Arguments")!.Value);
    }

    [Fact]
    public void Special_characters_in_the_suite_name_and_paths_are_escaped()
    {
        XElement task = BuildTask(suiteName: "R&D <Tools> \"Suite\"", configPath: @"C:\R&D\Suite's <cfg>.scfg");

        Assert.Equal("Suite deferral reminder for R&D <Tools> \"Suite\"", task.Element(T + "RegistrationInfo")!.Element(T + "Description")!.Value);
        Assert.Contains(@"--Config ""C:\R&D\Suite's <cfg>.scfg""", task.Element(T + "Actions")!.Element(T + "Exec")!.Element(T + "Arguments")!.Value);
    }

    [Fact]
    public void The_deferral_check_reads_back_the_trigger_time_it_wrote()
    {
        string xml = Suite.BuildReminderTaskXml(TaskName, SfxPath, ExecSuiteAction.Deployment, Trigger, "Suite", ConfigPath);

        Assert.Equal(Trigger, Suite.ParseTriggerTime(xml));
    }

    [Fact]
    public void A_task_without_a_time_trigger_reads_back_as_no_trigger_time()
    {
        string xml = $"<Task xmlns=\"{T}\"><Triggers><BootTrigger /></Triggers></Task>";

        Assert.Null(Suite.ParseTriggerTime(xml));
    }

    // Registers the real task with Task Scheduler (boot triggers and SYSTEM tasks need admin), reads it back
    // the way the deferral check does, then deletes it.
    [AdminFact]
    public void Task_Scheduler_accepts_the_task_and_the_trigger_time_reads_back()
    {
        string taskName = "SuiteReminder_Test_" + Guid.NewGuid().ToString("N");
        DateTime trigger = DateTime.Today.AddDays(2).AddHours(3);
        using TempDir dir = new();
        string xmlPath = dir.CreateFile("task.xml", Suite.BuildReminderTaskXml(taskName, SfxPath, ExecSuiteAction.Deployment, trigger, "Test suite", ConfigPath));

        try
        {
            (int createCode, _, string createError) = SchTasks($"/Create /TN \"{taskName}\" /XML \"{xmlPath}\" /F");
            Assert.True(createCode == 0, $"schtasks /Create failed ({createCode}): {createError}");

            (int queryCode, string queried, _) = SchTasks($"/Query /TN \"{taskName}\" /XML");
            Assert.Equal(0, queryCode);
            Assert.Equal(trigger, Suite.ParseTriggerTime(queried));
            Assert.Contains("--reminder-task", queried);
        }
        finally
        {
            SchTasks($"/Delete /TN \"{taskName}\" /F");
        }
    }

    private static XElement BuildTask(ExecSuiteAction action = ExecSuiteAction.Deployment, string? suiteName = "Contoso App", string? configPath = ConfigPath)
    {
        string xml = Suite.BuildReminderTaskXml(TaskName, SfxPath, action, Trigger, suiteName, configPath);
        return XDocument.Parse(xml).Root!;
    }

    private static (int ExitCode, string Output, string Error) SchTasks(string arguments)
    {
        ProcessStartInfo psi = new(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        using Process process = Process.Start(psi)!;
        string output = process.StandardOutput.ReadToEnd();
        string error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output, error);
    }
}

public sealed class AdminFactAttribute : FactAttribute
{
    public AdminFactAttribute()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            Skip = "Needs an elevated (Run as administrator) test run to register a scheduled task.";
    }
}
