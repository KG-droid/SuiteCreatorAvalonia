using Avalonia.Platform.Storage;
using AvaloniaEdit.Document;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SuiteCreatorAvalonia.Enums;
using SuiteCreatorAvalonia.Models.Common;
using SuiteCreatorAvalonia.Models.Common.TreeNodes;
using SuiteCreatorAvalonia.Models.Package;
using SuiteCreatorAvalonia.Services;
using SuiteCreatorAvalonia.Tools;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace SuiteCreatorAvalonia.ViewModels
{
    internal partial class PowerShellWindowViewModel : ViewModelBase
    {
        [ObservableProperty]
        private TextDocument _scriptDoc = new TextDocument();

        [ObservableProperty]
        private Contexts? _context = Contexts.System;

        [ObservableProperty]
        private string? _scriptName;

        [ObservableProperty]
        private string? _scriptArgs;

        [ObservableProperty]
        private string? _scriptOutput;

        [ObservableProperty]
        private string? _filePath;

        [ObservableProperty]
        public bool _isScriptOutputVisible = false;

        [ObservableProperty]
        public bool _isScriptRunning = false;

        [ObservableProperty]
        public bool _isFilePathVisible = false;

        [ObservableProperty]
        public bool _hasSupportingFiles = false;

        [ObservableProperty]
        public bool _isRuleMode = false;

        // Set when this window is opened purely to look at a script (e.g. the Suite Viewer), rather than
        // to edit one. Every action that would change or run the script is hidden, and the fields/editor
        // are locked, but nothing else about the window changes.
        [ObservableProperty]
        public bool _isReadOnly = false;

        [ObservableProperty]
        public ObservableCollection<FileSystemNode> _supportingFiles = new();

        [ObservableProperty]
        public ObservableCollection<FileSystemNode> _selectedSupportFiles = new();

        /// <summary>The editor is locked whenever a file is linked (it's the file's own content, not what's typed here) or the window is read-only.</summary>
        public bool IsEditorReadOnly => IsFilePathVisible || IsReadOnly;

        /// <summary>"Link to ps1 file" only makes sense while editing and nothing is linked yet.</summary>
        public bool CanLinkScript => !IsFilePathVisible && !IsReadOnly;

        /// <summary>"Unlink from ps1 file" only makes sense while editing a linked script.</summary>
        public bool CanUnlinkScript => IsFilePathVisible && !IsReadOnly;

        /// <summary>Supporting files and the test-run action are editing/execution actions, not relevant to a read-only view.</summary>
        public bool CanAddSupportingFiles => !IsRuleMode && !IsReadOnly;

        /// <summary>The packages in the suite that hold a set of files a script can work on (Other, Other Removal, and MSI with adjacent files).</summary>
        [ObservableProperty]
        private IReadOnlyList<LinkablePackage> _linkablePackages = new List<LinkablePackage>();

        /// <summary>The package whose folder the script runs in, or null when it isn't linked to one.</summary>
        [ObservableProperty]
        private LinkablePackage? _linkedPackage;

        [ObservableProperty]
        private FileSystemNode? _selectedPackageFile;

        public bool HasLinkedPackage => LinkedPackage != null;

        /// <summary>Inserting a file path only makes sense when the script is typed here, not when it's a linked ps1 file.</summary>
        public bool CanInsertPackageFile => HasLinkedPackage && !IsEditorReadOnly;

        public string LinkedPackageNote
        {
            get
            {
                string note = "The script runs from this package's folder, so its files are at paths like \".\\MyConfig.xml\". To change files before they are used, schedule the script before the package.";
                if (HasSupportingFiles)
                    note += " Your supporting files are at \"$PSScriptRoot\\MyExampleFile.json\".";
                if (Context == Contexts.User)
                    note += " In User context the script can read the package's files but not change them, use System for that.";
                return note;
            }
        }

        [ObservableProperty]
        private ObservableCollection<string> _missingFiles = new();

        [ObservableProperty]
        private bool _missingFilesPopupOpen = false;

        partial void OnScriptDocChanged(TextDocument? value)
        {
            ScriptOutput = null;
        }

        partial void OnIsFilePathVisibleChanged(bool value)
        {
            OnPropertyChanged(nameof(IsEditorReadOnly));
            OnPropertyChanged(nameof(CanLinkScript));
            OnPropertyChanged(nameof(CanUnlinkScript));
            OnPropertyChanged(nameof(CanInsertPackageFile));
        }

        partial void OnLinkedPackageChanged(LinkablePackage? value)
        {
            SelectedPackageFile = null;
            OnPropertyChanged(nameof(HasLinkedPackage));
            OnPropertyChanged(nameof(CanInsertPackageFile));
        }

        partial void OnHasSupportingFilesChanged(bool value)
        {
            OnPropertyChanged(nameof(LinkedPackageNote));
        }

        partial void OnContextChanged(Contexts? value)
        {
            OnPropertyChanged(nameof(LinkedPackageNote));
        }

        partial void OnIsReadOnlyChanged(bool value)
        {
            OnPropertyChanged(nameof(IsEditorReadOnly));
            OnPropertyChanged(nameof(CanInsertPackageFile));
            OnPropertyChanged(nameof(CanLinkScript));
            OnPropertyChanged(nameof(CanUnlinkScript));
            OnPropertyChanged(nameof(CanAddSupportingFiles));
        }

        partial void OnIsRuleModeChanged(bool value)
        {
            OnPropertyChanged(nameof(CanAddSupportingFiles));
        }

        partial void OnFilePathChanged(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                IsFilePathVisible = false;
            }
            else
            {
                IsFilePathVisible = true;
                LoadScript();
            }
        }

        partial void OnScriptOutputChanged(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                IsScriptOutputVisible = false;
            }
            else
            {
                IsScriptOutputVisible = true;
            }
        }

        public PowerShellWindowViewModel()
        {
            SupportingFiles.CollectionChanged += (sender, e) =>
            {
                if (SupportingFiles.Any())
                    HasSupportingFiles = true;
                else
                    HasSupportingFiles = false;
            };
        }

        /// <summary>Shows a popup listing any supporting files that no longer exist on disk.</summary>
        public void ShowMissingFiles()
        {
            List<string> missing = FileNodeChecker.GetMissingPaths(SupportingFiles);
            if (missing.Count == 0) return;
            MissingFiles = new ObservableCollection<string>(missing);
            MissingFilesPopupOpen = true;
        }

        /// <summary>Offers the suite's packages for linking, and selects the one the script is already linked to (if any).</summary>
        public void SetLinkablePackages(IReadOnlyList<LinkablePackage> packages, Guid? linkedPackageId)
        {
            LinkablePackages = packages;
            LinkedPackage = packages.FirstOrDefault(p => p.Id == linkedPackageId);
        }

        /// <summary>The selected package file as a path relative to the folder the script runs in, or null if nothing is selected.</summary>
        public string? GetSelectedPackageFilePath()
        {
            if (LinkedPackage == null || SelectedPackageFile == null) return null;
            string? relativePath = LinkedPackage.GetRelativePath(SelectedPackageFile);
            return string.IsNullOrWhiteSpace(relativePath) ? null : $".\\{relativePath}";
        }

        public void LoadScript()
        {
            if (string.IsNullOrWhiteSpace(FilePath))
                return;
            try
            {
                using (FileStream fileStream = new FileStream(FilePath, FileMode.Open, FileAccess.Read))
                using (StreamReader reader = new StreamReader(fileStream))
                {
                    string txt = reader.ReadToEnd();
                    ScriptDoc = new TextDocument(txt);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                AppLog.Warning($"Failed to load linked PowerShell script from: {FilePath}, error: {ex.Message}", "PowerShell");
                ScriptOutput = $"Could not load the linked script file: {ex.Message}";
            }
        }

        [RelayCommand]
        public async void ScriptBrowse()
        {
            FilePickerOpenOptions filePickerOptions = new();
            filePickerOptions.Title = "Select a PowerShell Script";
            filePickerOptions.AllowMultiple = false;
            filePickerOptions.FileTypeFilter = SysIOPickerTypes.PowerShell;
            var result = await this.OpenFileDialogAsync(filePickerOptions);
            if (result != null && result.Any())
            {
                FilePath = result.First();
            }
        }

        [RelayCommand]
        public async void UnlinkScript()
        {
            FilePath = null;
        }

        [RelayCommand]
        public void UnlinkPackage()
        {
            LinkedPackage = null;
        }

        [RelayCommand]
        public void EditScriptInIse()
        {
            if (string.IsNullOrWhiteSpace(FilePath))
                return;
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "powershell_ise.exe",
                    Arguments = $"\"{FilePath}\"",
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                AppLog.Warning($"Failed to open linked script in PowerShell ISE: {FilePath}, error: {ex.Message}", "PowerShell");
                ScriptOutput = $"Could not open PowerShell ISE: {ex.Message}";
            }
        }

        [RelayCommand]
        public void RemoveSelectedSupportFiles()
        {
            if (null != SelectedSupportFiles && SelectedSupportFiles.Any())
            {
                var selected = SelectedSupportFiles.ToList();
                foreach (var item in selected)
                {
                    SupportingFiles.Remove(item);
                }
            }
        }

        [RelayCommand]
        public async void AddSupportingFiles()
        {
            FilePickerOpenOptions filePickerOptions = new();
            filePickerOptions.Title = "Select a PowerShell Script";
            filePickerOptions.AllowMultiple = true;
            filePickerOptions.FileTypeFilter = SysIOPickerTypes.Any;
            var result = await this.OpenFileDialogAsync(filePickerOptions);
            if (result != null && result.Any())
            {
                List<FileSystemNode> list = new();
                foreach (string item in result)
                {
                    if (SupportingFiles.Where(f => f.FullPath == item).Any()) { continue; }
                    string name = Path.GetFileName(item);
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(item))
                    {
                        continue;
                    }
                    SupportingFiles.Add(new FileSystemNode(item));
                }
            }
            OnPropertyChanged(nameof(SupportingFiles));
        }

        [RelayCommand]
        public async Task TestPowerShellScript()
        {
            if (ScriptDoc == null || string.IsNullOrWhiteSpace(ScriptDoc.Text))
            {
                return;
            }
            // Run it the way the suite does on the device (Windows PowerShell 5.1, -File, the output a rule
            // reads), not with the PowerShell 7 SDK in this process, so Test can't pass a script that fails there.
            // Read up front: a TextDocument can only be used from its own thread, which the awaits below may leave.
            string scriptText = ScriptDoc.Text;
            string testDirectory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            try
            {
                IsScriptRunning = true;
                Directory.CreateDirectory(testDirectory);
                string workingDirectory = testDirectory;
                string scriptDirectory = testDirectory;
                if (LinkedPackage != null)
                {
                    // As on the device: the package's folder is the working directory, and the script sits with its
                    // supporting files. This is a copy, so a test never changes the packager's own source files.
                    IReadOnlyList<FileSystemNode> packageFiles = LinkedPackage.Files;
                    workingDirectory = Path.Combine(testDirectory, "Package");
                    scriptDirectory = Path.Combine(testDirectory, "Script");
                    Directory.CreateDirectory(workingDirectory);
                    Directory.CreateDirectory(scriptDirectory);
                    string packageDirectory = workingDirectory;
                    await Task.Run(() => SuiteBuilder.CopyFileSystemNodes(packageFiles, packageDirectory));
                }
                foreach (FileSystemNode file in SupportingFiles)
                {
                    File.Copy(file.FullPath, Path.Combine(scriptDirectory, file.Name!), true);
                }
                string scriptPath = Path.Combine(scriptDirectory, $"{Guid.NewGuid()}.ps1");
                await File.WriteAllTextAsync(scriptPath, scriptText);

                string args = IsRuleMode || string.IsNullOrWhiteSpace(ScriptArgs) ? string.Empty : " " + ScriptArgs;
                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = WindowsPowerShellPath,
                    Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{scriptPath}\"{args}",
                    WorkingDirectory = workingDirectory,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using Process process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start Windows PowerShell.");
                Task<string> stdout = process.StandardOutput.ReadToEndAsync();
                Task<string> stderr = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();

                string output = NonBlankLines(await stdout);
                string errors = (await stderr).Trim();

                if (process.ExitCode != 0)
                {
                    string reason = errors.Length > 0 ? errors : $"the script exited with code {process.ExitCode}";
                    AppLog.Warning($"PowerShell script test run failed: {reason}", "PowerShell");
                    ScriptOutput = output.Length > 0
                        ? $"{output}{Environment.NewLine}An error occurred: {reason}"
                        : $"An error occurred: {reason}";
                }
                else if (errors.Length > 0)
                {
                    ScriptOutput = output.Length > 0
                        ? $"{output}{Environment.NewLine}Errors (the script still exited with 0):{Environment.NewLine}{errors}"
                        : $"Errors (the script still exited with 0):{Environment.NewLine}{errors}";
                }
                else
                {
                    ScriptOutput = output.Length > 0 ? output : "Successfully executed";
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception)
            {
                AppLog.Warning($"PowerShell script test run failed: {ex.Message}", "PowerShell");
                ScriptOutput = $"An error occurred: {ex.Message}";
            }
            finally
            {
                IsScriptRunning = false;
                if (Directory.Exists(testDirectory))
                {
                    try { Directory.Delete(testDirectory, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
        }

        private static readonly string WindowsPowerShellPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");

        // Same shaping as the PowerShell rule's output on the device: blank lines dropped, the rest joined.
        private static string NonBlankLines(string text) =>
            string.Join(Environment.NewLine, text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => !string.IsNullOrWhiteSpace(l))).Trim();
    }
}
