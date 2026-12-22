using Logger;
using SuiteTools;

namespace SuiteOperations.Package
{
    public class MSIxExec : SuiteCreatorAvalonia.Models.Package.MSIx
    {
        private Log _log;
        public string? PackageFamilyName { get; set; }
        public string? PackageFullName { get; set; }

        public MSIxExec(Log log)
        {
            _log = log;
        }

        public MSIxExec() { }

        public void SetLog(Log log)
        {
            _log = log;
        }

        public void ExecuteInstall()
        {
            Validate();
            _log.WriteLog($"Running MSIx package install for: {MSIxFile}");
            _log.WriteLog($"Install options: ForceAppShutdown - {IsForceCloseFamily}, ForceUpdateFromAnyVersion - {IsForceThisVersion}, DeferRegistrationWhenPackagesAreInUse - {IsDeferInUse}");
            SuiteTools.MSIxInstallOptions? options = null;
            if (IsForceCloseFamily || IsForceThisVersion || IsDeferInUse)
            {
                options = new SuiteTools.MSIxInstallOptions
                {
                    ForceAppShutdown = IsForceCloseFamily,
                    ForceUpdateFromAnyVersion = IsForceThisVersion,
                    DeferRegistrationWhenPackagesAreInUse = IsDeferInUse
                };
            }
            MSIxTools.InstallMSIxPackageAsync(
                MSIxFile,
                options,
                HasDependents && Dependents != null && Dependents.Count > 0 ? Dependents : null
            ).GetAwaiter().GetResult();
            _log.WriteLog($"Install complete");
        }

        public void ExecuteRollback()
        {
            if (Rollback == null)
            {
                _log.WriteLog($"No rollback version configured, uninstall only.");
                ExecuteUninstall();
                return;
            }
            _log.WriteLog($"Running MSIx rollback install for: {Rollback.MSIxFile}");
            MSIxExec rollbackExec = new(_log)
            {
                MSIxFile = Rollback.MSIxFile,
                IsForceCloseFamily = Rollback.IsForceCloseFamily,
                HasDependents = Rollback.HasDependents,
                Dependents = Rollback.Dependents,
                PackageFamilyName = (Rollback as MSIxExec)?.PackageFamilyName ?? PackageFamilyName,
                PackageFullName = (Rollback as MSIxExec)?.PackageFullName ?? PackageFullName
            };
            // Check the old version is there before removing the new one. Removing it also removes users' app data: a
            // packager who wants to keep that can back it up and restore it with the suite's events.
            rollbackExec.Validate();
            ExecuteUninstall();
            rollbackExec.ExecuteInstall();
            _log.WriteLog($"Rollback complete");
        }

        public void ExecuteUninstall()
        {
            _log.WriteLog($"Running MSIx package uninstall for: {PackageFamilyName}");
            MSIxTools.UninstallMSIxPackageAsync(PackageFamilyName, false).GetAwaiter().GetResult();
            _log.WriteLog($"Uninstall complete");
        }

        public new void Validate()
        {
            if (string.IsNullOrEmpty(MSIxFile))
            {
                throw new ArgumentNullException("MSIxFile must be set before executing.", nameof(MSIxFile));
            }
            if (!File.Exists(MSIxFile))
            {
                throw new FileNotFoundException("The specified MSIx file does not exist.", MSIxFile);
            }
        }

        /// <summary>Whether this package needs installing: an older version counts as not installed, so it gets upgraded.</summary>
        public PackageExecDetectionResult IsDetected() =>
            Detect(IsForceThisVersion ? MSIxVersionMatch.Exact : MSIxVersionMatch.SameOrNewer);

        /// <summary>Whether anyone on the device has something to remove: any version, unless this package forces its own.</summary>
        public PackageExecDetectionResult IsDetectedForRemoval()
        {
            MSIxVersionMatch match = IsForceThisVersion ? MSIxVersionMatch.Exact : MSIxVersionMatch.Any;
            return new PackageExecDetectionResult
            {
                Result = !string.IsNullOrWhiteSpace(PackageFullName) && MSIxTools.IsMSIxOnDevice(PackageFullName, match),
                Summary = $"Checking if anyone on the device has package: {PackageFullName}, matching version: {match}",
            };
        }

        /// <summary>Whether this package, installed as a rollback, really replaced the version being rolled back.</summary>
        public PackageExecDetectionResult IsRollbackDetected() => Detect(MSIxVersionMatch.Exact);

        /// <summary>With "defer if in use" on, an install can finish with users still on the old version until they close the app.</summary>
        public bool IsWaitingForAppToClose() =>
            IsDeferInUse && !IsForceThisVersion && !string.IsNullOrWhiteSpace(PackageFullName)
            && MSIxTools.IsMSIxOnDevice(PackageFullName, MSIxVersionMatch.SameOrNewer);

        private PackageExecDetectionResult Detect(MSIxVersionMatch match) => new()
        {
            Result = MSIxTools.IsMSIxInstalled(PackageFullName, match),
            Summary = $"Checking for package: {PackageFullName}, matching version: {match}",
        };
    }
}
