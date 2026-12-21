using AvaloniaEdit.Document;
using SuiteCreatorAvalonia.Enums;
using SuiteCreatorAvalonia.Models.Rules;

namespace SuiteCreator.Tests.PowerShellTests;

// Rules run the script with the real Windows PowerShell (powershell.exe), as SuiteExecutor does on the device.
public class PowerShellRuleTests
{
    internal static Rule PsRule(string script, DetectionTypes detection = DetectionTypes.Boolean, ComparatorPlus comparator = ComparatorPlus.True, string? value = null) => new()
    {
        Type = RuleType.PowerShell,
        Script = new TextDocument(script),
        DetectionType = detection,
        Comparator = comparator,
        ComparatorValue = value,
    };

    [Theory]
    [InlineData("Write-Output $true", ComparatorPlus.True, true)]
    [InlineData("$false", ComparatorPlus.True, false)]
    [InlineData("1", ComparatorPlus.True, true)]
    [InlineData("'yes'", ComparatorPlus.True, false)]
    [InlineData("$false", ComparatorPlus.False, true)]
    [InlineData("$true", ComparatorPlus.False, false)]
    public void Boolean_detection_reads_the_script_output(string script, ComparatorPlus comparator, bool expected)
    {
        RuleResult result = PsRule(script, comparator: comparator).IsMet();

        Assert.Equal(expected, result.IsMet);
    }

    [Theory]
    [InlineData("'1.2.3'", ComparatorPlus.Equal, "1.2.3", true)]
    [InlineData("'ABC'", ComparatorPlus.Equal, "abc", true)]
    [InlineData("'1.2.3'", ComparatorPlus.NotEqual, "1.2.4", true)]
    [InlineData("'Contoso 24.1 (x64)'", ComparatorPlus.Matches, @"^contoso \d+\.\d+", true)]
    [InlineData("'Contoso 24.1 (x64)'", ComparatorPlus.DoesNotMatch, "x86", true)]
    [InlineData("'Contoso'", ComparatorPlus.Matches, "^Fabrikam", false)]
    public void String_detection_compares_the_script_output(string script, ComparatorPlus comparator, string value, bool expected)
    {
        RuleResult result = PsRule(script, DetectionTypes.String, comparator, value).IsMet();

        Assert.Equal(expected, result.IsMet);
        Assert.Contains($"PowerShell output: '{script.Trim('\'')}'", result.Summary);
    }

    [Fact]
    public void Multi_line_output_is_joined_without_blank_lines()
    {
        RuleResult result = PsRule("'first'; ''; '  '; 'second'", DetectionTypes.String, ComparatorPlus.Equal, $"first{Environment.NewLine}second").IsMet();

        Assert.True(result.IsMet, result.Summary);
    }

    [Fact]
    public void A_script_that_throws_is_not_met_rather_than_crashing_the_suite()
    {
        RuleResult result = PsRule("throw 'detection failed'").IsMet();

        Assert.False(result.IsMet);
        Assert.Equal("PowerShell output: '', expected: True", result.Summary);
    }

    [Fact]
    public void Rules_run_under_Windows_PowerShell_5_1()
    {
        RuleResult result = PsRule("$PSVersionTable.PSVersion.Major", DetectionTypes.String, ComparatorPlus.Equal, "5").IsMet();

        Assert.True(result.IsMet, result.Summary);
    }

    [Fact]
    public void The_temporary_script_is_deleted_afterwards()
    {
        string marker = Guid.NewGuid().ToString("N");
        RuleResult result = PsRule($"$PSCommandPath; # {marker}", DetectionTypes.String, ComparatorPlus.Matches, "rule_ps_").IsMet();

        Assert.True(result.IsMet, result.Summary);
        string scriptPath = result.Summary!.Split('\'')[1];
        Assert.False(File.Exists(scriptPath), $"{scriptPath} was left behind.");
    }

    [Fact]
    public void A_PowerShell_rule_needs_a_script()
    {
        Rule rule = new() { Type = RuleType.PowerShell, DetectionType = DetectionTypes.Boolean, Comparator = ComparatorPlus.True };

        Assert.NotNull(rule.Validate());
        Assert.Throws<ArgumentNullException>(() => rule.IsMet());
    }
}

public class PowerShellRuleSetTests
{
    private static RuleSet Set(params RuleBase[] rules) => new("test") { Rules = new(rules) };
    private static Rule True() => PowerShellRuleTests.PsRule("$true");
    private static Rule False() => PowerShellRuleTests.PsRule("$false");
    private static RuleOperator Op(RuleType type) => new() { Type = type };

    public static TheoryData<string, RuleSet, bool> Cases => new()
    {
        { "true AND false", Set(True(), False()), false },
        { "true AND true", Set(True(), True()), true },
        { "false OR true", Set(False(), Op(RuleType.OR), True()), true },
        { "false OR false", Set(False(), Op(RuleType.OR), False()), false },
        { "true AND false OR true (AND binds tighter)", Set(True(), False(), Op(RuleType.OR), True()), true },
        { "false AND (false OR true)", Set(False(), Op(RuleType.GroupOpen), False(), Op(RuleType.OR), True(), Op(RuleType.GroupClose)), false },
        { "true AND (false OR true)", Set(True(), Op(RuleType.GroupOpen), False(), Op(RuleType.OR), True(), Op(RuleType.GroupClose)), true },
        { "(false OR true) AND true", Set(Op(RuleType.GroupOpen), False(), Op(RuleType.OR), True(), Op(RuleType.GroupClose), True()), true },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void PowerShell_rules_combine_with_AND_OR_and_groups(string description, RuleSet set, bool expected)
    {
        RuleResult result = set.ParseRuleSet();

        Assert.True(expected == result.IsMet, $"{description}: expected {expected}, got {result.IsMet} ({result.Summary})");
    }

    [Fact]
    public void The_rule_set_summary_lists_each_rule_result()
    {
        RuleResult result = Set(True(), Op(RuleType.OR), False()).ParseRuleSet();

        Assert.Equal("PowerShell output: 'True', expected: True; PowerShell output: 'False', expected: True", result.Summary);
    }
}
