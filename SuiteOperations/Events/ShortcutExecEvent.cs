using Logger;
using Microsoft.Win32;
using SuiteCreatorAvalonia.Enums;
using SuiteCreatorAvalonia.Models.Events;
using System.Runtime.InteropServices;
using Environment = System.Environment;
using Registry = Microsoft.Win32.Registry;
using UserProfile = SuiteTools.UserTools.UserExtensions.UserProfile;

namespace SuiteOperations.Events
{
    public partial class ShortcutExecEvent : Shortcut
    {
        private Log _log;

        public ShortcutExecEvent(Log log)
        {
            _log = log;
        }

        public ShortcutExecEvent() { }

        public void SetLog(Log log)
        {
            _log = log;
        }

        public void ExecuteEvent()
        {
            if (ShortAction == null)
            {
                _log.WriteLog("No shortcut action specified.");
                throw new InvalidOperationException("No shortcut action specified.");
            }
            switch (ShortAction)
            {
                case ShortcutAction.Create:
                    CreateShortcut();
                    break;
                case ShortcutAction.Delete:
                    DeleteShortcut();
                    break;
                default:
                    _log.WriteLog($"Unknown shortcut action: {ShortAction}");
                    throw new InvalidOperationException($"Unknown shortcut action: {ShortAction}");
            }
        }

        private void CreateShortcut()
        {
            if (PlacementList == null || PlacementList.Count == 0)
            {
                throw new Exception("No shortcut placement specified.");
            }
            if (string.IsNullOrWhiteSpace(Name) || Target == null)
            {
                throw new Exception("Shortcut Name or Target is missing.");
            }
            string? iconPath = StageIcon();
            ForEachShortcutPath(shortcutPath =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(shortcutPath)!);
                if (File.Exists(shortcutPath))
                {
                    _log.WriteLog($"Shortcut '{Name}' already exists at {shortcutPath}; overwriting.", nameof(ShortcutExecEvent), Log.Severity.Warning);
                }
                if (ShortcutType == SuiteCreatorAvalonia.Enums.ShortcutType.Web)
                {
                    CreateWebShortcut(shortcutPath, iconPath);
                }
                else
                {
                    CreateShortcutWithShellLink(shortcutPath, iconPath);
                }
                _log.WriteLog($"Created shortcut '{Name}' at {shortcutPath}", nameof(ShortcutExecEvent));
            });
        }

        // Icons picked by path are bundled into the suite (relative to the suite root) and resolved to the
        // extracted copy by the executor. That folder is temporary, so copy the icon somewhere persistent
        // for the shortcut to keep pointing at.
        private string? StageIcon()
        {
            if (string.IsNullOrWhiteSpace(IconPath)) return null;
            if (!IsManualIcon || !IsPathIcon) return IconPath;
            if (!File.Exists(IconPath))
            {
                _log.WriteLog($"Icon file for shortcut '{Name}' not found at {IconPath}; creating shortcut without a custom icon.", nameof(ShortcutExecEvent), Log.Severity.Warning);
                return null;
            }
            string iconDir = GetStagedIconDirectory();
            Directory.CreateDirectory(iconDir);
            string stagedPath = Path.Combine(iconDir, Path.GetFileName(IconPath));
            File.Copy(IconPath, stagedPath, true);
            return stagedPath;
        }

        // The editor can leave an index behind from Index mode, which is out of range for a single .ico file.
        private int EffectiveIconIndex => IsManualIcon && IsPathIcon ? 0 : IconIndex;

        private string GetStagedIconDirectory()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SuiteShortcutIcons", Id.ToString());
        }

        private void CreateWebShortcut(string shortcutPath, string? iconPath)
        {
            // OriginalString keeps the URL exactly as entered (Uri.ToString() unescapes and normalises it).
            string url = Target!.IsAbsoluteUri ? Target.OriginalString : Target.ToString();
            string content = $"[InternetShortcut]\r\nURL={url}\r\n";
            if (!string.IsNullOrWhiteSpace(iconPath))
                content += $"IconFile={iconPath}\r\nIconIndex={EffectiveIconIndex}\r\n";
            // No BOM: some INI readers don't expect one before the [InternetShortcut] header.
            File.WriteAllText(shortcutPath, content, new System.Text.UTF8Encoding(false));
        }

        private unsafe void CreateShortcutWithShellLink(string shortcutPath, string? iconPath)
        {
            string targetPath = Target!.LocalPath;
            string? arguments = string.IsNullOrWhiteSpace(Arguments) ? null : Arguments;
            string? workingDirectory = string.IsNullOrWhiteSpace(WorkingDIR?.LocalPath) ? null : WorkingDIR.LocalPath;

            int initializeResult = NativeComMethods.CoInitializeEx(IntPtr.Zero, NativeComMethods.COINIT_APARTMENTTHREADED);
            bool shouldUninitialize = initializeResult >= 0 && initializeResult != NativeComMethods.RPC_E_CHANGED_MODE;
            nint shellLinkPointer = IntPtr.Zero;
            nint persistFilePointer = IntPtr.Zero;

            try
            {
                Guid shellLinkClassId = NativeComMethods.CLSID_ShellLink;
                Guid shellLinkInterfaceId = NativeComMethods.IID_IShellLinkW;

                int createResult = NativeComMethods.CoCreateInstance(&shellLinkClassId, IntPtr.Zero, NativeComMethods.CLSCTX_INPROC_SERVER, &shellLinkInterfaceId, out shellLinkPointer);
                ThrowIfFailed(createResult, "Creating Shell Link COM instance");

                ShellLinkVTable* shellLinkVTable = *(ShellLinkVTable**)shellLinkPointer;

                fixed (char* targetPathPointer = targetPath)
                {
                    int setPathResult = shellLinkVTable->SetPath(shellLinkPointer, targetPathPointer);
                    ThrowIfFailed(setPathResult, "Setting shortcut target path");
                }

                if (!string.IsNullOrWhiteSpace(arguments))
                {
                    fixed (char* argumentsPointer = arguments)
                    {
                        int setArgumentsResult = shellLinkVTable->SetArguments(shellLinkPointer, argumentsPointer);
                        ThrowIfFailed(setArgumentsResult, "Setting shortcut arguments");
                    }
                }

                if (!string.IsNullOrWhiteSpace(workingDirectory))
                {
                    fixed (char* workingDirectoryPointer = workingDirectory)
                    {
                        int setWorkingDirectoryResult = shellLinkVTable->SetWorkingDirectory(shellLinkPointer, workingDirectoryPointer);
                        ThrowIfFailed(setWorkingDirectoryResult, "Setting shortcut working directory");
                    }
                }

                if (!string.IsNullOrWhiteSpace(iconPath))
                {
                    fixed (char* iconPathPointer = iconPath)
                    {
                        int setIconLocationResult = shellLinkVTable->SetIconLocation(shellLinkPointer, iconPathPointer, EffectiveIconIndex);
                        ThrowIfFailed(setIconLocationResult, "Setting shortcut icon");
                    }
                }

                Guid persistFileInterfaceId = NativeComMethods.IID_IPersistFile;
                int queryInterfaceResult = shellLinkVTable->QueryInterface(shellLinkPointer, &persistFileInterfaceId, &persistFilePointer);
                ThrowIfFailed(queryInterfaceResult, "Querying IPersistFile");

                PersistFileVTable* persistFileVTable = *(PersistFileVTable**)persistFilePointer;
                fixed (char* shortcutPathPointer = shortcutPath)
                {
                    int saveResult = persistFileVTable->Save(persistFilePointer, shortcutPathPointer, 1);
                    ThrowIfFailed(saveResult, "Saving shortcut file");
                }
            }
            finally
            {
                if (persistFilePointer != IntPtr.Zero)
                {
                    PersistFileVTable* persistFileVTable = *(PersistFileVTable**)persistFilePointer;
                    _ = persistFileVTable->Release(persistFilePointer);
                }

                if (shellLinkPointer != IntPtr.Zero)
                {
                    ShellLinkVTable* shellLinkVTable = *(ShellLinkVTable**)shellLinkPointer;
                    _ = shellLinkVTable->Release(shellLinkPointer);
                }

                if (shouldUninitialize)
                {
                    NativeComMethods.CoUninitialize();
                }
            }
        }

        private static void ThrowIfFailed(int hResult, string operation)
        {
            if (hResult >= 0)
            {
                return;
            }

            Exception exception = Marshal.GetExceptionForHR(hResult) ?? new InvalidOperationException($"{operation} failed with HRESULT 0x{hResult:X8}.");
            throw new InvalidOperationException($"{operation} failed with HRESULT 0x{hResult:X8}.", exception);
        }

        [StructLayout(LayoutKind.Sequential)]
        private unsafe struct ShellLinkVTable
        {
            public delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int> QueryInterface;
            public delegate* unmanaged[Stdcall]<nint, uint> AddRef;
            public delegate* unmanaged[Stdcall]<nint, uint> Release;
            public nint GetPath;
            public nint GetIDList;
            public nint SetIDList;
            public nint GetDescription;
            public nint SetDescription;
            public nint GetWorkingDirectory;
            public delegate* unmanaged[Stdcall]<nint, char*, int> SetWorkingDirectory;
            public nint GetArguments;
            public delegate* unmanaged[Stdcall]<nint, char*, int> SetArguments;
            public nint GetHotkey;
            public nint SetHotkey;
            public nint GetShowCmd;
            public nint SetShowCmd;
            public nint GetIconLocation;
            public delegate* unmanaged[Stdcall]<nint, char*, int, int> SetIconLocation;
            public nint SetRelativePath;
            public nint Resolve;
            public delegate* unmanaged[Stdcall]<nint, char*, int> SetPath;
        }

        [StructLayout(LayoutKind.Sequential)]
        private unsafe struct PersistFileVTable
        {
            public delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int> QueryInterface;
            public delegate* unmanaged[Stdcall]<nint, uint> AddRef;
            public delegate* unmanaged[Stdcall]<nint, uint> Release;
            public nint GetClassId;
            public nint IsDirty;
            public nint Load;
            public delegate* unmanaged[Stdcall]<nint, char*, int, int> Save;
            public nint SaveCompleted;
            public nint GetCurFile;
        }

        private static class NativeComMethods
        {
            public const uint CLSCTX_INPROC_SERVER = 0x1;
            public const uint COINIT_APARTMENTTHREADED = 0x2;
            public const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106);
            public static readonly Guid CLSID_ShellLink = new Guid("00021401-0000-0000-C000-000000000046");
            public static readonly Guid IID_IShellLinkW = new Guid("000214F9-0000-0000-C000-000000000046");
            public static readonly Guid IID_IPersistFile = new Guid("0000010B-0000-0000-C000-000000000046");

            [DllImport("ole32.dll", ExactSpelling = true)]
            public static extern unsafe int CoCreateInstance(Guid* rclsid, nint pUnkOuter, uint dwClsContext, Guid* riid, out nint ppv);

            [DllImport("ole32.dll", ExactSpelling = true)]
            public static extern int CoInitializeEx(nint pvReserved, uint dwCoInit);

            [DllImport("ole32.dll", ExactSpelling = true)]
            public static extern void CoUninitialize();
        }

        private void DeleteShortcut()
        {
            if (PlacementList == null || PlacementList.Count == 0)
            {
                _log.WriteLog("No shortcut placement specified.", nameof(ShortcutExecEvent), Log.Severity.Error);
                throw new InvalidOperationException("No shortcut placement specified.");
            }
            if (string.IsNullOrWhiteSpace(Name))
            {
                _log.WriteLog("Shortcut Name is missing.", nameof(ShortcutExecEvent), Log.Severity.Error);
                throw new InvalidOperationException("Shortcut Name is missing.");
            }
            ForEachShortcutPath(shortcutPath =>
            {
                if (File.Exists(shortcutPath))
                {
                    File.Delete(shortcutPath);
                    _log.WriteLog($"Deleted shortcut '{Name}' at {shortcutPath}", nameof(ShortcutExecEvent));
                }
                else
                {
                    // Already gone is the desired end state of a delete, so don't fail the event.
                    _log.WriteLog($"Shortcut '{Name}' not found at {shortcutPath}; nothing to delete.", nameof(ShortcutExecEvent), Log.Severity.Warning);
                }
            });
            try
            {
                string iconDir = GetStagedIconDirectory();
                if (Directory.Exists(iconDir)) Directory.Delete(iconDir, true);
            }
            catch (Exception ex)
            {
                _log.WriteLog($"Could not remove staged icon for shortcut '{Name}': {ex.Message}", nameof(ShortcutExecEvent), Log.Severity.Warning);
            }
        }

        private static string SanitizeFileName(string name)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            string cleaned = new string(name.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray()).TrimEnd('.', ' ');
            return string.IsNullOrWhiteSpace(cleaned) ? "Shortcut" : cleaned;
        }

        // A user context shortcut goes to every human user plus the Default profile, as SuiteExecutor's own
        // account (normally SYSTEM) has no Desktop of its own. Only fails if every real user failed.
        private void ForEachShortcutPath(Action<string> action)
        {
            string extension = ShortcutType == SuiteCreatorAvalonia.Enums.ShortcutType.Web ? ".url" : ".lnk";
            string fileName = $"{SanitizeFileName(Name!)}{extension}";

            if (Context != Contexts.User)
            {
                foreach (ShortcutPlacement placement in PlacementList!)
                {
                    string folder = Environment.GetFolderPath(placement == ShortcutPlacement.StartMenu
                        ? Environment.SpecialFolder.CommonPrograms
                        : Environment.SpecialFolder.CommonDesktopDirectory);
                    action(Path.Combine(folder, fileName));
                }
                return;
            }

            List<UserProfile> users = new SuiteTools.UserTools.UserExtensions().GetHumanUserAccountInfo() ?? new();
            List<string> errors = new();
            foreach (UserProfile profile in users.Append(GetDefaultProfile()))
            {
                try
                {
                    foreach (ShortcutPlacement placement in PlacementList!)
                    {
                        action(Path.Combine(GetUserFolder(profile, placement), fileName));
                    }
                }
                catch (Exception ex)
                {
                    _log.WriteLog($"Shortcut '{Name}' failed for user {profile.Sid}: {ex.Message}", nameof(ShortcutExecEvent), Log.Severity.Warning);
                    if (users.Contains(profile)) errors.Add($"{profile.Sid}: {ex.Message}");
                }
            }
            if (users.Count > 0 && errors.Count == users.Count)
            {
                throw new InvalidOperationException($"Shortcut '{Name}' failed for every user. {string.Join("; ", errors)}");
            }
        }

        private static UserProfile GetDefaultProfile()
        {
            using RegistryKey? profileList = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
            string path = profileList?.GetValue("Default") as string ?? @"%SystemDrive%\Users\Default";
            return new UserProfile { Sid = "Default", LocalPath = Environment.ExpandEnvironmentVariables(path) };
        }

        // Desktop is often redirected (e.g. OneDrive), which a logged on user's hive records. Users who
        // aren't logged on have no hive loaded, so they get the standard location.
        private static string GetUserFolder(UserProfile profile, ShortcutPlacement placement)
        {
            bool isStartMenu = placement == ShortcutPlacement.StartMenu;
            using RegistryKey? shellFolders = Registry.Users.OpenSubKey($@"{profile.Sid}\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
            if (shellFolders?.GetValue(isStartMenu ? "Programs" : "Desktop", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string configured
                && !string.IsNullOrWhiteSpace(configured))
            {
                return Environment.ExpandEnvironmentVariables(configured.Replace("%USERPROFILE%", profile.LocalPath, StringComparison.OrdinalIgnoreCase));
            }
            return Path.Combine(profile.LocalPath, isStartMenu ? @"AppData\Roaming\Microsoft\Windows\Start Menu\Programs" : "Desktop");
        }
    }
}
