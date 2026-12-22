using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using AvaloniaEdit.Document;
using AvaloniaEdit.Highlighting;
using SuiteCreatorAvalonia.Models.Package;
using SuiteCreatorAvalonia.ViewModels;
using System;

namespace SuiteCreatorAvalonia.Views;

public partial class PowerShellWindow : Window
{
    public PowerShellWindow()
    {
        InitializeComponent();

        // Load the custom syntax highlighting for the texteditor
        ThemeVariant themeVariant = App.Current?.ActualThemeVariant ?? ThemeVariant.Dark;
        if (themeVariant == ThemeVariant.Light)
        {
            Editor.SyntaxHighlighting = HighlightingManager.Instance.GetDefinition("PowerShellLight");
        }
        else
        {
            Editor.SyntaxHighlighting = HighlightingManager.Instance.GetDefinition("PowerShellDark");
        }
    }

    private void LinkPackage_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not PowerShellWindowViewModel vm) return;
        if (sender is not Button { DataContext: LinkablePackage package }) return;
        vm.LinkedPackage = package;
        LinkPackage_Button.Flyout?.Hide();
    }

    private void InsertPackageFile_Click(object? sender, RoutedEventArgs e)
    {
        InsertSelectedPackageFile();
    }

    private void PackageFiles_DoubleTapped(object? sender, TappedEventArgs e)
    {
        // Double-tapping a folder expands it, so only files are inserted this way.
        if (DataContext is PowerShellWindowViewModel { SelectedPackageFile.IsFile: true })
            InsertSelectedPackageFile();
    }

    /// <summary>Puts the picked file's path at the caret (replacing any selected text), as a quoted string unless the caret already follows a quote.</summary>
    private void InsertSelectedPackageFile()
    {
        if (DataContext is not PowerShellWindowViewModel vm || !vm.CanInsertPackageFile) return;
        string? path = vm.GetSelectedPackageFilePath();
        if (path == null) return;

        TextDocument document = Editor.Document;
        int start = Editor.SelectionLength > 0 ? Editor.SelectionStart : Editor.CaretOffset;
        bool followsQuote = start > 0 && document.GetCharAt(start - 1) is '"' or '\'';
        string text = followsQuote ? path : $"'{path.Replace("'", "''")}'";
        document.Replace(start, Editor.SelectionLength, text);
        Editor.CaretOffset = start + text.Length;

        InsertPackageFile_Button.Flyout?.Hide();
        Editor.Focus();
    }

    private void ClosePSWindow(object sender, RoutedEventArgs e)
    {
        if (DataContext is PowerShellWindowViewModel pVM)
        {
            // Nothing can have been changed in read-only mode, so there's nothing to warn about losing.
            if (pVM.IsReadOnly)
            {
                Close();
                return;
            }

            bool scriptNameMissing = !pVM.IsRuleMode && string.IsNullOrEmpty(pVM.ScriptName);
            bool scriptBodyMissing = string.IsNullOrEmpty(pVM.ScriptDoc.Text) && string.IsNullOrEmpty(pVM.FilePath);
            if (scriptNameMissing || scriptBodyMissing)
            {
                string warningMessage;
                if (scriptNameMissing)
                {
                    warningMessage = "You have not provided a name for the script, if you close this window, changes will not be saved, are you sure you want to close?";
                }
                else
                {
                    warningMessage = "You have not provided a script or script file, if you close this window, changes will not be saved, are you sure you want to close?";
                }
                Flyout warningFlyout = new();
                warningFlyout.Placement = PlacementMode.Center;
                StackPanel warningFlyoutStackPanel = new();
                warningFlyoutStackPanel.Margin = new(0, 0, 0, 10);
                StackPanel warningFlyoutButtonStackPanel = new();
                warningFlyoutButtonStackPanel.Orientation = Orientation.Horizontal;
                warningFlyoutButtonStackPanel.HorizontalAlignment = HorizontalAlignment.Center;
                TextBlock warningText = new()
                {
                    Text = warningMessage,
                    Margin = new(15),
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = 400
                };
                Button yesButton = new()
                {
                    Content = "Yes",
                    Margin = new(5, 0, 5, 0)
                };
                yesButton.Click += (s, args) =>
                {
                    warningFlyout.Hide();
                    Close();
                };
                Button noButton = new()
                {
                    Content = "No",
                    Margin = new(5, 0, 5, 0)
                };
                noButton.Click += (s, args) =>
                {
                    warningFlyout.Hide();
                };
                warningFlyoutButtonStackPanel.Children.Add(yesButton);
                warningFlyoutButtonStackPanel.Children.Add(noButton);
                warningFlyoutStackPanel.Children.Add(warningText);
                warningFlyoutStackPanel.Children.Add(warningFlyoutButtonStackPanel);
                warningFlyout.Content = warningFlyoutStackPanel;
                warningFlyout.ShowAt(this);
            }
            else
            {
                Close();
            }
        }
        else
        {
            throw new InvalidOperationException("DataContext is not of type PowerShellWindowViewModel, so cannot perform field validation");
        }
    }
}
