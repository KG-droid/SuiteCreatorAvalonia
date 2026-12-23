using SuiteCreatorAvalonia.Enums;
using SuiteCreatorAvalonia.Models.Common;
using SuiteCreatorAvalonia.Models.Package;
using SuiteOperations.Events;
using SuiteOperations.Package;
using SuiteTools;
using System.Collections;
using Windows.Storage;
using Log = Logger.Log;

namespace SuiteExecutor
{
    internal partial class Suite
    {
        internal void ResolveExtractedPaths()
        {
            _log.WriteLog("Resolving extracted file paths against suite root directory", "PathResolution", Log.Severity.Info);
            ResolvePackagePaths();
            ResolveEventPaths();
        }

        private void ResolvePackagePaths()
        {
            foreach (PackageBase package in _suiteConfig.Packages)
            {
                string packageDir = GetResolvedPackageDirectory(package.Id);

                switch (package)
                {
                    case MSIExec msi:
                        if (_action != SuiteAction.Removal)
                        {
                            ResolveMSIExecPaths(msi, packageDir);
                        }
                        break;
                    case MSIxExec msix:
                        if (_action != SuiteAction.Removal)
                        {
                            ResolveMSIxExecPaths(msix, packageDir);
                        }
                        break;
                    case OtherExec other:
                        other.SourceDir = packageDir;
                        _log.WriteLog($"Set OtherExec SourceDir for '{other.Name}': {packageDir}", "PathResolution", Log.Severity.Info);
                        ResolveRelativeFileVarsInCommand(other.InstallCommand, packageDir);
                        ResolveRelativeFileVarsInCommand(other.RollbackCommand, packageDir);
                        // Removal.RemoveCommands must stay relative through a Deployment run: CreateUninstallMedia()
                        // later clones _suiteConfig as-is to persist a standalone uninstall SuiteConfig.scfg, and
                        // GetUninstallRelativeFilePaths()/CopyPackageFileForUninstall() need the raw relative paths
                        // to know which files to bundle. OtherExec.ExecuteUninstall() isn't invoked during
                        // Deployment anyway (only during a later Removal run, or via Rollback), so resolving here
                        // would only corrupt that snapshot without being needed for this run's own execution.
                        if (_action != SuiteAction.Deployment)
                        {
                            ResolveRemovalRelativeFileVars(other.Removal, packageDir);
                        }
                        break;
                    case OtherRemovalExec otherRem:
                        otherRem.SourceDir = packageDir;
                        _log.WriteLog($"Set OtherRemovalExec SourceDir for '{otherRem.Name}': {packageDir}", "PathResolution", Log.Severity.Info);
                        ResolveRemovalRelativeFileVars(otherRem.Removal, packageDir);
                        break;
                    case MSIRemovalExec msiRem:
                        if (msiRem.RepairOldProductOnFailure && !string.IsNullOrWhiteSpace(msiRem.RepairMsiPath))
                        {
                            ResolveMSIRemovalExecRepairPath(msiRem, packageDir);
                        }
                        break;
                    case MSIxRemovalExec:
                        // No file paths to resolve — these use removal codes
                        break;
                }
            }
        }

        private void ResolveRemovalRelativeFileVars(OtherRemovalObject? removal, string packageDir)
        {
            if (removal is OtherCMDRemoval cmdRemoval && cmdRemoval.RemoveCommands != null)
            {
                foreach (List<VariableText> commandList in cmdRemoval.RemoveCommands)
                {
                    ResolveRelativeFileVarsInCommand(commandList, packageDir);
                }
            }
        }

        private void ResolveRelativeFileVarsInCommand(List<VariableText>? command, string packageDir)
        {
            if (command == null) return;
            foreach (RelativeFileVar fileVar in command.OfType<RelativeFileVar>())
            {
                if (!string.IsNullOrEmpty(fileVar.RelativePath))
                {
                    fileVar.RelativePath = Path.Combine(packageDir, fileVar.RelativePath);
                    _log.WriteLog($"Resolved OtherPkg command file: {fileVar.RelativePath}", "PathResolution", Log.Severity.Info);
                }
            }
        }

        private string GetResolvedPackageDirectory(Guid packageId)
        {
            string singularPackageDir = Path.Combine(_suiteRootDir, "Package", packageId.ToString());
            if (Directory.Exists(singularPackageDir))
            {
                return singularPackageDir;
            }

            string pluralPackageDir = Path.Combine(_suiteRootDir, "Packages", packageId.ToString());
            if (Directory.Exists(pluralPackageDir))
            {
                return pluralPackageDir;
            }

            return singularPackageDir;
        }

        // A rollback installs the old version from the package's Rollback folder, so a linked script works on
        // those files instead. A rollback that only uninstalls has no such folder.
        private string GetLinkedPackageDirectory(Guid packageId)
        {
            string packageDir = GetResolvedPackageDirectory(packageId);
            if (_action == SuiteAction.Rollback &&
                _suiteConfig.Packages.Any(p => p.Id == packageId && p is MSIExec { Rollback: not null }))
            {
                string rollbackDir = Path.Combine(packageDir, "Rollback");
                if (Directory.Exists(rollbackDir))
                {
                    return rollbackDir;
                }
            }

            return packageDir;
        }

        private void ResolveMSIExecPaths(MSIExec msi, string packageDir)
        {
            if (!Directory.Exists(packageDir))
            {
                _log.WriteLog($"Package directory not found for MSI '{msi.Name}': {packageDir}", "PathResolution", Log.Severity.Warning);
                return;
            }

            (msi.MSIFile, msi.TransformsFile, msi.PatchFile) = FindMSIFiles(msi, packageDir);
            _log.WriteLog($"Resolved files for MSI '{msi.Name}': MSI: {msi.MSIFile ?? "not found"}, transforms: {msi.TransformsFile ?? "none"}, patch: {msi.PatchFile ?? "none"}", "PathResolution", Log.Severity.Info);

            string rollbackDir = Path.Combine(packageDir, "Rollback");
            if (msi.Rollback == null || !Directory.Exists(rollbackDir)) return;

            (msi.RollbackMSIFile, msi.RollbackTransformsFile, msi.RollbackPatchFile) = FindMSIFiles(msi.Rollback as MSIExec, rollbackDir);
            _log.WriteLog($"Resolved rollback files for MSI '{msi.Name}': MSI: {msi.RollbackMSIFile ?? "not found"}, transforms: {msi.RollbackTransformsFile ?? "none"}, patch: {msi.RollbackPatchFile ?? "none"}", "PathResolution", Log.Severity.Info);

            if (msi.Rollback is MSIExec rollbackExec && File.Exists(msi.RollbackMSIFile))
            {
                Hashtable rollbackProps = MSITools.GetMSIProperties(msi.RollbackMSIFile);
                rollbackExec.ProductCode = rollbackProps["ProductCode"] as string;
                rollbackExec.UpgradeCode = rollbackProps["UpgradeCode"] as string;
                rollbackExec.Architecture = MSITools.GetMSISummaryInfoFromMSI(msi.RollbackMSIFile).Is64Bit()
                    ? System.Runtime.InteropServices.Architecture.X64
                    : System.Runtime.InteropServices.Architecture.X86;
                _log.WriteLog($"Resolved rollback ProductCode/UpgradeCode for '{msi.Name}': {rollbackExec.ProductCode} / {rollbackExec.UpgradeCode}", "PathResolution", Log.Severity.Info);
            }
        }

        // The folder can hold other MSI, transforms and patch files when adjacent files are included, so use the ones
        // named in the config and never guess: running the wrong one would install something the packager didn't pick.
        // Suites built before the names were stored have none, so fall back to the first of each as they always have.
        private static (string? MSI, string? Transforms, string? Patch) FindMSIFiles(MSIExec? built, string directory)
        {
            if (string.IsNullOrWhiteSpace(built?.MSIFile))
            {
                return (Directory.GetFiles(directory, "*.msi").FirstOrDefault(),
                    Directory.GetFiles(directory, "*.mst").FirstOrDefault(),
                    Directory.GetFiles(directory, "*.msp").FirstOrDefault());
            }

            string? InDirectory(string? file) => string.IsNullOrWhiteSpace(file) ? null : Path.Combine(directory, Path.GetFileName(file));
            return (InDirectory(built.MSIFile), InDirectory(built.TransformsFile), InDirectory(built.PatchFile));
        }

        private void ResolveMSIRemovalExecRepairPath(MSIRemovalExec msiRem, string packageDir)
        {
            string repairDir = Path.Combine(packageDir, "Repair");
            if (!Directory.Exists(repairDir))
            {
                _log.WriteLog($"Repair directory not found for MSI removal '{msiRem.Name}': {repairDir}", "PathResolution", Log.Severity.Warning);
                return;
            }

            string[] repairMsiFiles = Directory.GetFiles(repairDir, "*.msi");
            if (repairMsiFiles.Length > 0)
            {
                msiRem.RepairMsiPath = repairMsiFiles[0];
                _log.WriteLog($"Resolved repair MSI file for '{msiRem.Name}': {msiRem.RepairMsiPath}", "PathResolution", Log.Severity.Info);
            }
        }

        private void ResolveMSIxExecPaths(MSIxExec msix, string packageDir)
        {
            if (!Directory.Exists(packageDir))
            {
                _log.WriteLog($"Package directory not found for MSIx '{msix.Name}': {packageDir}", "PathResolution", Log.Severity.Warning);
                return;
            }

            string[] msixFiles = Directory.GetFiles(packageDir, "*.msix")
                .Concat(Directory.GetFiles(packageDir, "*.msixbundle"))
                .Concat(Directory.GetFiles(packageDir, "*.appx"))
                .Concat(Directory.GetFiles(packageDir, "*.appxbundle"))
                .ToArray();

            if (msixFiles.Length > 0)
            {
                msix.MSIxFile = msixFiles[0];
                _log.WriteLog($"Resolved MSIx file for '{msix.Name}': {msix.MSIxFile}", "PathResolution", Log.Severity.Info);
            }

            ResolveMSIxDependents(msix, packageDir);
            if (msix.Rollback != null)
            {
                ResolveMSIxDependents(msix.Rollback, packageDir);
                string rollbackDir = Path.Combine(packageDir, "Rollback");
                if (Directory.Exists(rollbackDir))
                {
                    string[] rollbackMsixFiles = Directory.GetFiles(rollbackDir, "*.msix")
                        .Concat(Directory.GetFiles(rollbackDir, "*.msixbundle"))
                        .Concat(Directory.GetFiles(rollbackDir, "*.appx"))
                        .Concat(Directory.GetFiles(rollbackDir, "*.appxbundle"))
                        .ToArray();

                    if (rollbackMsixFiles.Length > 0)
                    {
                        msix.Rollback.MSIxFile = rollbackMsixFiles[0];
                        _log.WriteLog($"Resolved rollback MSIx file for '{msix.Name}': {msix.Rollback.MSIxFile}", "PathResolution", Log.Severity.Info);

                        if (msix.Rollback is MSIxExec rollbackExec)
                        {
                            using SuiteTools.MSIx rollbackMsixInfo = new(rollbackExec.MSIxFile!);
                            rollbackExec.PackageFamilyName = rollbackMsixInfo.PackageFamilyName;
                            rollbackExec.PackageFullName = rollbackMsixInfo.PackageFullName;
                            _log.WriteLog($"Resolved rollback PackageFamilyName/PackageFullName for '{msix.Name}': {rollbackExec.PackageFamilyName} / {rollbackExec.PackageFullName}", "PathResolution", Log.Severity.Info);
                        }
                    }
                }
            }
        }

        private static void ResolveMSIxDependents(SuiteCreatorAvalonia.Models.Package.MSIx msix, string packageDir)
        {
            // Path.Combine leaves a full path alone: suites built before dependencies were bundled have those
            msix.Dependents = msix.Dependents?.Select(d => Path.Combine(packageDir, d)).ToList();
        }

        private void ResolveEventPaths()
        {
            // Certificate events
            if (_suiteConfig.CertEvents != null && _action != SuiteAction.Removal)
            {
                foreach (CertExecEvent cert in _suiteConfig.CertEvents)
                {
                    if (cert.Action == CertAction.Add)
                    {
                        string certDir = Path.Combine(_suiteRootDir, "Certificate", cert.Id.ToString());
                        string certFile = FindFirstFileInDirectory(certDir);
                        cert.FilePath = certFile;
                        _log.WriteLog($"Resolved certificate file: {certFile}", "PathResolution", Log.Severity.Info);
                    }
                }
            }

            // Driver events (the whole driver package folder is bundled, so pick the .inf out of it)
            if (_suiteConfig.DriverEvents != null && _action != SuiteAction.Removal)
            {
                foreach (DriverExecEvent driver in _suiteConfig.DriverEvents)
                {
                    if (driver.Action == DriverAction.Install)
                    {
                        string driverDir = Path.Combine(_suiteRootDir, "Driver", driver.Id.ToString());
                        if (!Directory.Exists(driverDir))
                        {
                            throw new DirectoryNotFoundException($"Could not find driver directory: {driverDir}");
                        }
                        string[] infFiles = Directory.GetFiles(driverDir, "*.inf", SearchOption.AllDirectories);
                        string? infFile = infFiles.FirstOrDefault(f =>
                            !string.IsNullOrWhiteSpace(driver.InfName) &&
                            Path.GetFileName(f).Equals(driver.InfName, StringComparison.OrdinalIgnoreCase))
                            ?? infFiles.FirstOrDefault();
                        if (infFile == null)
                        {
                            throw new FileNotFoundException($"Could not find an .inf file within directory: {driverDir}");
                        }
                        driver.InfPath = infFile;
                        _log.WriteLog($"Resolved driver .inf file: {infFile}", "PathResolution", Log.Severity.Info);
                    }
                }
            }

            // Font events (the font file, or the font files from a folder, are bundled flat into the event's folder)
            if (_suiteConfig.FontEvents != null && _action != SuiteAction.Removal)
            {
                foreach (FontExecEvent font in _suiteConfig.FontEvents)
                {
                    if (font.Action == FontAction.Install)
                    {
                        string fontDir = Path.Combine(_suiteRootDir, "Font", font.Id.ToString());
                        if (!Directory.Exists(fontDir))
                        {
                            throw new DirectoryNotFoundException($"Could not find font directory: {fontDir}");
                        }
                        font.FontPath = fontDir;
                        _log.WriteLog($"Resolved font directory: {fontDir}", "PathResolution", Log.Severity.Info);
                    }
                }
            }

            // Shortcut events (a manually chosen icon file is bundled into the event's folder)
            if (_suiteConfig.ShortcutEvents != null && _action != SuiteAction.Removal)
            {
                foreach (ShortcutExecEvent shortcut in _suiteConfig.ShortcutEvents)
                {
                    if (shortcut.ShortAction == ShortcutAction.Create && shortcut.IsManualIcon && shortcut.IsPathIcon
                        && !string.IsNullOrWhiteSpace(shortcut.IconPath) && !Path.IsPathRooted(shortcut.IconPath))
                    {
                        string iconFile = Path.Combine(_suiteRootDir, "Shortcut", shortcut.Id.ToString(), shortcut.IconPath);
                        shortcut.IconPath = iconFile;
                        _log.WriteLog($"Resolved shortcut icon file: {iconFile}", "PathResolution", Log.Severity.Info);
                    }
                }
            }

            // Registry events. A non-permanent Import event gets reversed into a value removal on a Removal
            // run (see Registry.Reverse()/RegExecEvent.RemoveValuesFromImportedRegFile), which still needs
            // the original .reg file's contents - so resolve it then too, from the uninstall media's own
            // Registry/{id} folder (CopyUninstallRegistryFiles stages it there for exactly this). A permanent
            // Import never gets reversed and its file was never copied to uninstall media, so skip it.
            if (_suiteConfig.RegistryEvents != null)
            {
                foreach (RegExecEvent reg in _suiteConfig.RegistryEvents)
                {
                    if (reg.Action != RegAction.Import) continue;
                    if (_action == SuiteAction.Removal && reg.IsPermanent) continue;

                    string regDir = Path.Combine(_suiteRootDir, "Registry", reg.Id.ToString());
                    string regFile = FindFirstFileInDirectory(regDir);
                    reg.RegFilePath = new Uri(regFile);
                    _log.WriteLog($"Resolved registry file: {regFile}", "PathResolution", Log.Severity.Info);
                }
            }

            // PowerShell events
            if (_suiteConfig.PowerShellEvents != null)
            {
                foreach (PowerShellExecEvent ps in _suiteConfig.PowerShellEvents)
                {
                    string psDir = Path.Combine(_suiteRootDir, "PowerShell", ps.Id.ToString());

                    // A linked (non-embedded) script was copied directly into psDir at build time. An
                    // embedded script (typed into the editor) has no file here — only its own Support
                    // subfolder, if any — and travels with the config as ScriptDoc instead, so there is
                    // nothing to resolve on disk for it.
                    if (Directory.Exists(psDir) && Directory.GetFiles(psDir).Length > 0)
                    {
                        string psFile = FindFirstFileInDirectory(psDir);
                        ps.ScriptPath = psFile;
                        _log.WriteLog($"Resolved PowerShell script for '{ps.ScriptName}': {psFile}", "PathResolution", Log.Severity.Info);
                    }
                    else
                    {
                        _log.WriteLog($"No linked script file found for '{ps.ScriptName}'; using embedded script text.", "PathResolution", Log.Severity.Info);
                    }

                    string supportDir = Path.Combine(psDir, "Support");
                    if (Directory.Exists(supportDir) && Directory.GetFileSystemEntries(supportDir).Length > 0)
                    {
                        ps.SupportFilesDir = supportDir;
                        _log.WriteLog($"Resolved PowerShell support files directory for '{ps.ScriptName}': {supportDir}", "PathResolution", Log.Severity.Info);
                    }

                    if (ps.LinkedPackageId is Guid linkedPackageId)
                    {
                        string linkedPackageDir = GetLinkedPackageDirectory(linkedPackageId);
                        if (Directory.Exists(linkedPackageDir))
                        {
                            ps.LinkedPackageDir = linkedPackageDir;
                            _log.WriteLog($"Resolved linked package folder for PowerShell script '{ps.ScriptName}': {linkedPackageDir}", "PathResolution", Log.Severity.Info);
                        }
                        else
                        {
                            // Only an error if the script actually gets to run (see PowerShellExecEvent).
                            _log.WriteLog($"Linked package folder not found for PowerShell script '{ps.ScriptName}': {linkedPackageDir}", "PathResolution", Log.Severity.Warning);
                        }
                    }
                }
            }

            // File events (Deploy action only — source files are extracted to File/{id}/)
            if (_suiteConfig.FileEvents != null && _action != SuiteAction.Removal)
            {
                foreach (FileExecEvent file in _suiteConfig.FileEvents)
                {
                    if (file.Action == FileSysIOAction.Deploy)
                    {
                        string? path;
                        if (file.FileSysIOType == FileSysIOType.File)
                        {
                            string fileDir = Path.Combine(_suiteRootDir, "File", file.Id.ToString());
                            path = FindFirstFileInDirectory(fileDir);
                            file.SourcePath = new List<VariableText> { new LiteralText(path) };
                        }
                        else
                        {
                            path = Path.Combine(_suiteRootDir, "File", file.Id.ToString());
                            if (!Directory.Exists(path) || !Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Any())
                                throw new FileNotFoundException($"Could not find any files within directory: {path}");
                            file.SourcePath = new List<VariableText> { new LiteralText(path) };
                        }
                        _log.WriteLog($"Resolved deploy source directory: {path}", "PathResolution", Log.Severity.Info);
                    }
                }
            }

            // Executable events
            if (_suiteConfig.ExecutableEvents != null)
            {
                foreach (ExecutableExecEvent exe in _suiteConfig.ExecutableEvents)
                {
                    string exeDir = Path.Combine(_suiteRootDir, "Executable", exe.Id.ToString());
                    if (Directory.Exists(exeDir))
                    {
                        IEnumerable<RelativeFileVar>? fileVars = exe.Command?.OfType<RelativeFileVar>();
                        if (fileVars != null && fileVars.Count() > 0)
                        {
                            foreach (RelativeFileVar fileVar in fileVars)
                            {
                                if (!string.IsNullOrEmpty(fileVar.RelativePath))
                                {
                                    fileVar.RelativePath = Path.Combine(exeDir, fileVar.RelativePath);
                                    _log.WriteLog($"Resolved executable file: {fileVar.RelativePath}", "PathResolution", Log.Severity.Info);
                                }   
                            }
                        }
                        
                    }
                }
            }

            // Browser extension events (local install only)
            if (_suiteConfig.ExtensionEvents != null && _action != SuiteAction.Removal)
            {
                foreach (BrowserExExecEvent ext in _suiteConfig.ExtensionEvents)
                {
                    if (ext.Action == ExtAction.Install && ext.Source == BrowserExtensionSource.Local)
                    {
                        string extDir = Path.Combine(_suiteRootDir, "BrowserExt", ext.Id.ToString());
                        if (!Directory.Exists(extDir))
                        {
                            throw new DirectoryNotFoundException($"Could not find browser extension directory: {extDir}");
                        }
                        ext.ExtPath = extDir;
                        _log.WriteLog($"Resolved browser extension path: {extDir}", "PathResolution", Log.Severity.Info);
                    }
                }
            }
        }

        private string FindFirstFileInDirectory(string directory)
        {
            if (Directory.Exists(directory))
            {
                string[] files = Directory.GetFiles(directory);
                if (files.Length > 0)
                {
                    return files[0];
                }
            }
            throw new FileNotFoundException($"Could not find any files within directory: {directory}");
        }
    }
}
