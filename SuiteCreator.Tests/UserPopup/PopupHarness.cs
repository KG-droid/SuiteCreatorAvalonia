using System.Drawing;
using System.Drawing.Imaging;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SuiteCreator.Tests.Helpers;
using SuiteUserPopup.Helpers;
using SuiteUserPopup.Models.Config;
using SuiteUserPopup.Services;
using SuiteUserPopup.ViewModels;
using SuiteUserPopup.Views;
using AvaloniaPoint = Avalonia.Point;

namespace SuiteCreator.Tests.UserPopup;

public sealed class PopupHeadlessApp
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<SuiteUserPopup.App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

// One headless Avalonia app per test run: Application.Current can only be set once per process.
public sealed class PopupSessionFixture : IDisposable
{
    private readonly TempDir _dir = new();

    public PopupSessionFixture()
    {
        AppLogService.Initialize(Path.Combine(_dir.Path, "SuiteUserPopup.log"));
        CompanyLogoPath = WritePng("CompanyLogo.png", Color.SteelBlue);
        SuiteLogoPath = WritePng("SuiteLogo.png", Color.OrangeRed);
        ApplicationHelper.ExitOverride = code => ExitCodes.Add(code);
        Session = HeadlessUnitTestSession.StartNew(typeof(PopupHeadlessApp));
    }

    public HeadlessUnitTestSession Session { get; }
    public string CompanyLogoPath { get; }
    public string SuiteLogoPath { get; }
    public List<int> ExitCodes { get; } = new();
    public string MissingFilePath => Path.Combine(_dir.Path, "missing.png");

    private string WritePng(string name, Color colour)
    {
        string path = Path.Combine(_dir.Path, name);
        using Bitmap bitmap = new(64, 64);
        using (Graphics g = Graphics.FromImage(bitmap))
            g.Clear(colour);
        bitmap.Save(path, ImageFormat.Png);
        return path;
    }

    public void Dispose()
    {
        ApplicationHelper.ExitOverride = null;
        Session.Dispose();
        _dir.Dispose();
    }
}

[CollectionDefinition("Popup UI", DisableParallelization = true)]
public sealed class PopupUiCollection : ICollectionFixture<PopupSessionFixture> { }

internal sealed class ShownPopup : IDisposable
{
    public ShownPopup(PopupSessionFixture fixture, PopConfig config)
    {
        fixture.ExitCodes.Clear();
        PopConfigProvider.Set(config);
        ViewModel = new PopupWindowViewModel(fixture.CompanyLogoPath, fixture.SuiteLogoPath);
        Window = new PopupWindow { DataContext = ViewModel };
        Window.Show();
        Settle();
    }

    public PopupWindow Window { get; }
    public PopupWindowViewModel ViewModel { get; }
    public PopupMainViewModel Main => (PopupMainViewModel)ViewModel.MainView;

    // The page transition would otherwise leave the old view on screen (and clickable) mid-fade.
    public void Settle()
    {
        foreach (TransitioningContentControl t in Window.GetVisualDescendants().OfType<TransitioningContentControl>())
            t.PageTransition = null;
        Dispatcher.UIThread.RunJobs();
        Window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    public IEnumerable<T> Visible<T>() where T : Visual =>
        Window.GetVisualDescendants().OfType<T>().Where(c => c.IsEffectivelyVisible);

    public bool ShowsText(string text) =>
        Visible<TextBlock>().Any(t => t.Text == text);

    public Button? FindButton(string label) =>
        Window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b =>
            b.Content as string == label ||
            (b.Content as TextBlock)?.Text == label);

    public void Click(string label)
    {
        Button button = FindButton(label) ?? throw new InvalidOperationException($"No '{label}' button in the popup.");
        Assert.True(button.IsEffectivelyVisible, $"The '{label}' button is not visible.");
        Assert.True(button.IsEffectivelyEnabled, $"The '{label}' button is disabled.");

        AvaloniaPoint centre = button.TranslatePoint(new AvaloniaPoint(button.Bounds.Width / 2, button.Bounds.Height / 2), Window)
            ?? throw new InvalidOperationException($"Could not place the '{label}' button in the window.");
        Window.MouseDown(centre, MouseButton.Left, RawInputModifiers.None);
        Window.MouseUp(centre, MouseButton.Left, RawInputModifiers.None);
        Settle();
    }

    public void Dispose() => Window.Close();
}
