using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using System;

namespace SuiteUserPopup.Helpers
{
    public static class ApplicationHelper
    {
        // Lets the headless UI tests capture the exit code instead of the process exiting.
        internal static Action<int>? ExitOverride { get; set; }

        public static void ExitApplication(int exitCode)
        {
            if (ExitOverride is not null)
            {
                ExitOverride(exitCode);
                return;
            }
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.Shutdown(exitCode);
                return;
            }
            Environment.Exit(exitCode);
        }
    }
}
