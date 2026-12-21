using SuiteCreatorControls.Controls;
using SuiteUserPopup.Controls;
using SuiteUserPopup.Models.Config;
using SuiteUserPopup.Services;
using SuiteUserPopup.ViewModels;
using ExitType = SuiteExecutor.Suite.PopupExitType;
using PopupAction = SuiteUserPopup.Models.PopupAction;

namespace SuiteCreator.Tests.UserPopup;

[Collection("Popup UI")]
public class UserPopupUiTests
{
    private readonly PopupSessionFixture _fixture;

    public UserPopupUiTests(PopupSessionFixture fixture) => _fixture = fixture;

    private static PopConfig Config(int maxDelayDays = 3) => new()
    {
        ProductName = "Contoso App",
        ProductVersion = "1.2.3",
        Action = "Install",
        MainText = "Please save your work before continuing.",
        Timer = 30,
        MaxDelayDays = maxDelayDays,
        TimerExpireAction = PopupAction.Skip,
        IsClosuresAppsVisible = false,
    };

    private Task OnUiThread(Action test) => _fixture.Session.Dispatch(test, CancellationToken.None);

    [Fact]
    public Task Shows_the_configured_product_text_and_both_buttons() => OnUiThread(() =>
    {
        using ShownPopup popup = new(_fixture, Config());

        Assert.True(popup.ShowsText("Contoso App"));
        Assert.True(popup.ShowsText("Version: 1.2.3"));
        Assert.True(popup.ShowsText("Install"));
        Assert.Contains(popup.Visible<RichTextBlock>(), r => r.Markup == "Please save your work before continuing.");
        Assert.True(popup.ShowsText("If no choice is made, the Install will Skip after the timer below expires in 30min"));
        Assert.True(popup.FindButton("Later")?.IsEffectivelyVisible);
        Assert.True(popup.FindButton("Continue")?.IsEffectivelyVisible);
        Assert.Empty(_fixture.ExitCodes);
    });

    [Fact]
    public Task With_no_delays_left_Later_is_hidden_and_the_wording_is_mandatory() => OnUiThread(() =>
    {
        PopConfig config = Config(maxDelayDays: 0);
        config.TimerExpireAction = PopupAction.Continue;
        using ShownPopup popup = new(_fixture, config);

        Assert.False(popup.FindButton("Later")?.IsEffectivelyVisible ?? false);
        Assert.True(popup.ShowsText("The Install will Continue after the timer below expires in 30min"));
        Assert.False(popup.ShowsText("If no choice is made, the Install will Continue after the timer below expires in 30min"));
    });

    [Fact]
    public Task Continue_exits_with_the_code_the_executor_reads_as_continue() => OnUiThread(() =>
    {
        using ShownPopup popup = new(_fixture, Config());

        popup.Click("Continue");

        Assert.Equal([(int)ExitType.Continue], _fixture.ExitCodes);
    });

    [Fact]
    public Task Later_then_Ok_exits_as_a_deferral_and_writes_the_chosen_time() => OnUiThread(() =>
    {
        using ShownPopup popup = new(_fixture, Config());

        popup.Click("Later");
        PopupPickReminderViewModel picker = Assert.IsType<PopupPickReminderViewModel>(popup.Main.TransitioningView);
        Assert.Single(popup.Visible<ClockTimePicker>());

        picker.SelectedTime = new TimeSpan(14, 35, 0);
        string output = CaptureConsole(() => popup.Click("Ok"));

        Assert.Equal([(int)ExitType.Defer], _fixture.ExitCodes);
        Assert.Equal("14:35", output.Trim());
        // This is how Suite.Popup.cs reads the popup's answer before scheduling the reminder.
        Assert.True(TimeOnly.TryParse(output, out TimeOnly parsed));
        Assert.Equal(new TimeOnly(14, 35), parsed);
    });

    [Fact]
    public Task Back_from_the_reminder_picker_returns_to_the_warning() => OnUiThread(() =>
    {
        using ShownPopup popup = new(_fixture, Config());

        popup.Click("Later");
        popup.Click("Back");

        Assert.IsType<PopupWarningViewModel>(popup.Main.TransitioningView);
        Assert.True(popup.FindButton("Continue")?.IsEffectivelyVisible);
        Assert.Empty(_fixture.ExitCodes);
    });

    [Fact]
    public Task On_the_last_delay_day_Later_shows_the_final_notice_first() => OnUiThread(() =>
    {
        using ShownPopup popup = new(_fixture, Config(maxDelayDays: 1));

        popup.Click("Later");
        Assert.IsType<PopupFinalSkipWarningViewModel>(popup.Main.TransitioningView);
        Assert.True(popup.ShowsText("Final Notice"));

        popup.Click("OK");
        Assert.IsType<PopupPickReminderViewModel>(popup.Main.TransitioningView);
        Assert.Empty(_fixture.ExitCodes);
    });

    [Fact]
    public Task A_missing_suite_logo_exits_with_the_logo_missing_code() => OnUiThread(() =>
    {
        _fixture.ExitCodes.Clear();
        PopConfigProvider.Set(Config());

        _ = new PopupMainViewModel(_fixture.MissingFilePath);

        Assert.Equal([(int)ExitType.LogoMissing], _fixture.ExitCodes);
    });

    [Fact]
    public Task A_missing_company_logo_exits_with_the_error_code() => OnUiThread(() =>
    {
        _fixture.ExitCodes.Clear();
        PopConfigProvider.Set(Config());

        _ = new PopupWindowViewModel(_fixture.MissingFilePath, _fixture.SuiteLogoPath);

        Assert.Equal([(int)ExitType.Error], _fixture.ExitCodes);
    });

    private static string CaptureConsole(Action action)
    {
        TextWriter original = Console.Out;
        using StringWriter writer = new();
        Console.SetOut(writer);
        try
        {
            action();
        }
        finally
        {
            Console.SetOut(original);
        }
        return writer.ToString();
    }
}
