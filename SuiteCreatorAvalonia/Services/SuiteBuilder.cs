using Avalonia.Controls;
using Avalonia.Labs.Gif;
using Avalonia.Platform;
using Material.Icons;
using SuiteCreatorAvalonia.Models.Common;
using SuiteCreatorAvalonia.Models.Common.TreeNodes;
using SuiteCreatorAvalonia.Models.Events;
using SuiteCreatorAvalonia.Models.Package;
using SuiteCreatorAvalonia.Models.Rules;
using SuiteCreatorAvalonia.Tools;
using SuiteOperations;
using SuiteOperations.Package;
using SuiteTools;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using static SuiteTools.MSITools;
using Environment = SuiteCreatorAvalonia.Models.Events.Environment;

namespace SuiteCreatorAvalonia.Services
{
    public readonly record struct BuildProgress(string Stage, double? PercentComplete = null);

    public class SuiteBuilder
    {
        private SuiteCoreManager _suiteCoreManager;
        private AppSettingsControl _appSettingsControl;
        public bool _isBuilding = false;
        private List<SuiteValidationError>? _validationReport = null;
        private const string _uninstallKeyBase32 = @"Computer\HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";
        private const string _uninstallKeyBase64 = @"Computer\HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        public event EventHandler<SuiteBuiltEventArgs>? SuiteBuilt;
        private string _suiteUserPopupName = "SuiteUserPopup.exe";
        private string _suiteProgressPopupName = "SuiteProgressPopup.exe";
        private const string _suiteSfxStubFileName = "SuiteSfxStub.exe";
        private string _suiteSfxStubName = _suiteSfxStubFileName;

        internal List<SuiteValidationError>? GetValidationReport()
        {
            return _validationReport;
        }

        public SuiteBuilder(SuiteCoreManager suiteCoreManager, AppSettingsControl appSettingsControl)
        {
            _suiteCoreManager = suiteCoreManager;
            _appSettingsControl = appSettingsControl;
        }

        internal async Task<List<SuiteValidationError>?> Build(CancellationToken cancellationToken, IProgress<BuildProgress>? progress = null)
        {
            void Report(string s) => progress?.Report(new BuildProgress(s));

            AppLog.Info($"Build started for project: {_suiteCoreManager.GetProjectName()}", "SuiteBuilder");
            Report("Validating configuration");
            ValidateConfig();
            if (_validationReport != null)
            {
                AppLog.Warning($"Build stopped, validation failed with {_validationReport.Count} error(s)", "SuiteBuilder");
                SuiteBuilt?.Invoke(this, new SuiteBuiltEventArgs(string.Empty, null));
                return _validationReport;
            }
            Report("Saving project");
            await _suiteCoreManager.SaveAsync();
            // Pre-fetch all UI-thread-bound data before entering Task.Run
            Report("Preparing build configuration");
            SuiteExecConfig suiteExecConfig = CreateSuiteExecConfig(_suiteCoreManager, _appSettingsControl.GetGlobalPopupCondition());
            List<BrowserExt> extensionEvents = _suiteCoreManager.GetExtensionEvents().ToList();
            List<Cert> certEvents = _suiteCoreManager.GetCertEvents().ToList();
            List<Driver> driverEvents = _suiteCoreManager.GetDriverEvents().ToList();
            List<SystemFont> fontEvents = _suiteCoreManager.GetFontEvents().ToList();
            List<PackageBase> packages = _suiteCoreManager.GetPackages().ToList();
            List<FileSysIO> fileEvents = _suiteCoreManager.GetFileEvents().ToList();
            List<Executable> executableEvents = _suiteCoreManager.GetExecutableEvents().ToList();
            List<PowerShell> powerShellEvents = _suiteCoreManager.GetPowerShellEvents().ToList();
            List<Registry> registryEvents = _suiteCoreManager.GetRegistryEvents().ToList();
            Popup popupSettings = _suiteCoreManager.GetPopupSettings();
            suiteExecConfig.CompanyLogoBackgroundColor = _appSettingsControl.GetCompanyLogoBackgroundColor();
            string? companyLogoBase64 = _appSettingsControl.GetCompanyLogoBase64();
            // Extract logo bytes on the UI thread to avoid cross-thread access violations inside Task.Run
            byte[]? companyLogoBytes = null;
            string? companyLogoExt = null;
            if (!string.IsNullOrWhiteSpace(companyLogoBase64))
            {
                Control companyLogo = _appSettingsControl.GetCompanyLogo();
                if (companyLogo is GifImage gif && gif.Source is GifStreamSource gifStream)
                {
                    Stream gifSrc = gifStream.GetStream();
                    if (gifSrc.CanSeek) gifSrc.Position = 0;
                    using var ms = new MemoryStream();
                    gifSrc.CopyTo(ms);
                    companyLogoBytes = ms.ToArray();
                    companyLogoExt = ".gif";
                }
                else if (companyLogo is Avalonia.Controls.Image img && img.Source is Avalonia.Media.Imaging.Bitmap bmp)
                {
                    using var ms = new MemoryStream();
                    bmp.Save(ms);
                    companyLogoBytes = ms.ToArray();
                    companyLogoExt = ".png";
                }
            }
            string? buildPath = null;
            DateTime buildTime = DateTime.Now;
            await Task.Run(() =>
            {
                buildPath = CreateSuiteFiles(suiteExecConfig, extensionEvents, certEvents, driverEvents, fontEvents, packages, fileEvents, executableEvents, powerShellEvents, registryEvents, popupSettings, companyLogoBase64, companyLogoBytes, companyLogoExt, progress, cancellationToken);
            }, cancellationToken);
            Report("Finalizing build");
            Build buildSettings = _suiteCoreManager.GetBuildSettings();
            buildSettings.Detection = $@"Set to a Detection Reg Key of: {(buildSettings.Architecture == SuiteCreatorAvalonia.Enums.Architecture.x64 ? _uninstallKeyBase64 : _uninstallKeyBase32)}\{{{buildSettings.UpgradeCode}}}, with a Property detection of: DisplayVersion greater or equal to {buildSettings.SuiteVersion}";
            _suiteCoreManager.UpdateBuildSettings(buildSettings);
            AppLog.Info($"Build completed, output at: {buildPath}", "SuiteBuilder");
            SuiteBuilt?.Invoke(this, new SuiteBuiltEventArgs(buildPath ?? string.Empty, buildTime));
            return null;
        }

        internal static SuiteExecConfig CreateSuiteExecConfig(SuiteCoreManager suiteCoreManager, string? globalCondition)
        {
            var log = new Logger.Log("C:\\Modern-Workplace-Logs\\SuiteBuilder.log");
            SuiteExecConfig suiteExecConfig = new();
            suiteExecConfig.ProjectName = suiteCoreManager.GetProjectName();
            List<RuleSet> ruleSets = suiteCoreManager.GetRuleSets().Select(rs => rs.Clone()).ToList();
            suiteExecConfig.RuleSets = ruleSets;
            List<PackageBase> execPackages = new List<PackageBase>();
            foreach (PackageBase pkg in suiteCoreManager.GetPackages())
            {
                switch (pkg)
                {
                    case MSIPkg msiPkg:
                        if (string.IsNullOrEmpty(msiPkg.MSIPath)) throw new ArgumentNullException("MSIFile must be set before executing.", nameof(msiPkg.MSIPath));
                        Architecture architecture = GetMSISummaryInfoFromMSI(msiPkg.MSIPath).Is64Bit() ? Architecture.X64 : Architecture.X86;
                        Hashtable msiProps = GetMSIProperties(msiPkg.MSIPath);

                        string? upgradeCode = msiProps["UpgradeCode"] as string;
                        if (string.IsNullOrEmpty(upgradeCode))
                            throw new Exception("Could not determine UpgradeCode from the MSI");

                        string? productCode = msiProps["ProductCode"] as string;
                        if (string.IsNullOrEmpty(productCode))
                            throw new Exception("Could not determine ProductCode from the MSI");

                        execPackages.Add(new MSIExec(log)
                        {
                            Id = msiPkg.Id,
                            Name = msiPkg.Name,
                            RequirementRuleSetId = msiPkg.RequirementRuleSetId,
                            // Names only, so the device knows which of the bundled files to use without the paths on this machine
                            MSIFile = GetBundledFileName(msiPkg.MSIPath),
                            TransformsFile = GetBundledFileName(msiPkg.TransformsPath),
                            PatchFile = GetBundledFileName(msiPkg.PatchPath),
                            SecureTransforms = msiPkg.SecureTransforms,
                            Context = msiPkg.Context,
                            IsCreateLog = msiPkg.IsCreateLog,
                            IsRemoveFamily = msiPkg.IsRemoveFamily,
                            LegacyLongFilePath = msiPkg.LegacyLongFilePath,
                            LogPath = msiPkg.LogPath,
                            RestartBehavior = msiPkg.RestartBehavior,
                            RemoveOnSuiteRemoval = msiPkg.RemoveOnSuiteRemoval,
                            Properties = msiPkg.Properties?.Select(p => p.Clone()).ToList(),
                            EstimatedInstallSeconds = msiPkg.EstimatedInstallSeconds,
                            EstimatedUninstallSeconds = msiPkg.EstimatedUninstallSeconds,
                            Rollback = msiPkg.Rollback != null
                                ? new MSIExec(log)
                                {
                                    Id = msiPkg.Rollback.Id,
                                    Name = msiPkg.Rollback.Name,
                                    RequirementRuleSetId = msiPkg.Rollback.RequirementRuleSetId,
                                    MSIFile = GetBundledFileName((msiPkg.Rollback as MSIPkg)?.MSIPath),
                                    TransformsFile = GetBundledFileName((msiPkg.Rollback as MSIPkg)?.TransformsPath),
                                    PatchFile = GetBundledFileName((msiPkg.Rollback as MSIPkg)?.PatchPath),
                                    SecureTransforms = msiPkg.Rollback.SecureTransforms,
                                    Context = msiPkg.Rollback.Context,
                                    IsCreateLog = msiPkg.Rollback.IsCreateLog,
                                    IsRemoveFamily = msiPkg.Rollback.IsRemoveFamily,
                                    LegacyLongFilePath = msiPkg.Rollback.LegacyLongFilePath,
                                    LogPath = msiPkg.Rollback.LogPath,
                                    RestartBehavior = msiPkg.Rollback.RestartBehavior,
                                    Properties = msiPkg.Rollback.Properties?.Select(p => p.Clone()).ToList(),
                                    EstimatedInstallSeconds = msiPkg.Rollback.EstimatedInstallSeconds,
                                    EstimatedUninstallSeconds = msiPkg.Rollback.EstimatedUninstallSeconds
                                }
                                : null,
                            UpgradeCode = upgradeCode,
                            ProductCode = productCode,
                            Architecture = architecture
                        });
                        break;
                    case MSIxPkg msixPkg:
                        if (string.IsNullOrEmpty(msixPkg.MSIxPath)) throw new ArgumentNullException("MSIxPath must be set before executing.", nameof(msixPkg.MSIxPath));
                        string? packageFullName = null;
                        string? packageFamilyName = null;
                        using (var msix = new SuiteTools.MSIx(msixPkg.MSIxPath))
                        {
                            packageFullName = msix.PackageFullName;
                            packageFamilyName = msix.PackageFamilyName;
                        }
                        execPackages.Add(new MSIxExec(log)
                        {
                            Id = msixPkg.Id,
                            Name = msixPkg.Name,
                            RequirementRuleSetId = msixPkg.RequirementRuleSetId,
                            IsForceCloseFamily = msixPkg.IsForceCloseFamily,
                            IsForceThisVersion = msixPkg.IsForceThisVersion,
                            IsDeferInUse = msixPkg.IsDeferInUse,
                            HasDependents = msixPkg.HasDependents,
                            Dependents = msixPkg.GetBundledDependents(isRollback: false).Select(d => d.BundledPath).ToList(),
                            RemoveOnSuiteRemoval = msixPkg.RemoveOnSuiteRemoval,
                            EstimatedInstallSeconds = msixPkg.EstimatedInstallSeconds,
                            EstimatedUninstallSeconds = msixPkg.EstimatedUninstallSeconds,
                            Rollback = !string.IsNullOrWhiteSpace(msixPkg.Rollback?.MSIxFile)
                                ? new MSIxExec(log)
                                {
                                    Id = msixPkg.Rollback.Id,
                                    Name = msixPkg.Rollback.Name,
                                    RequirementRuleSetId = msixPkg.Rollback.RequirementRuleSetId,
                                    MSIxFile = msixPkg.Rollback.MSIxFile,
                                    IsForceCloseFamily = msixPkg.Rollback.IsForceCloseFamily,
                                    IsForceThisVersion = msixPkg.Rollback.IsForceThisVersion,
                                    IsDeferInUse = msixPkg.Rollback.IsDeferInUse,
                                    HasDependents = msixPkg.Rollback.HasDependents,
                                    Dependents = (msixPkg.Rollback as MSIxPkg)?.GetBundledDependents(isRollback: true).Select(d => d.BundledPath).ToList(),
                                    EstimatedInstallSeconds = msixPkg.Rollback.EstimatedInstallSeconds,
                                    EstimatedUninstallSeconds = msixPkg.Rollback.EstimatedUninstallSeconds
                                }
                                : null,
                            PackageFamilyName = packageFamilyName,
                            PackageFullName = packageFullName,
                        });
                        break;
                    case MSIRemoval msiRem:
                        execPackages.Add(new MSIRemovalExec(log)
                        {
                            Id = msiRem.Id,
                            Name = msiRem.Name,
                            RequirementRuleSetId = msiRem.RequirementRuleSetId,
                            RemovalCode = msiRem.RemovalCode,
                            IsProductRemoval = msiRem.IsProductRemoval,
                            IsCreateLog = msiRem.IsCreateLog,
                            LogPath = msiRem.LogPath,
                            Context = msiRem.Context,
                            Architecture = msiRem.Architecture,
                            RestartBehavior = msiRem.RestartBehavior,
                            Properties = msiRem.Properties?.Select(p => p.Clone()).ToList(),
                            EstimatedUninstallSeconds = msiRem.EstimatedUninstallSeconds,
                            RepairOldProductOnFailure = msiRem.RepairOldProductOnFailure,
                            RepairMsiPath = string.IsNullOrWhiteSpace(msiRem.RepairMsiPath) ? null : Path.GetFileName(msiRem.RepairMsiPath)
                        });
                        break;
                    case MSIxRemoval msixRem:
                        execPackages.Add(new MSIxRemovalExec(log)
                        {
                            Id = msixRem.Id,
                            Name = msixRem.Name,
                            RequirementRuleSetId = msixRem.RequirementRuleSetId,
                            IsSpecificVersionRemoval = msixRem.IsSpecificVersionRemoval,
                            PFN = msixRem.PFN,
                            EstimatedUninstallSeconds = msixRem.EstimatedUninstallSeconds
                        });
                        break;
                    case OtherPkg otherPkg:
                        execPackages.Add(new OtherExec(log, ruleSets)
                        {
                            Id = otherPkg.Id,
                            Name = otherPkg.Name,
                            RequirementRuleSetId = otherPkg.RequirementRuleSetId,
                            DetectionRuleSetId = otherPkg.DetectionRuleSetId,
                            RollbackDetectionRuleSetId = otherPkg.RollbackDetectionRuleSetId,
                            RemovalType = otherPkg.RemovalType,
                            Removal = ResolveRemovalFileVars(otherPkg.Removal, otherPkg.Files),
                            Context = otherPkg.Context,
                            SecureParams = otherPkg.SecureParams,
                            LegacyLongFilePath = otherPkg.LegacyLongFilePath,
                            RestartBehavior = otherPkg.RestartBehavior,
                            RestartCountdown = otherPkg.RestartCountdown,
                            CustomExitCodes = otherPkg.CustomExitCodes,
                            ExitCodes = otherPkg.ExitCodes?.Select(e => e.Clone()).ToList(),
                            InstallType = otherPkg.InstallType,
                            PowerShellScriptPath = FileNodePath.GetBundledPath(otherPkg.PowerShellScriptPath, otherPkg.Files),
                            PowerShellScriptArgs = otherPkg.PowerShellScriptArgs,
                            RollbackInstallType = otherPkg.RollbackInstallType,
                            RollbackPowerShellScriptPath = FileNodePath.GetBundledPath(otherPkg.RollbackPowerShellScriptPath, otherPkg.Files),
                            RollbackPowerShellScriptArgs = otherPkg.RollbackPowerShellScriptArgs,
                            RemovePowerShellScriptPath = FileNodePath.GetBundledPath(otherPkg.RemovePowerShellScriptPath, otherPkg.Files),
                            RemovePowerShellScriptArgs = otherPkg.RemovePowerShellScriptArgs,
                            InstallCommand = otherPkg.InstallCommand?.Select(c => c is FileVar fv ? new RelativeFileVar(FileNodePath.GetBundledPath(fv.Node.FullPath, otherPkg.Files)) : c.Clone()).ToList(),
                            RollbackCommand = otherPkg.RollbackCommand?.Select(c => c is FileVar fv ? new RelativeFileVar(FileNodePath.GetBundledPath(fv.Node.FullPath, otherPkg.Files)) : c.Clone()).ToList(),
                            RemoveOnSuiteRemoval = otherPkg.RemoveOnSuiteRemoval,
                            EstimatedInstallSeconds = otherPkg.EstimatedInstallSeconds,
                            EstimatedUninstallSeconds = otherPkg.EstimatedUninstallSeconds
                        });
                        break;
                    case OtherRemovalPkg otherRemPkg:
                        execPackages.Add(new OtherRemovalExec(log, ruleSets)
                        {
                            Id = otherRemPkg.Id,
                            Name = otherRemPkg.Name,
                            RequirementRuleSetId = otherRemPkg.RequirementRuleSetId,
                            DetectionRuleSetId = otherRemPkg.DetectionRuleSetId,
                            RemovalType = otherRemPkg.RemovalType,
                            Removal = ResolveRemovalFileVars(otherRemPkg.Removal, otherRemPkg.Files),
                            Context = otherRemPkg.Context,
                            SecureParams = otherRemPkg.SecureParams,
                            LegacyLongFilePath = otherRemPkg.LegacyLongFilePath,
                            RestartBehavior = otherRemPkg.RestartBehavior,
                            RestartCountdown = otherRemPkg.RestartCountdown,
                            CustomExitCodes = otherRemPkg.CustomExitCodes,
                            ExitCodes = otherRemPkg.ExitCodes?.Select(e => e.Clone()).ToList(),
                            PowerShellScriptPath = FileNodePath.GetBundledPath(otherRemPkg.PowerShellScriptPath, otherRemPkg.Files),
                            PowerShellScriptArgs = otherRemPkg.PowerShellScriptArgs,
                            EstimatedUninstallSeconds = otherRemPkg.EstimatedUninstallSeconds
                        });
                        break;
                    default:
                        throw new Exception($"Unknown package type: {pkg.GetType().Name}");
                }
            }

            suiteExecConfig.Packages = execPackages;
            suiteExecConfig.CertEvents = suiteCoreManager.GetCertEvents().Select(cert => new SuiteOperations.Events.CertExecEvent(log)
            {
                Action = cert.Action,
                Store = cert.Store,
                Thumbprint = string.IsNullOrEmpty(cert.Thumbprint) ? cert.GetThumbprintFromFile() : cert.Thumbprint,
                Password = cert.Password,
                Schedules = cert.Schedules.Select(s => s).ToList(),
                Id = cert.Id,
                IsPermanent = cert.IsPermanent,
            }).ToList();
            suiteExecConfig.DriverEvents = suiteCoreManager.GetDriverEvents().Select(driver => new SuiteOperations.Events.DriverExecEvent(log)
            {
                Id = driver.Id,
                Action = driver.Action,
                // InfPath is deliberately not stored: it's a path on this machine, and the executor resolves
                // it from the Driver/{id} folder bundled in the built suite (see Suite.PathResolution).
                // Removal identifies the driver by its original .inf file name, so derive it from
                // the .inf path for install events where it hasn't been set explicitly.
                InfName = string.IsNullOrWhiteSpace(driver.InfName) && !string.IsNullOrWhiteSpace(driver.InfPath)
                    ? Path.GetFileName(driver.InfPath)
                    : driver.InfName,
                IsPermanent = driver.IsPermanent,
                Schedules = driver.Schedules.Select(s => s).ToList(),
            }).ToList();
            suiteExecConfig.FontEvents = suiteCoreManager.GetFontEvents().Select(font => new SuiteOperations.Events.FontExecEvent(log)
            {
                Id = font.Id,
                Action = font.Action,
                // FontPath is deliberately not stored: it's a path on this machine, and the executor resolves
                // it from the Font/{id} folder bundled in the built suite (see Suite.PathResolution).
                // Removal identifies the font by its file name(s), so derive them from the font path
                // for install events where they haven't been set explicitly.
                FontFileName = string.IsNullOrWhiteSpace(font.FontFileName) && !string.IsNullOrWhiteSpace(font.FontPath)
                    ? SystemFont.DeriveFileNames(font.FontPath)
                    : font.FontFileName,
                IsPermanent = font.IsPermanent,
                Schedules = font.Schedules.Select(s => s).ToList(),
            }).ToList();
            suiteExecConfig.ProcClosureEvents = suiteCoreManager.GetProcessClosureEvents().Select(proc => new SuiteOperations.Events.ProcClosureExecEvent(log)
            {
                Id = proc.Id,
                Action = proc.Action,
                Name = proc.Name,
                Schedules = proc.Schedules.Select(s => s).ToList(),
            }).ToList();
            suiteExecConfig.EnvironmentEvents = suiteCoreManager.GetEnvironmentEvents().Select(env => new SuiteOperations.Events.EnvExecEvent(log)
            {
                Id = env.Id,
                Name = env.Name,
                Value = env.Value,
                Behaviour = env.Behaviour,
                Separator = env.Separator,
                Schedules = env.Schedules.Select(s => s).ToList(),
                IsPermanent = env.IsPermanent,
            }).ToList();
            suiteExecConfig.ExecutableEvents = suiteCoreManager.GetExecutableEvents().Select(exe => new SuiteOperations.Events.ExecutableExecEvent(log)
            {
                Id = exe.Id,
                Command = exe.Command?.Select(c => c is FileVar fv ? new RelativeFileVar(FileNodePath.GetBundledPath(fv.Node.FullPath, exe.TreeNodes)) : c).ToList(),
                // A folder on the device, not a bundled file, so its full path is kept. Projects saved before Browse
                // filled it in as text hold it as a FileVar.
                WorkingDIR = exe.WorkingDIR?.Select(w => w is FileVar fv ? new LiteralText(fv.Node.FullPath) : w).ToList(),
                ContinueOnError = exe.ContinueOnError,
                ContinueOnNotFound = exe.ContinueOnNotFound,
                SecureParams = exe.SecureParams,
                Schedules = exe.Schedules.Select(s => s).ToList(),
            }).ToList();
            suiteExecConfig.ExtensionEvents = suiteCoreManager.GetExtensionEvents().Select(ext => new SuiteOperations.Events.BrowserExExecEvent(log)
            {
                Id = ext.Id,
                Action = ext.Action,
                ExtensionId = ext.ExtensionId,
                Browser = ext.Browser,
                Source = ext.Source,
                ExtPath = null, // Resolved by the executor from the bundled BrowserExt/{id} folder, never the admin's path
                Schedules = ext.Schedules.Select(s => s).ToList(),
                IsPermanent = ext.IsPermanent,
            }).ToList();
            suiteExecConfig.FileEvents = suiteCoreManager.GetFileEvents().Select(file => new SuiteOperations.Events.FileExecEvent(log)
            {
                Id = file.Id,
                Action = file.Action,
                FileSysIOType = file.FileSysIOType,
                SourcePath = file.Action == Enums.FileSysIOAction.Deploy ? null : file.SourcePath,
                DestinationPath = file.DestinationPath,
                ReplaceExisting = file.ReplaceExisting,
                DeleteOnlyIfEmpty = file.DeleteOnlyIfEmpty,
                OverridePermissions = file.OverridePermissions,
                Permissions = file.Permissions?.Select(p => p.Clone()).ToList(),
                Schedules = file.Schedules.Select(s => s).ToList(),
                // Folder pickers return a trailing separator, which would make GetFileName return an empty name
                TargetsName = file.SourcePath != null ?
                    Path.GetFileName(Path.TrimEndingDirectorySeparator(
                        string.Join(
                            "", file.SourcePath.Select(s => s.GetValue())
                        )
                    )) :
                    Path.GetFileName(Path.TrimEndingDirectorySeparator(
                        string.Join(
                            "", file.DestinationPath.Select(s => s.GetValue())
                        )
                    )),
                IsPermanent = file.IsPermanent,

            }).ToList();
            suiteExecConfig.PowerShellEvents = suiteCoreManager.GetPowerShellEvents().Select(ps => new SuiteOperations.Events.PowerShellExecEvent(log)
            {
                Id = ps.Id,
                ScriptName = ps.ScriptName,
                ScriptPath = null,
                ScriptDoc = ps.ScriptDoc,
                ScriptArgs = ps.ScriptArgs,
                Context = ps.Context,
                LinkedPackageId = ps.LinkedPackageId,
                Schedules = ps.Schedules.Select(s => s).ToList()
            }).ToList();
            suiteExecConfig.RegistryEvents = suiteCoreManager.GetRegistryEvents().Select(reg => new SuiteOperations.Events.RegExecEvent(log)
            {
                Id = reg.Id,
                Action = reg.Action,
                KeyPath = reg.KeyPath,
                RegFilePath = null,
                PropertyType = reg.PropertyType,
                PropertyName = reg.PropertyName,
                PropertyValue = reg.PropertyValue,
                Overwrite = reg.Overwrite,
                Schedules = reg.Schedules.Select(s => s).ToList(),
                IsPermanent = reg.IsPermanent,
            }).ToList();
            suiteExecConfig.ServiceClosureEvents = suiteCoreManager.GetServiceClosureEvents().Select(svc => new SuiteOperations.Events.ServiceClosureExecEvent(log)
            {
                Id = svc.Id,
                Type = svc.Type,
                Name = svc.Name,
                Schedules = svc.Schedules.Select(s => s).ToList()
            }).ToList();
            suiteExecConfig.ShortcutEvents = suiteCoreManager.GetShortcutEvents().Select(shortcut => new SuiteOperations.Events.ShortcutExecEvent(log)
            {
                Id = shortcut.Id,
                Name = shortcut.Name,
                ShortAction = shortcut.ShortAction,
                Context = shortcut.Context,
                ShortcutType = shortcut.ShortcutType,
                Target = shortcut.Target,
                Arguments = shortcut.Arguments,
                PlacementList = shortcut.PlacementList != null ? new(shortcut.PlacementList) : null,
                WorkingDIR = shortcut.WorkingDIR,
                IsManualIcon = shortcut.IsManualIcon,
                IsPathIcon = shortcut.IsPathIcon,
                IconIndex = shortcut.IsManualIcon && !shortcut.IsPathIcon ? shortcut.IconIndex : 0,
                // A manually chosen icon file is bundled into the suite, so only keep its file name (not this machine's path).
                IconPath = HasBundledShortcutIcon(shortcut) ? Path.GetFileName(shortcut.IconPath) : null,
                Schedules = shortcut.Schedules.Select(s => s).ToList(),
                IsPermanent = shortcut.IsPermanent,
            }).ToList();
            suiteExecConfig.Stages = suiteCoreManager.GetStages()?.ToList();
            suiteExecConfig.BuildSettings = suiteCoreManager.GetBuildSettings();
            suiteExecConfig.PopupSettings = suiteCoreManager.GetPopupSettings();
            if (!string.IsNullOrWhiteSpace(globalCondition))
            {
                suiteExecConfig.HasGlobalPSCondition = true;
                suiteExecConfig.GlobalPSCondition = globalCondition;
            }
            return suiteExecConfig;
        }

        private string? GetVarPathAsString(List<VariableText>? varPath)
        {
            string result = string.Empty;
            if (varPath != null && varPath.Count > 0)
            {
                foreach (VariableText var in varPath)
                {
                    if (var is LiteralText lText)
                    {
                        result += lText.Value;
                    }
                    else if (var is SpecialDIR sdir)
                    {
                        result += sdir.GetValue();
                    }
                    else if (var is FileVar filevar)
                    {
                        result += filevar.Node.FullPath;
                    }
                    else
                    {
                        throw new Exception("Unknown VariableText type. Only LiteralText, File, & SpecialDIR are allowed");
                    }
                }
            }
            return string.IsNullOrWhiteSpace(result) ? null : result;
        }

        private string CreateSuiteFiles(
            SuiteExecConfig suiteExecConfig,
            List<BrowserExt> extensionEvents,
            List<Cert> certEvents,
            List<Driver> driverEvents,
            List<SystemFont> fontEvents,
            List<PackageBase> packages,
            List<FileSysIO> fileEvents,
            List<Executable> executableEvents,
            List<PowerShell> powerShellEvents,
            List<Registry> registryEvents,
            Popup popupSettings,
            string? companyLogoBase64,
            byte[]? companyLogoBytes,
            string? companyLogoExt,
            IProgress<BuildProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            string stage = string.Empty;
            void Report(string s)
            {
                cancellationToken.ThrowIfCancellationRequested();
                stage = s;
                progress?.Report(new BuildProgress(s));
            }

            string projectName = _suiteCoreManager.GetProjectName();
            string? savePath = _suiteCoreManager.GetSavePath();
            if (string.IsNullOrWhiteSpace(savePath))
                throw new Exception("A Project cannot be built before it is saved");
            string saveDir = Path.GetDirectoryName(savePath);
            string saveFileName = Path.GetFileNameWithoutExtension(savePath);
            string tempRoot = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            string buildDir = Path.Combine(saveDir, $"{saveFileName}-Build");
            string? zipPath = null;
            Report("Initializing");
            try
            {
                Report("Checking available disk space");
                EnsureEnoughDiskSpace(packages, fileEvents, tempRoot, buildDir);
                Report("Initializing");

                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, true);
                }
                Directory.CreateDirectory(tempRoot);
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, true);
                }
                Directory.CreateDirectory(tempRoot);

                // Create config file
                Report("Creating configuration file");
                suiteExecConfig.ToJson(Path.Combine(tempRoot, "SuiteConfig.scfg"));

                // Copy over suite executor
                Report("Copying SuiteExecutor");
                var suiteExecSourceDir = Path.Combine(AppContext.BaseDirectory, "SuiteExec");
                if (Directory.Exists(suiteExecSourceDir))
                {
                    NativeTools.CopyWithRoboCopy(suiteExecSourceDir, tempRoot, false, null, excludeFiles: new[] { _suiteSfxStubName, _suiteUserPopupName, _suiteProgressPopupName }, cancellationToken: cancellationToken);
                }
                else
                {
                    throw new Exception("Suite executor files not found. Expected at: " + suiteExecSourceDir);
                }

                // Brower Extension Files
                Report("Copying browser extension files");
                foreach (BrowserExt browEvent in extensionEvents)
                {
                    if (browEvent.Action == Enums.ExtAction.Install && !string.IsNullOrWhiteSpace(browEvent.ExtPath))
                    {
                        string fileDir = Path.Combine(tempRoot, "BrowserExt", browEvent.Id.ToString());
                        NativeTools.CopyWithRoboCopy(browEvent.ExtPath, fileDir, false, cancellationToken: cancellationToken);
                    }
                }

                // Cert files
                Report("Copying certificate files");
                foreach (Cert certEvent in certEvents)
                {
                    if (certEvent.Action == Enums.CertAction.Add && !string.IsNullOrWhiteSpace(certEvent.FilePath))
                    {
                        string fileDir = Path.Combine(tempRoot, "Certificate", certEvent.Id.ToString());
                        NativeTools.CopyWithRoboCopy(certEvent.FilePath, fileDir, false, cancellationToken: cancellationToken);
                    }
                }

                // Driver files (copy the whole folder the .inf sits in, since the .sys/.cat files are needed alongside it)
                Report("Copying driver files");
                foreach (Driver driverEvent in driverEvents)
                {
                    if (driverEvent.Action == Enums.DriverAction.Install && !string.IsNullOrWhiteSpace(driverEvent.InfPath))
                    {
                        string? driverSourceDir = Path.GetDirectoryName(driverEvent.InfPath);
                        if (string.IsNullOrWhiteSpace(driverSourceDir))
                        {
                            throw new InvalidOperationException($"Could not determine the folder containing the driver .inf file: {driverEvent.InfPath}");
                        }
                        string fileDir = Path.Combine(tempRoot, "Driver", driverEvent.Id.ToString());
                        NativeTools.CopyWithRoboCopy(driverSourceDir, fileDir, false, cancellationToken: cancellationToken);
                    }
                }

                // Font files (a single file, or every font file in a folder, flattened into the event's folder)
                Report("Copying font files");
                foreach (SystemFont fontEvent in fontEvents)
                {
                    if (fontEvent.Action == Enums.FontAction.Install && !string.IsNullOrWhiteSpace(fontEvent.FontPath))
                    {
                        string fileDir = Path.Combine(tempRoot, "Font", fontEvent.Id.ToString());
                        Directory.CreateDirectory(fileDir);
                        IEnumerable<string> fontFiles = Directory.Exists(fontEvent.FontPath)
                            ? Directory.EnumerateFiles(fontEvent.FontPath, "*", SearchOption.AllDirectories).Where(SystemFont.IsFontFile)
                            : new[] { fontEvent.FontPath };
                        foreach (string fontFile in fontFiles)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            File.Copy(fontFile, Path.Combine(fileDir, Path.GetFileName(fontFile)), true);
                        }
                    }
                }

                // Shortcut icon files
                Report("Copying shortcut icon files");
                foreach (Shortcut shortcutEvent in _suiteCoreManager.GetShortcutEvents())
                {
                    if (HasBundledShortcutIcon(shortcutEvent))
                    {
                        if (!File.Exists(shortcutEvent.IconPath))
                        {
                            throw new FileNotFoundException($"Icon file for shortcut '{shortcutEvent.Name}' not found at path '{shortcutEvent.IconPath}'");
                        }
                        string fileDir = Path.Combine(tempRoot, "Shortcut", shortcutEvent.Id.ToString());
                        Directory.CreateDirectory(fileDir);
                        File.Copy(shortcutEvent.IconPath!, Path.Combine(fileDir, Path.GetFileName(shortcutEvent.IconPath)!), true);
                    }
                }

                // Package files
                Report("Copying package files");
                long packageTotalBytes = GetPackagesTotalBytes(packages);
                long packageProcessedBytes = 0;
                void ReportPackageProgress(long bytesJustCopied)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    packageProcessedBytes += bytesJustCopied;
                    if (packageTotalBytes > 0)
                    {
                        progress?.Report(new BuildProgress(stage, (double)packageProcessedBytes / packageTotalBytes * 100.0));
                    }
                }
                void CopyPackageFileWithProgress(string sourceFilePath, string destDir)
                {
                    Directory.CreateDirectory(destDir);
                    string destFilePath = Path.Combine(destDir, Path.GetFileName(sourceFilePath));
                    CopyFileWithProgress(sourceFilePath, destFilePath, ReportPackageProgress, cancellationToken);
                }
                foreach (PackageBase pkgBase in packages)
                {
                    switch (pkgBase)
                    {
                        case MSIPkg msiPkg:
                            if (!string.IsNullOrWhiteSpace(msiPkg.MSIPath) && File.Exists(msiPkg.MSIPath))
                            {
                                string pkgDir = Path.Combine(tempRoot, "Package", msiPkg.Id.ToString());
                                CopyPackageFileWithProgress(msiPkg.MSIPath, pkgDir);
                                if (!string.IsNullOrWhiteSpace(msiPkg.TransformsPath) && File.Exists(msiPkg.TransformsPath))
                                    CopyPackageFileWithProgress(msiPkg.TransformsPath, pkgDir);
                                if (!string.IsNullOrWhiteSpace(msiPkg.PatchPath) && File.Exists(msiPkg.PatchPath))
                                    CopyPackageFileWithProgress(msiPkg.PatchPath, pkgDir);
                                if (msiPkg.IncludeAdjacentFiles)
                                {
                                    CopyFileSystemNodes(msiPkg.GetAdjacentNodes(), pkgDir, ReportPackageProgress, cancellationToken);
                                }
                            }
                            else
                            {
                                throw new FileNotFoundException($"MSI file for package '{pkgBase.Name}' not found at path '{msiPkg.MSIPath}'");
                            }
                            if (msiPkg.Rollback is MSIPkg msiRollbackPkg && !string.IsNullOrWhiteSpace(msiRollbackPkg.MSIPath))
                            {
                                if (!File.Exists(msiRollbackPkg.MSIPath))
                                    throw new FileNotFoundException($"Rollback MSI file for package '{pkgBase.Name}' not found at path '{msiRollbackPkg.MSIPath}'");
                                string rollbackDir = Path.Combine(tempRoot, "Package", msiPkg.Id.ToString(), "Rollback");
                                CopyPackageFileWithProgress(msiRollbackPkg.MSIPath, rollbackDir);
                                if (!string.IsNullOrWhiteSpace(msiRollbackPkg.TransformsPath) && File.Exists(msiRollbackPkg.TransformsPath))
                                    CopyPackageFileWithProgress(msiRollbackPkg.TransformsPath, rollbackDir);
                                if (!string.IsNullOrWhiteSpace(msiRollbackPkg.PatchPath) && File.Exists(msiRollbackPkg.PatchPath))
                                    CopyPackageFileWithProgress(msiRollbackPkg.PatchPath, rollbackDir);
                                if (msiRollbackPkg.IncludeAdjacentFiles)
                                    CopyFileSystemNodes(msiRollbackPkg.GetAdjacentNodes(), rollbackDir, ReportPackageProgress, cancellationToken);
                            }
                            break;
                        case MSIRemoval msiRem:
                            if (msiRem.RepairOldProductOnFailure && !string.IsNullOrWhiteSpace(msiRem.RepairMsiPath))
                            {
                                if (!File.Exists(msiRem.RepairMsiPath))
                                    throw new FileNotFoundException($"Repair MSI file for package '{msiRem.Name}' not found at path '{msiRem.RepairMsiPath}'");
                                string repairDir = Path.Combine(tempRoot, "Package", msiRem.Id.ToString(), "Repair");
                                CopyPackageFileWithProgress(msiRem.RepairMsiPath, repairDir);
                            }
                            break;
                        case OtherPkg other:
                            if (other.Files != null && other.Files.Count() > 0)
                            {
                                string pkgDir = Path.Combine(tempRoot, "Package", other.Id.ToString());
                                if (other.Files.FirstOrDefault()?.SubNodes != null && other.Files.FirstOrDefault()?.SubNodes?.Count > 0 )
                                    CopyFileSystemNodes(other.Files.FirstOrDefault().SubNodes, pkgDir, ReportPackageProgress, cancellationToken); // Go into first node, as its the root of the package files
                            }
                            break;
                        case OtherRemovalPkg otherRem:
                            if (otherRem.Files != null && otherRem.Files.Count() > 0)
                            {
                                string pkgDir = Path.Combine(tempRoot, "Package", otherRem.Id.ToString());
                                if (otherRem.Files.FirstOrDefault()?.SubNodes != null && otherRem.Files.FirstOrDefault()?.SubNodes?.Count > 0)
                                    CopyFileSystemNodes(otherRem.Files.FirstOrDefault()?.SubNodes, pkgDir, ReportPackageProgress, cancellationToken); // Go into first node, as its the root of the package files
                            }
                            break;
                        case MSIxPkg msix:
                            if (!string.IsNullOrWhiteSpace(msix.MSIxPath) && File.Exists(msix.MSIxPath))
                            {
                                string pkgDir = Path.Combine(tempRoot, "Package", msix.Id.ToString());
                                CopyPackageFileWithProgress(msix.MSIxPath, pkgDir);
                                foreach ((string source, string bundledPath) in msix.GetBundledDependents(isRollback: false))
                                    CopyPackageFileWithProgress(source, Path.GetDirectoryName(Path.Combine(pkgDir, bundledPath))!);
                            }
                            else
                            {
                                throw new FileNotFoundException($"MSIx file for package '{msix.Name}' not found at path '{msix.MSIxPath}'");
                            }
                            if (msix.Rollback is MSIxPkg msixRollbackPkg && !string.IsNullOrWhiteSpace(msixRollbackPkg.MSIxPath))
                            {
                                if (!File.Exists(msixRollbackPkg.MSIxPath))
                                    throw new FileNotFoundException($"Rollback MSIx file for package '{msix.Name}' not found at path '{msixRollbackPkg.MSIxPath}'");
                                string rollbackDir = Path.Combine(tempRoot, "Package", msix.Id.ToString(), "Rollback");
                                CopyPackageFileWithProgress(msixRollbackPkg.MSIxPath, rollbackDir);
                                foreach ((string source, string bundledPath) in msixRollbackPkg.GetBundledDependents(isRollback: true))
                                    CopyPackageFileWithProgress(source, Path.GetDirectoryName(Path.Combine(tempRoot, "Package", msix.Id.ToString(), bundledPath))!);
                            }
                            break;
                    }
                }

                // File event files
                Report("Copying file event files");
                List<(FileSysIO Event, string SourcePath)> fileDeploys = fileEvents
                    .Where(fe => fe.Action == Enums.FileSysIOAction.Deploy)
                    .Select(fe =>
                    {
                        string? sourcePath = GetVarPathAsString(fe.SourcePath);
                        if (string.IsNullOrWhiteSpace(sourcePath))
                            throw new FileNotFoundException($"File deploy event '{fe.Id}' has no source path set; cannot build the suite.");
                        return (Event: fe, SourcePath: sourcePath);
                    })
                    .ToList();
                long fileEventTotalBytes = fileDeploys.Sum(d => NativeTools.GetPathSizeOnDisk(d.SourcePath));
                long fileEventProcessedBytes = 0;
                void ReportFileEventProgress(long bytesJustCopied)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    fileEventProcessedBytes += bytesJustCopied;
                    if (fileEventTotalBytes > 0)
                    {
                        progress?.Report(new BuildProgress(stage, (double)fileEventProcessedBytes / fileEventTotalBytes * 100.0));
                    }
                }
                foreach (var deploy in fileDeploys)
                {
                    string fileDir = Path.Combine(tempRoot, "File", deploy.Event.Id.ToString());
                    if (File.Exists(deploy.SourcePath))
                    {
                        // A single file's progress is reported far more reliably by copying it ourselves
                        // than by polling robocopy's destination file size from the outside (see
                        // CopyPackageFileWithProgress above for why).
                        Directory.CreateDirectory(fileDir);
                        string destFilePath = Path.Combine(fileDir, Path.GetFileName(deploy.SourcePath));
                        CopyFileWithProgress(deploy.SourcePath, destFilePath, ReportFileEventProgress, cancellationToken);
                    }
                    else
                    {
                        long lastReportedBytes = 0;
                        NativeTools.CopyWithRoboCopy(deploy.SourcePath, fileDir, false, onBytesCopied: currentBytes =>
                        {
                            long delta = currentBytes - lastReportedBytes;
                            if (delta > 0)
                            {
                                lastReportedBytes = currentBytes;
                                ReportFileEventProgress(delta);
                            }
                        }, cancellationToken: cancellationToken);
                    }
                }

                // Executable event files
                Report("Copying executable event files");
                foreach (Executable exeEvent in executableEvents)
                {
                    if (exeEvent.TreeNodes != null && exeEvent.TreeNodes.Count > 0)
                    {
                        string exeDir = Path.Combine(tempRoot, "Executable", exeEvent.Id.ToString());
                        if (exeEvent.TreeNodes.FirstOrDefault()?.SubNodes != null && exeEvent.TreeNodes.FirstOrDefault()?.SubNodes?.Count > 0)
                            CopyFileSystemNodes(exeEvent.TreeNodes.FirstOrDefault()?.SubNodes, exeDir, cancellationToken: cancellationToken); // Go into first node, as its the root of the event
                    }
                }

                // PowerShell event files
                Report("Copying PowerShell event files");
                foreach (PowerShell psEvent in powerShellEvents)
                {
                    if (!string.IsNullOrWhiteSpace(psEvent.ScriptPath))
                    {
                        string exeDir = Path.Combine(tempRoot, "PowerShell", psEvent.Id.ToString());
                        NativeTools.CopyWithRoboCopy(psEvent.ScriptPath, exeDir, false, cancellationToken: cancellationToken);
                    }
                    if (psEvent.SupportingFiles != null && psEvent.SupportingFiles.Count > 0)
                    {
                        string supportDir = Path.Combine(tempRoot, "PowerShell", psEvent.Id.ToString(), "Support");
                        CopyFileSystemNodes(psEvent.SupportingFiles, supportDir, cancellationToken: cancellationToken);
                    }
                }

                // Registry event files
                Report("Copying registry event files");
                foreach (Registry regEvent in registryEvents)
                {
                    if (regEvent.RegFilePath != null && regEvent.RegFilePath.IsFile)
                    {
                        string exeDir = Path.Combine(tempRoot, "Registry", regEvent.Id.ToString());
                        NativeTools.CopyWithRoboCopy(regEvent.RegFilePath.LocalPath, exeDir, false, cancellationToken: cancellationToken);
                    }
                }

                // A blocked exe launch attempt shows a notice via SuiteUserPopup.exe too (see
                // ProcClosureExecEvent.BuildDebuggerValue), so the popup files must be built into the
                // suite for that case even when the full warning/progress popup isn't enabled.
                bool hasBlockingProcClosures = suiteExecConfig.ProcClosureEvents?
                    .Any(p => p.Action == SuiteCreatorAvalonia.Enums.ProcAction.StopAndBlock) ?? false;

                // Popup files
                if (popupSettings.ShowPopupWarning || popupSettings.ShowProgress || hasBlockingProcClosures)
                {
                    Report("Creating popup files");

                    var popDIR = Path.Combine(tempRoot, "Popup");
                    Directory.CreateDirectory(popDIR);

                    // Suite logo is shared by the warning popup and the progress popup
                    if (string.IsNullOrWhiteSpace(popupSettings.SuiteLogoBase64))
                    {
                        SaveAvaloniaAssetToFile(new Uri("avares://SuiteCreatorAvalonia/Assets/Images/SuiteLogo.png"), Path.Combine(popDIR, "SuiteLogo.png"));
                    }
                    else
                    {
                        ImageLoader.GetFromBase64(popupSettings.SuiteLogoBase64)?.Save(Path.Combine(popDIR, "SuiteLogo.png"));
                    }

                    // Company Logo is shared by the warning popup and the progress popup's fullscreen lockdown
                    // mode, so it needs writing whenever either might display it.
                    if (popupSettings.ShowPopupWarning || hasBlockingProcClosures || (popupSettings.ShowProgress && popupSettings.LockdownEnabled))
                    {
                        if (string.IsNullOrWhiteSpace(companyLogoBase64) || companyLogoBytes == null)
                        {
                            SaveAvaloniaAssetToFile(new Uri("avares://SuiteCreatorAvalonia/Assets/Images/SuiteCreatorLogoImage.png"), Path.Combine(popDIR, "CompanyLogo.png"));
                        }
                        else
                        {
                            // Write the pre-extracted logo bytes directly — no UI thread access needed
                            string logoDestPath = Path.Combine(popDIR, $"CompanyLogo{companyLogoExt}");
                            Directory.CreateDirectory(Path.GetDirectoryName(logoDestPath)!);
                            File.WriteAllBytes(logoDestPath, companyLogoBytes);
                        }
                    }

                    if (popupSettings.ShowPopupWarning || hasBlockingProcClosures)
                    {
                        Report("Creating warning popup files");

                        var popConfig = CreatePopConfig(popupSettings, suiteExecConfig);
                        var popJsonPath = Path.Combine(popDIR, "popconfig.json");
                        var popJson = JsonSerializer.Serialize(popConfig, new JsonSerializerOptions
                        {
                            WriteIndented = true,
                        });
                        File.WriteAllText(popJsonPath, popJson);
                        // Popup exec copy
                        var suiteUserPopPath = Path.Combine(AppContext.BaseDirectory, "SuiteExec", _suiteUserPopupName);
                        if (File.Exists(suiteUserPopPath))
                        {
                            File.Copy(suiteUserPopPath, Path.Combine(tempRoot, "Popup", "SuiteUserPopup.exe"), true);
                        }
                        else
                        {
                            throw new Exception("Suite user popup executable not found. Expected at: " + suiteUserPopPath);
                        }
                    }

                    if (popupSettings.ShowProgress)
                    {
                        Report("Creating progress popup files");

                        var suiteProgressPopPath = Path.Combine(AppContext.BaseDirectory, "SuiteExec", _suiteProgressPopupName);
                        if (File.Exists(suiteProgressPopPath))
                        {
                            File.Copy(suiteProgressPopPath, Path.Combine(tempRoot, "Popup", "SuiteProgressPopup.exe"), true);
                        }
                        else
                        {
                            throw new Exception("Suite progress popup executable not found. Expected at: " + suiteProgressPopPath);
                        }
                    }
                }

                // Move temp to final location and create bootstrapper
                if (Directory.EnumerateFiles(tempRoot, "*", SearchOption.AllDirectories).Any())
                {
                    Report("Compressing suite files");
                    string zipGuid = Guid.NewGuid().ToString();
                    zipPath = Path.Combine(Path.GetTempPath(), $"{zipGuid}.zip");
                    // Suites are mostly installers/packages that are already compressed, so deflating them costs a lot
                    // of build time for almost no size saving. Store the entries as-is.
                    CreateZipWithProgress(tempRoot, zipPath, CompressionLevel.NoCompression, stage, progress, cancellationToken);
                    if (Directory.Exists(buildDir))
                    {
                        Directory.Delete(buildDir, true);
                    }
                    Directory.CreateDirectory(buildDir);
                    var finalZipPath = Path.Combine(buildDir, "SuiteFiles.zip");
                    File.Move(zipPath, finalZipPath, true);
                    Report("Creating self-extracting bootstrapper");
                    var sfxPath = Path.Combine(buildDir, $"{projectName}.exe");
                    CreateSelfExtractingBootstrapper(finalZipPath, sfxPath, stage, progress, cancellationToken);
                    try { File.Delete(finalZipPath); }
                    catch (Exception zipEx)
                    {
                        AppLog.Warning($"Could not delete intermediate zip: {finalZipPath}, error: {zipEx.Message}", "SuiteBuilder");
                    }
                }
                else
                {
                    throw new Exception("No suite files were produced to build");
                }
                Report("Cleaning up temporary files");
                DeleteDIR(tempRoot);
                return Path.Combine(saveDir, buildDir);
            }
            catch (Exception ex)
            {
                try
                {
                    if (Directory.Exists(tempRoot))
                    {
                        DeleteDIR(tempRoot);
                    }
                }
                catch (Exception cleanupEx)
                {
                    AppLog.Warning($"Failed to clean up build temp folder: {tempRoot}, error: {cleanupEx.Message}", "SuiteBuilder");
                }
                try
                {
                    if (zipPath != null && File.Exists(zipPath))
                        File.Delete(zipPath);
                }
                catch (Exception cleanupEx)
                {
                    AppLog.Warning($"Failed to clean up temp zip: {zipPath}, error: {cleanupEx.Message}", "SuiteBuilder");
                }
                if (ex is OperationCanceledException)
                {
                    throw;
                }
                throw new Exception($"Build failed at stage: {stage}, error: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// Copies a single file in chunks, reporting bytes copied as it goes. Used instead of robocopy for
        /// single-file sources — polling an external process's destination file size for progress turned out to be
        /// unreliable (a file another process is mid-write to doesn't necessarily grow visibly on disk in the
        /// meantime), whereas doing the read/write ourselves gives progress we know is accurate.
        /// </summary>
        private static void CopyFileWithProgress(string sourceFilePath, string destFilePath, Action<long> onBytesCopied, CancellationToken cancellationToken)
        {
            const int bufferSize = 1024 * 1024; // 1MB chunks
            byte[] buffer = new byte[bufferSize];
            using (var sourceStream = new FileStream(sourceFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize))
            using (var destStream = new FileStream(destFilePath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize))
            {
                int bytesRead;
                while ((bytesRead = sourceStream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    destStream.Write(buffer, 0, bytesRead);
                    onBytesCopied(bytesRead);
                }
            }
            File.SetLastWriteTimeUtc(destFilePath, File.GetLastWriteTimeUtc(sourceFilePath));
        }

        // The build stages every file into a temp folder, zips that, then writes the exe (and possibly a data
        // file) to the build folder, so a big suite needs several times its own size free. Check up front and
        // fail with a clear message rather than part-way through with a generic IO error.
        private void EnsureEnoughDiskSpace(List<PackageBase> packages, List<FileSysIO> fileEvents, string tempRoot, string buildDir)
        {
            long suiteBytes = GetPackagesTotalBytes(packages);
            foreach (FileSysIO fe in fileEvents.Where(fe => fe.Action == Enums.FileSysIOAction.Deploy))
            {
                try
                {
                    string? source = GetVarPathAsString(fe.SourcePath);
                    if (!string.IsNullOrWhiteSpace(source))
                        suiteBytes += NativeTools.GetPathSizeOnDisk(source);
                }
                catch { /* an unreadable source is reported by the copy stage itself */ }
            }
            try
            {
                string execDir = Path.Combine(AppContext.BaseDirectory, "SuiteExec");
                if (Directory.Exists(execDir))
                    suiteBytes += NativeTools.GetPathSizeOnDisk(execDir);
            }
            catch { }

            if (suiteBytes <= 0)
                return;

            // Suite is staged in temp (S) and zipped (S, uncompressed). Then the zip is moved/copied into the
            // build folder and the exe is written there (S more). On a single drive the peak is all three;
            // across two drives, temp holds stage + zip and the build drive holds zip + exe.
            string? tempRootDrive = Path.GetPathRoot(Path.GetFullPath(tempRoot));
            string? buildRootDrive = Path.GetPathRoot(Path.GetFullPath(buildDir));
            bool sameDrive = string.Equals(tempRootDrive, buildRootDrive, StringComparison.OrdinalIgnoreCase);

            long margin = 256L * 1024 * 1024 + suiteBytes / 20;
            var needs = new List<(string Drive, long Needed, string What)>();
            if (sameDrive)
                needs.Add((tempRootDrive!, suiteBytes * 3 + margin, "temporary files, the compressed suite and the built exe"));
            else
            {
                needs.Add((tempRootDrive!, suiteBytes * 2 + margin, "temporary files and the compressed suite"));
                needs.Add((buildRootDrive!, suiteBytes * 2 + margin, "the compressed suite and the built exe"));
            }

            // The previous build folder is deleted before the new one is written, so its space is reusable.
            long existingBuildBytes = 0;
            try { if (Directory.Exists(buildDir)) existingBuildBytes = NativeTools.GetPathSizeOnDisk(buildDir); } catch { }

            foreach (var (drive, needed, what) in needs)
            {
                long available;
                try
                {
                    available = new DriveInfo(drive).AvailableFreeSpace;
                }
                catch
                {
                    continue; // e.g. a network path we can't query; don't block the build on it
                }
                if (string.Equals(drive, buildRootDrive, StringComparison.OrdinalIgnoreCase))
                    available += existingBuildBytes;

                if (available < needed)
                {
                    throw new IOException(
                        $"Not enough free disk space on {drive} to build this suite. It needs about {FormatBytes(needed)} for {what}, " +
                        $"but only {FormatBytes(available)} is available. Free up space or move the project and try again.");
                }
            }
        }

        private static string FormatBytes(long bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double v = bytes;
            int i = 0;
            while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
            return $"{v:0.#} {units[i]}";
        }

        private static void CreateZipWithProgress(string sourceDir, string destinationZipPath, CompressionLevel compressionLevel, string stage, IProgress<BuildProgress>? progress, CancellationToken cancellationToken = default)
        {
            List<string> files = Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories).ToList();
            long totalBytes = files.Sum(f => new FileInfo(f).Length);
            long processedBytes = 0;
            long lastReportedBytes = -1;
            // Report at most every ~256KB of progress — fine enough that a single huge file still shows visible
            // movement instead of looking frozen, without flooding the UI dispatcher for lots of small files.
            const long reportThresholdBytes = 262144;
            progress?.Report(new BuildProgress(stage, 0));
            using (var zipStream = new FileStream(destinationZipPath, FileMode.Create))
            using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
            {
                byte[] buffer = new byte[81920];
                foreach (string file in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string entryName = Path.GetRelativePath(sourceDir, file).Replace('\\', '/');
                    ZipArchiveEntry entry = archive.CreateEntry(entryName, compressionLevel);
                    entry.LastWriteTime = File.GetLastWriteTime(file);
                    using (var entryStream = entry.Open())
                    using (var sourceStream = File.OpenRead(file))
                    {
                        int bytesRead;
                        while ((bytesRead = sourceStream.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            entryStream.Write(buffer, 0, bytesRead);
                            processedBytes += bytesRead;
                            if (totalBytes > 0 && processedBytes - lastReportedBytes >= reportThresholdBytes)
                            {
                                lastReportedBytes = processedBytes;
                                progress?.Report(new BuildProgress(stage, (double)processedBytes / totalBytes * 100.0));
                            }
                        }
                    }
                }
            }
            progress?.Report(new BuildProgress(stage, 100));
        }

        private void DeleteDIR(string tempRoot)
        {
            const int maxRetries = 5;
            const int delayMs = 2000;
            int attempt = 0;
            bool deleted = false;
            Exception? lastException = null;

            while (attempt < maxRetries && !deleted)
            {
                try
                {
                    // Chaning attribute required for deletion via Directory.Delete of the temp folders
                    foreach (var file in Directory.GetFiles(tempRoot, "*", SearchOption.AllDirectories))
                        File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);

                    foreach (var subDir in Directory.GetDirectories(tempRoot, "*", SearchOption.AllDirectories))
                        File.SetAttributes(subDir, File.GetAttributes(subDir) & ~FileAttributes.ReadOnly);
                    Directory.Delete(tempRoot, true);
                    deleted = true;
                }
                catch (IOException ex)
                {
                    lastException = ex;
                    attempt++;
                    Thread.Sleep(delayMs);
                }
                catch (UnauthorizedAccessException ex)
                {
                    lastException = ex;
                    attempt++;
                    Thread.Sleep(delayMs);
                }
            }

            if (!deleted && lastException != null)
            {
                throw new Exception($"Failed to delete: {tempRoot}, after {maxRetries} attempts. Last error: {lastException.Message}", lastException);
            }
        }

        internal List<SuiteValidationError>? ValidateConfig()
        {
            // Validate the suite configuration
            List<SuiteValidationError> validationErrors = new();

            // Validate Packages
            foreach (PackageBase pkg in _suiteCoreManager.GetPackages())
            {
                string? valResult = pkg.Validate();
                if (!string.IsNullOrWhiteSpace(valResult))
                {
                    validationErrors.Add(new SuiteValidationError
                    {
                        Message = valResult,
                        ObjectForError = pkg
                    });
                }
            }

            // Validate RuleSets
            foreach (RuleSet ruleSet in _suiteCoreManager.GetRuleSets())
            {
                string? valResult = ruleSet.Validate();
                if (!string.IsNullOrWhiteSpace(valResult))
                {
                    validationErrors.Add(new SuiteValidationError
                    {
                        Message = valResult,
                        ObjectForError = ruleSet
                    });
                }
            }

            // Validate CertEvents
            foreach (Cert cert in _suiteCoreManager.GetCertEvents())
            {
                string? valResult = cert.Validate();
                if (!string.IsNullOrWhiteSpace(valResult))
                {
                    validationErrors.Add(new SuiteValidationError
                    {
                        Message = valResult,
                        ObjectForError = cert
                    });
                }
            }

            // Validate DriverEvents
            foreach (Driver driver in _suiteCoreManager.GetDriverEvents())
            {
                string? valResult = driver.Validate();
                if (!string.IsNullOrWhiteSpace(valResult))
                {
                    validationErrors.Add(new SuiteValidationError
                    {
                        Message = valResult,
                        ObjectForError = driver
                    });
                }
            }

            // Validate FontEvents
            foreach (SystemFont font in _suiteCoreManager.GetFontEvents())
            {
                string? valResult = font.Validate();
                if (!string.IsNullOrWhiteSpace(valResult))
                {
                    validationErrors.Add(new SuiteValidationError
                    {
                        Message = valResult,
                        ObjectForError = font
                    });
                }
            }

            // Validate ProcessClosureEvents
            foreach (ProcessClosure proc in _suiteCoreManager.GetProcessClosureEvents())
            {
                string? valResult = proc.Validate();
                if (!string.IsNullOrWhiteSpace(valResult))
                {
                    validationErrors.Add(new SuiteValidationError
                    {
                        Message = valResult,
                        ObjectForError = proc
                    });
                }
            }

            // Validate EnvironmentEvents
            foreach (Environment env in _suiteCoreManager.GetEnvironmentEvents())
            {
                string? valResult = env.Validate();
                if (!string.IsNullOrWhiteSpace(valResult))
                {
                    validationErrors.Add(new SuiteValidationError
                    {
                        Message = valResult,
                        ObjectForError = env
                    });
                }
            }

            // Validate ExecutableEvents
            foreach (Executable exe in _suiteCoreManager.GetExecutableEvents())
            {
                string? valResult = exe.Validate();
                if (!string.IsNullOrWhiteSpace(valResult))
                {
                    validationErrors.Add(new SuiteValidationError
                    {
                        Message = valResult,
                        ObjectForError = exe
                    });
                }
            }

            // Validate BrowserExtensions
            foreach (BrowserExt ext in _suiteCoreManager.GetExtensionEvents())
            {
                string? valResult = ext.Validate();
                if (!string.IsNullOrWhiteSpace(valResult))
                {
                    validationErrors.Add(new SuiteValidationError
                    {
                        Message = valResult,
                        ObjectForError = ext
                    });
                }
            }

            // Validate FileEvents
            foreach (FileSysIO file in _suiteCoreManager.GetFileEvents())
            {
                string? valResult = file.Validate();
                if (!string.IsNullOrWhiteSpace(valResult))
                {
                    validationErrors.Add(new SuiteValidationError
                    {
                        Message = valResult,
                        ObjectForError = file
                    });
                }
            }

            // Validate PowerShellEvents
            foreach (PowerShell ps in _suiteCoreManager.GetPowerShellEvents())
            {
                string? valResult = ps.Validate();
                if (!string.IsNullOrWhiteSpace(valResult))
                {
                    validationErrors.Add(new SuiteValidationError
                    {
                        Message = valResult,
                        ObjectForError = ps
                    });
                }

                string? linkValResult = ValidateLinkedPackage(ps, _suiteCoreManager);
                if (linkValResult != null)
                {
                    validationErrors.Add(new SuiteValidationError
                    {
                        Message = linkValResult,
                        ObjectForError = ps
                    });
                }
            }

            // Validate RegistryEvents
            foreach (Registry reg in _suiteCoreManager.GetRegistryEvents())
            {
                string? valResult = reg.Validate();
                if (!string.IsNullOrWhiteSpace(valResult))
                {
                    validationErrors.Add(new SuiteValidationError
                    {
                        Message = valResult,
                        ObjectForError = reg
                    });
                }
            }

            // Validate ServiceClosureEvents
            foreach (ServiceClosure svc in _suiteCoreManager.GetServiceClosureEvents())
            {
                string? valResult = svc.Validate();
                if (!string.IsNullOrWhiteSpace(valResult))
                {
                    validationErrors.Add(new SuiteValidationError
                    {
                        Message = valResult,
                        ObjectForError = svc
                    });
                }
            }

            // Validate ShortcutEvents
            foreach (Shortcut shortcut in _suiteCoreManager.GetShortcutEvents())
            {
                string? valResult = shortcut.Validate();
                if (!string.IsNullOrWhiteSpace(valResult))
                {
                    validationErrors.Add(new SuiteValidationError
                    {
                        Message = valResult,
                        ObjectForError = shortcut
                    });
                }
            }

            // Validate BuildSettings
            Build? buildSettings = _suiteCoreManager.GetBuildSettings();
            if (buildSettings != null)
            {
                // Validate required fields
                if (string.IsNullOrWhiteSpace(buildSettings.Name))
                {
                    validationErrors.Add(new SuiteValidationError
                    {
                        Message = "Build settings must have a name",
                        ObjectForError = buildSettings
                    });
                }

                if (string.IsNullOrWhiteSpace(buildSettings.Manufacturer))
                {
                    validationErrors.Add(new SuiteValidationError
                    {
                        Message = "Build settings must have a manufacturer",
                        ObjectForError = buildSettings
                    });
                }

                if (buildSettings.SuiteVersion == null)
                {
                    validationErrors.Add(new SuiteValidationError
                    {
                        Message = "Build settings must have a version",
                        ObjectForError = buildSettings
                    });
                }

                if (buildSettings.UpgradeCode == Guid.Empty)
                {
                    validationErrors.Add(new SuiteValidationError
                    {
                        Message = "Build settings must have a valid upgrade code",
                        ObjectForError = buildSettings
                    });
                }
            }
            else
            {
                validationErrors.Add(new SuiteValidationError
                {
                    Message = "Build settings are missing",
                    ObjectForError = new Build()
                });
            }
            // Validate Rollback-only schedules (DuringRollbackBeforeStage/AfterStage) have a rollback to run for -
            // those sequences only fire during a Rollback run (see Suite.Execution.cs IsScheduleApplicable), so
            // scheduling an event on them is a no-op unless some package actually has a Rollback configured.
            if (!_suiteCoreManager.GetPackages().Any(PackageHasRollbackConfigured))
            {
                foreach (EventCore evt in GetAllEventsForRollbackScheduleCheck())
                {
                    bool hasRollbackSchedule = evt.Schedules.Any(s =>
                        s.StageSequence == SuiteCreatorAvalonia.Enums.Sequence.DuringRollbackBeforeStage ||
                        s.StageSequence == SuiteCreatorAvalonia.Enums.Sequence.DuringRollbackAfterStage);

                    if (hasRollbackSchedule)
                    {
                        validationErrors.Add(new SuiteValidationError
                        {
                            Message = $"A {evt.GetType().Name} event is scheduled to run during Rollback, but no package in the suite has a Rollback configured.",
                            ObjectForError = evt
                        });
                    }
                }
            }

            if (validationErrors.Count > 0)
            {
                _validationReport = validationErrors;
                return validationErrors;
            }
            else
            {
                _validationReport = null;
                return null;
            }
        }

        private static string? GetBundledFileName(string? path) => string.IsNullOrWhiteSpace(path) ? null : Path.GetFileName(path);

        internal static string? ValidateLinkedPackage(PowerShell ps, SuiteCoreManager suiteCoreManager)
        {
            if (ps.LinkedPackageId is not Guid packageId) return null;
            if (suiteCoreManager.GetPackages().FirstOrDefault(p => p.Id == packageId) is MSIPkg { IncludeAdjacentFiles: false } msi)
                return $"PowerShell script '{ps.ScriptName}' is linked to MSI package '{msi.Name}', which no longer has 'Include adjacent files' turned on.";
            LinkablePackage? package = suiteCoreManager.GetLinkablePackages().FirstOrDefault(p => p.Id == packageId);
            if (package == null)
                return $"PowerShell script '{ps.ScriptName}' is linked to a package that is no longer in the suite.";
            if (package.Files.Count == 0)
                return $"PowerShell script '{ps.ScriptName}' is linked to package '{package.Name}', which has no files.";
            return null;
        }

        // Whether a Rollback run puts back an earlier version of this package (see Suite.Execution.Package.cs ExecutePackageRollback).
        internal static bool PackageHasRollbackConfigured(PackageBase pkg)
        {
            return pkg switch
            {
                MSIPkg msi => msi.Rollback != null,
                MSIxPkg msix => !string.IsNullOrWhiteSpace(msix.Rollback?.MSIxFile),
                OtherPkg other => other.RollbackInstallType == OtherInstallType.PowerShell
                    ? !string.IsNullOrWhiteSpace(other.RollbackPowerShellScriptPath)
                    : other.RollbackCommand != null && other.RollbackCommand.Any(c => !string.IsNullOrWhiteSpace(c?.GetValue())),
                _ => false
            };
        }

        private List<EventCore> GetAllEventsForRollbackScheduleCheck()
        {
            List<EventCore> allEvents = new();
            allEvents.AddRange(_suiteCoreManager.GetCertEvents());
            allEvents.AddRange(_suiteCoreManager.GetDriverEvents());
            allEvents.AddRange(_suiteCoreManager.GetFontEvents());
            allEvents.AddRange(_suiteCoreManager.GetProcessClosureEvents());
            allEvents.AddRange(_suiteCoreManager.GetEnvironmentEvents());
            allEvents.AddRange(_suiteCoreManager.GetExecutableEvents());
            allEvents.AddRange(_suiteCoreManager.GetExtensionEvents());
            allEvents.AddRange(_suiteCoreManager.GetFileEvents());
            allEvents.AddRange(_suiteCoreManager.GetPowerShellEvents());
            allEvents.AddRange(_suiteCoreManager.GetRegistryEvents());
            allEvents.AddRange(_suiteCoreManager.GetServiceClosureEvents());
            allEvents.AddRange(_suiteCoreManager.GetShortcutEvents());
            return allEvents;
        }

        private static bool HasBundledShortcutIcon(Shortcut shortcut)
        {
            return shortcut.ShortAction == Enums.ShortcutAction.Create
                && shortcut.IsManualIcon
                && shortcut.IsPathIcon
                && !string.IsNullOrWhiteSpace(shortcut.IconPath)
                && Path.IsPathRooted(shortcut.IconPath);
        }

        private static long GetPackagesTotalBytes(List<PackageBase> packages)
        {
            long total = 0;
            foreach (PackageBase pkgBase in packages)
            {
                switch (pkgBase)
                {
                    case MSIPkg msiPkg when !string.IsNullOrWhiteSpace(msiPkg.MSIPath) && File.Exists(msiPkg.MSIPath):
                        total += new FileInfo(msiPkg.MSIPath).Length;
                        if (!string.IsNullOrWhiteSpace(msiPkg.TransformsPath) && File.Exists(msiPkg.TransformsPath))
                            total += new FileInfo(msiPkg.TransformsPath).Length;
                        if (!string.IsNullOrWhiteSpace(msiPkg.PatchPath) && File.Exists(msiPkg.PatchPath))
                            total += new FileInfo(msiPkg.PatchPath).Length;
                        if (msiPkg.Rollback is MSIPkg msiRollbackPkg)
                        {
                            if (!string.IsNullOrWhiteSpace(msiRollbackPkg.MSIPath) && File.Exists(msiRollbackPkg.MSIPath))
                                total += new FileInfo(msiRollbackPkg.MSIPath).Length;
                            if (!string.IsNullOrWhiteSpace(msiRollbackPkg.TransformsPath) && File.Exists(msiRollbackPkg.TransformsPath))
                                total += new FileInfo(msiRollbackPkg.TransformsPath).Length;
                            if (!string.IsNullOrWhiteSpace(msiRollbackPkg.PatchPath) && File.Exists(msiRollbackPkg.PatchPath))
                                total += new FileInfo(msiRollbackPkg.PatchPath).Length;
                            if (msiRollbackPkg.IncludeAdjacentFiles)
                                total += GetFileSystemNodesTotalBytes(msiRollbackPkg.GetAdjacentNodes());
                        }
                        if (msiPkg.IncludeAdjacentFiles)
                        {
                            total += GetFileSystemNodesTotalBytes(msiPkg.GetAdjacentNodes());
                        }
                        break;
                    case MSIRemoval msiRem when msiRem.RepairOldProductOnFailure && !string.IsNullOrWhiteSpace(msiRem.RepairMsiPath) && File.Exists(msiRem.RepairMsiPath):
                        total += new FileInfo(msiRem.RepairMsiPath).Length;
                        break;
                    case OtherPkg other:
                        total += GetFileSystemNodesTotalBytes(other.Files?.FirstOrDefault()?.SubNodes);
                        break;
                    case OtherRemovalPkg otherRem:
                        total += GetFileSystemNodesTotalBytes(otherRem.Files?.FirstOrDefault()?.SubNodes);
                        break;
                    case MSIxPkg msix when !string.IsNullOrWhiteSpace(msix.MSIxPath) && File.Exists(msix.MSIxPath):
                        total += new FileInfo(msix.MSIxPath).Length;
                        total += msix.GetBundledDependents(isRollback: false)
                            .Concat((msix.Rollback as MSIxPkg)?.GetBundledDependents(isRollback: true) ?? [])
                            .Where(d => File.Exists(d.Source))
                            .Sum(d => new FileInfo(d.Source).Length);
                        if (msix.Rollback is MSIxPkg msixRollbackPkg && !string.IsNullOrWhiteSpace(msixRollbackPkg.MSIxPath) && File.Exists(msixRollbackPkg.MSIxPath))
                            total += new FileInfo(msixRollbackPkg.MSIxPath).Length;
                        break;
                }
            }
            return total;
        }

        private static long GetFileSystemNodesTotalBytes(IEnumerable<FileSystemNode>? nodes)
        {
            if (nodes == null) return 0;
            long total = 0;
            foreach (var node in nodes)
            {
                total += GetFileSystemNodeTotalBytesRecursive(node);
            }
            return total;
        }

        private static long GetFileSystemNodeTotalBytesRecursive(FileSystemNode node)
        {
            if (string.IsNullOrWhiteSpace(node.FullPath)) return 0;
            if (node.IsFile)
            {
                return File.Exists(node.FullPath) ? new FileInfo(node.FullPath).Length : 0;
            }
            long total = 0;
            if (node.SubNodes != null)
            {
                foreach (var sub in node.SubNodes)
                {
                    total += GetFileSystemNodeTotalBytesRecursive(sub);
                }
            }
            return total;
        }

        internal static void CopyFileSystemNodes(IEnumerable<FileSystemNode> nodes, string destinationRoot, Action<long>? onFileCopied = null, CancellationToken cancellationToken = default)
        {
            if (nodes == null) return;
            foreach (var node in nodes)
            {
                CopyFileSystemNodeRecursive(node, destinationRoot, onFileCopied, cancellationToken);
            }
        }

        private static void CopyFileSystemNodeRecursive(FileSystemNode node, string destinationDir, Action<long>? onFileCopied = null, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(node.FullPath)) return;
            string targetPath = Path.Combine(destinationDir, Path.GetFileName(node.FullPath));
            if (node.IsFile)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                // Chunked copy so a single large file reports progress as it goes, instead of only after the
                // whole file finishes (see CopyFileWithProgress for why this beats a plain File.Copy here).
                CopyFileWithProgress(node.FullPath, targetPath, bytes => onFileCopied?.Invoke(bytes), cancellationToken);
            }
            else
            {
                Directory.CreateDirectory(targetPath);
                if (node.SubNodes != null)
                {
                    foreach (var sub in node.SubNodes)
                    {
                        CopyFileSystemNodeRecursive(sub, targetPath, onFileCopied, cancellationToken);
                    }
                }
            }
        }

        // Removal.RemoveCommands can hold FileVar entries picked via the file browser (an absolute-path,
        // UI-only VariableText backed by FileSystemNode). SuiteExecutor never references the Avalonia
        // project FileVar lives in, so it must be rebased onto a RelativeFileVar before it reaches the
        // exec config - same conversion already applied to InstallCommand/RollbackCommand above.
        private static OtherRemovalObject? ResolveRemovalFileVars(OtherRemovalObject? removal, IEnumerable<FileSystemNode>? packageFiles)
        {
            OtherRemovalObject? cloned = removal?.Clone();
            if (cloned is OtherCMDRemoval cmdRemoval && cmdRemoval.RemoveCommands != null)
            {
                cmdRemoval.RemoveCommands = cmdRemoval.RemoveCommands
                    .Select(cmdList => cmdList
                        .Select(cmd => cmd is FileVar fv ? (VariableText)new RelativeFileVar(FileNodePath.GetBundledPath(fv.Node.FullPath, packageFiles)) : cmd)
                        .ToList())
                    .ToList();
            }
            return cloned;
        }

        private PopConfigDto CreatePopConfig(Popup popupSettings, SuiteExecConfig suiteExecCfg)
        {
            var config = new PopConfigDto
            {
                LogFilePath = Path.Combine(string.IsNullOrWhiteSpace(suiteExecCfg.BuildSettings.LogDir) ? _appSettingsControl.GetLogLocation() : suiteExecCfg.BuildSettings.LogDir, $"{suiteExecCfg.BuildSettings.Manufacturer}_{suiteExecCfg.BuildSettings.Name}_{suiteExecCfg.BuildSettings.SuiteVersion}_{suiteExecCfg.BuildSettings.Revision}_Suite.log"),
                CompanyLogoBackground = suiteExecCfg.CompanyLogoBackgroundColor.ToString(),
                MainText = "The following apps will be closed before the upgrade. Please save any work required before you continue.",
                IsClosuresAppsVisible = popupSettings.LinkToProcClosures,
                ClosureApps = popupSettings.LinkToProcClosures
                    ? suiteExecCfg.ProcClosureEvents.SelectMany(p => p.GetNames().DefaultIfEmpty(p.Id.ToString())).ToList()
                    : new List<string>(),
                Timer = popupSettings.Timer,
                MaxDelayDays = popupSettings.DelayDays,
                Action = popupSettings.InstAction,
                TimerExpireAction = popupSettings.TimerExpireAction,
                Manufacturer = suiteExecCfg.BuildSettings.Manufacturer,
                ProductName = suiteExecCfg.BuildSettings.Name,
                ProductVersion = suiteExecCfg.BuildSettings.SuiteVersion?.ToString(),
                ActionIconKind = popupSettings.DeployIconKind
            };

            return config;
        }

        private static void SaveAvaloniaAssetToFile(Uri assetUri, string destinationPath)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);

            var assets = AssetLoader.Open(assetUri);
            using var output = File.Create(destinationPath);
            assets.CopyTo(output);
        }

        // Throws on any failure so the build reports it rather than finishing with no exe. A partially written
        // exe is removed so it can't be mistaken for a good one.
        private static void CreateSelfExtractingBootstrapper(string suiteZipPath, string outputExePath, string stage, IProgress<BuildProgress>? progress, CancellationToken cancellationToken)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                throw new PlatformNotSupportedException("The suite exe can only be built on Windows.");
            if (!File.Exists(suiteZipPath))
                throw new FileNotFoundException($"The compressed suite files were not found at: {suiteZipPath}");

            // Prebuilt stub must be shipped with the SuiteCreatorAvalonia app.
            // Expected location: {AppContext.BaseDirectory}\SuiteExec\SuiteSfxStub.exe
            var stubExe = Path.Combine(AppContext.BaseDirectory, "SuiteExec", _suiteSfxStubFileName);
            if (!File.Exists(stubExe))
                throw new FileNotFoundException($"{_suiteSfxStubFileName} not found. Expected at: {stubExe}");

            try
            {
                long expectedLength;
                string? sidecarPath = null;
                long stubLength = new FileInfo(stubExe).Length;
                long zipLength = new FileInfo(suiteZipPath).Length;
                if (stubLength + zipLength + SfxTrailerSize <= MaxEmbeddedExeBytes)
                {
                    expectedLength = CreateSfxFromStubAndZip(stubExe, suiteZipPath, outputExePath, stage, progress, cancellationToken);
                }
                else
                {
                    // Windows refuses to run an exe over ~4GB ("This app can't run on your PC"), so the payload
                    // goes in a data file next to the exe instead of being appended to it.
                    sidecarPath = outputExePath + SidecarExtension;
                    expectedLength = CreateSidecarSfx(stubExe, suiteZipPath, outputExePath, sidecarPath);
                }

                // Antivirus can quarantine or truncate a freshly written exe, so confirm what's on disk is complete.
                var written = new FileInfo(outputExePath);
                if (!written.Exists)
                    throw new IOException($"The suite exe was removed after it was created (possibly by antivirus software): {outputExePath}");
                if (written.Length != expectedLength)
                    throw new IOException($"The suite exe is incomplete ({written.Length} of {expectedLength} bytes): {outputExePath}");
                if (sidecarPath != null)
                {
                    var data = new FileInfo(sidecarPath);
                    if (!data.Exists || data.Length != zipLength)
                        throw new IOException($"The suite data file is missing or incomplete: {sidecarPath}");
                }
            }
            catch
            {
                try { File.Delete(outputExePath); } catch { }
                try { File.Delete(outputExePath + SidecarExtension); } catch { }
                throw;
            }
        }

        // Windows can't run an exe larger than ~4GB (2^32 bytes). Stay safely under that for the embedded form.
        private const long MaxEmbeddedExeBytes = 3_500_000_000L;
        private const long SfxTrailerSize = sizeof(long) + sizeof(int);
        private const string SidecarExtension = ".suitedata";

        // Sidecar payload format. The exe is [stub][utf8 dataFileName][int32 nameByteCount][int64 zipLength][int32 magic 'SUF3']
        // and the zip lives, whole, in dataFileName beside it (the zip is moved there, not copied).
        // Returns the expected total length of the finished exe.
        private static long CreateSidecarSfx(string stubExePath, string suiteZipPath, string outputExePath, string sidecarPath)
        {
            const int magic = unchecked((int)0x53554633); // 'SUF3'

            Directory.CreateDirectory(Path.GetDirectoryName(outputExePath)!);
            long zipLength = new FileInfo(suiteZipPath).Length;
            byte[] nameBytes = System.Text.Encoding.UTF8.GetBytes(Path.GetFileName(sidecarPath));

            long stubLength;
            using (var outFs = new FileStream(outputExePath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                using (var stubFs = new FileStream(stubExePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    stubLength = stubFs.Length;
                    stubFs.CopyTo(outFs);
                }
                using (var bw = new BinaryWriter(outFs, System.Text.Encoding.UTF8, leaveOpen: true))
                {
                    bw.Write(nameBytes);
                    bw.Write(nameBytes.Length);
                    bw.Write(zipLength);
                    bw.Write(magic);
                }
                outFs.Flush(true);
            }

            File.Move(suiteZipPath, sidecarPath, true);
            return stubLength + nameBytes.Length + sizeof(int) + sizeof(long) + sizeof(int);
        }

        // Payload format (appended to the end of the exe):
        // [zipBytes...][int64 zipLength][int32 magic 'SUF2']
        // The zip is streamed in, so the suite size isn't limited by memory or by a 32-bit length.
        // Returns the expected total length of the finished exe.
        private static long CreateSfxFromStubAndZip(string stubExePath, string suiteZipPath, string outputExePath, string stage, IProgress<BuildProgress>? progress, CancellationToken cancellationToken)
        {
            const int magic = unchecked((int)0x53554632); // 'SUF2'

            Directory.CreateDirectory(Path.GetDirectoryName(outputExePath)!);
            long zipLength;
            long stubLength;
            using (var outFs = new FileStream(outputExePath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                using (var stubFs = new FileStream(stubExePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    stubLength = stubFs.Length;
                    stubFs.CopyTo(outFs);
                }

                using (var zipFs = new FileStream(suiteZipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024))
                {
                    zipLength = zipFs.Length;
                    // Copy ourselves (rather than CopyTo) so a multi-GB suite shows progress and can be cancelled.
                    byte[] buffer = new byte[1024 * 1024];
                    long copied = 0;
                    long lastReported = 0;
                    const long reportEveryBytes = 8L * 1024 * 1024;
                    progress?.Report(new BuildProgress(stage, 0));
                    int read;
                    while ((read = zipFs.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        outFs.Write(buffer, 0, read);
                        copied += read;
                        if (zipLength > 0 && copied - lastReported >= reportEveryBytes)
                        {
                            lastReported = copied;
                            progress?.Report(new BuildProgress(stage, (double)copied / zipLength * 100.0));
                        }
                    }
                    progress?.Report(new BuildProgress(stage, 100));
                }

                using (var bw = new BinaryWriter(outFs, System.Text.Encoding.UTF8, leaveOpen: true))
                {
                    bw.Write(zipLength);
                    bw.Write(magic);
                }
                outFs.Flush(true);
            }
            return stubLength + zipLength + sizeof(long) + sizeof(int);
        }

        // This should match with the PopConfig class from the SuiteUserPopup project, as it will be deserialized by the popup executable.
        // These are separated out so that we dont need to add project references, as the SuiteUserPopup project needs to be as small as possible.
        // Might create a separate project for shared models if we find more models that need to be shared between the two projects.
        private sealed class PopConfigDto
        {
            public string? LogFilePath { get; set; }
            public string? CompanyLogoBackground { get; set; }
            public string? Manufacturer { get; set; }
            public string? ProductName { get; set; }
            public string? ProductVersion { get; set; }
            public string? MainText { get; set; }
            public bool? IsClosuresAppsVisible { get; set; }
            public List<string> ClosureApps { get; set; } = new List<string>();
            public int? Timer { get; set; }
            public int? MaxDelayDays { get; set; }
            public string? Action { get; set; }
            public MaterialIconKind? ActionIconKind { get; set; }
            public PopupAction? TimerExpireAction { get; set; }
        }
    }
}
