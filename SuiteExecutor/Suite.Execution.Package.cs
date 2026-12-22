using SuiteCreatorAvalonia.Models.Common;
using SuiteCreatorAvalonia.Models.Package;
using SuiteCreatorAvalonia.Models.Rules;
using SuiteOperations.Package;
using System.Runtime.InteropServices;
using Log = Logger.Log;

namespace SuiteExecutor
{
    internal partial class Suite
    {
        private PackageBase? ResolvePackage(Stage stage)
        {
            return _suiteConfig.Packages.FirstOrDefault(p => p.Id == stage.Id);
        }

        private bool IsPackageRequirementMet(PackageBase package)
        {
            if (package.RequirementRuleSetId == null)
            {
                return true;
            }

            RuleSet? ruleSet = _suiteConfig.RuleSets?.FirstOrDefault(rs => rs.Id == package.RequirementRuleSetId);
            if (ruleSet == null)
            {
                _log.WriteLog($"Requirement RuleSet not found for package: {package.Name}, proceeding anyway", "Execution", Log.Severity.Warning);
                return true;
            }

            RuleResult ruleResult = ruleSet.ParseRuleSet();
            _log.WriteLog($"Requirement check for {package.Name}: {ruleResult.IsMet} - {ruleResult.Summary}", "Execution", Log.Severity.Info);
            return ruleResult.IsMet;
        }

        private bool ShouldPackageExecute(PackageBase package)
        {
            if (!IsPackageRequirementMet(package))
            {
                _log.WriteLog($"Package requirement not met for: {package.Name}, skipping stage, and associated events", "Execution", Log.Severity.Info);
                return false;
            }

            bool isDetected = IsPackageDetected(package);
            bool isRemovalType = package is MSIRemovalExec or MSIxRemovalExec or OtherRemovalExec;

            if (_action == SuiteAction.Deployment)
            {
                if (isRemovalType)
                {
                    // Removal packages run during deployment if their target is still present
                    if (!isDetected)
                    {
                        _log.WriteLog($"Removal target for {package.Name} is not detected, skipping stage, and associated events", "Execution", Log.Severity.Info);
                        return false;
                    }
                }
                else
                {
                    // Install packages run during deployment only if not already detected
                    if (isDetected)
                    {
                        _log.WriteLog($"Package {package.Name} is already detected during {_action}, skipping stage, and associated events", "Execution", Log.Severity.Info);
                        return false;
                    }
                }
            }
            else if (_action == SuiteAction.Removal || _action == SuiteAction.Rollback)
            {
                if (isRemovalType)
                {
                    // Removal packages have no reverse action during removal/rollback
                    _log.WriteLog($"Removal package {package.Name} has no reverse action during {_action}, skipping stage, and associated events", "Execution", Log.Severity.Info);
                    return false;
                }
                else
                {
                    // Install packages run during removal/rollback only if currently detected
                    if (!isDetected)
                    {
                        _log.WriteLog($"Package {package.Name} is not detected during {_action}, skipping stage, and associated events", "Execution", Log.Severity.Info);
                        return false;
                    }
                    bool removeOnSuiteRemoval = package switch
                    {
                        MSIExec msi => msi.RemoveOnSuiteRemoval,
                        MSIxExec msix => msix.RemoveOnSuiteRemoval,
                        OtherExec other => other.RemoveOnSuiteRemoval,
                        _ => true
                    };
                    if (_action == SuiteAction.Removal && !removeOnSuiteRemoval)
                    {
                        _log.WriteLog($"Package {package.Name} has Remove Product on Suite Removal disabled, skipping stage, and associated events", "Execution", Log.Severity.Info);
                        return false;
                    }
                }
            }

            return true;
        }

        private void ExecutePackage(PackageBase package, double stageStartPercent, double stageEndPercent, string? statusText)
        {
            try
            {
                switch (_action)
                {
                    case SuiteAction.Deployment:
                        ExecutePackageDeploy(package, stageStartPercent, stageEndPercent, statusText);
                        break;
                    case SuiteAction.Removal:
                        ExecutePackageRemove(package, stageStartPercent, stageEndPercent, statusText);
                        break;
                    case SuiteAction.Rollback:
                        ExecutePackageRollback(package, stageStartPercent, stageEndPercent, statusText);
                        break;
                }

                VerifyPackageExecution(package);
            }
            catch (COMException ex)
            {
                _lastFailedPackage = package;
                string detail = ex.Data.Contains("ErrorText")
                    ? ex.Data["ErrorText"]?.ToString() ?? ex.Message
                    : ex.Message;
                if (string.IsNullOrWhiteSpace(detail))
                {
                    detail = $"HRESULT 0x{ex.HResult:X8}";
                }
                string actionVerb = _action switch
                {
                    SuiteAction.Deployment => "deployment",
                    SuiteAction.Removal => "removal",
                    SuiteAction.Rollback => "rollback",
                    _ => "execution"
                };
                throw new InvalidOperationException($"{package.Name} {actionVerb} failed: {detail}", ex);
            }
            catch (Exception ex)
            {
                _lastFailedPackage = package;
                string errorDetail = ex.InnerException != null ? $"{ex.Message} --> {ex.InnerException.Message}" : ex.Message;
                _log.WriteLog($"Package execution failed for {package.Name}: {errorDetail}", "Execution", Log.Severity.Error);
                throw;
            }
        }

        // Best-effort cleanup before a Deployment retry: an install that failed partway through can leave the
        // package in a state where a straight re-run just fails again, so uninstall it first. Removal-type
        // packages (MSIRemovalExec/MSIxRemovalExec/OtherRemovalExec) have no symmetric "undo" action and are
        // skipped. Any failure here is swallowed — the retry should proceed regardless.
        private void TryUninstallFailedPackage(PackageBase package)
        {
            // Windows undoes a failed MSIX install itself, so a retry is safe as it is. Uninstalling would also take
            // away the version being upgraded, along with every user's app data.
            if (package is MSIxExec) return;

            try
            {
                _log.WriteLog($"Attempting to uninstall {package.Name} before retrying deployment, since it failed", "Execution", Log.Severity.Info);
                switch (package)
                {
                    case MSIExec msi:
                        msi.ExecuteUninstall();
                        break;
                    case OtherExec other:
                        other.ExecuteUninstall();
                        break;
                    default:
                        _log.WriteLog($"No uninstall action available for package type {package.GetType().Name} ({package.Name}), skipping pre-retry uninstall", "Execution", Log.Severity.Info);
                        return;
                }
                _log.WriteLog($"Pre-retry uninstall of {package.Name} completed", "Execution", Log.Severity.Info);
            }
            catch (Exception ex)
            {
                _log.WriteLog($"Pre-retry uninstall of {package.Name} failed, continuing with retry anyway: {ex.Message}", "Execution", Log.Severity.Warning);
            }
        }

        private void VerifyPackageExecution(PackageBase package)
        {
            bool isRemovalType = package is MSIRemovalExec or MSIxRemovalExec or OtherRemovalExec;

            bool didExecute = _action switch
            {
                SuiteAction.Deployment => true,
                SuiteAction.Removal => !isRemovalType,
                SuiteAction.Rollback => package is MSIExec or MSIxExec or OtherExec,
                _ => false
            };

            if (!didExecute)
                return;

            if (package is OtherRemovalExec { RemovalType: OtherRemovalType.RegEx })
            {
                _log.WriteLog($"Skipping post-execution detection check for {package.Name}: RegEx removals have no detection rule set to re-check", "Execution", Log.Severity.Info);
                return;
            }

            bool expectedDetected = _action switch
            {
                SuiteAction.Deployment => !isRemovalType,
                // A configured rollback reinstalls a previous version, so the package is expected to be
                // detected again afterward; a rollback with no configured reinstall just uninstalls.
                SuiteAction.Rollback => package switch
                {
                    MSIExec msi => msi.Rollback != null,
                    MSIxExec msix => msix.Rollback != null,
                    OtherExec other => other.HasRollbackCommand,
                    _ => false
                },
                _ => false
            };
            bool isDetected = IsPackageDetected(package, useRollbackDetection: _action == SuiteAction.Rollback);

            if (isDetected == expectedDetected)
            {
                _log.WriteLog($"Post-execution detection verified for {package.Name}: {(expectedDetected ? "detected" : "not detected")} as expected", "Execution", Log.Severity.Info);
                return;
            }

            if (_action == SuiteAction.Deployment && package is MSIxExec deferred && deferred.IsWaitingForAppToClose())
            {
                _log.WriteLog($"{package.Name} is on the device, but is in use, so it will be updated once it's closed", "Execution", Log.Severity.Info);
                return;
            }

            _log.WriteLog($"Post-execution detection failed for {package.Name}: expected {(expectedDetected ? "detected" : "not detected")}, but found {(isDetected ? "detected" : "not detected")}", "Execution", Log.Severity.Error);
            throw new InvalidOperationException($"Post-execution detection check failed for {package.Name}");
        }

        private void ExecutePackageDeploy(PackageBase package, double stageStartPercent, double stageEndPercent, string? statusText)
        {
            switch (package)
            {
                case MSIExec msi:
                    _log.WriteLog($"Installing MSI package: {msi.Name}", "Execution", Log.Severity.Info);
                    ActionType msiResult = ActionType.Continue;
                    RunWithEstimatedProgress(msi.EstimatedInstallSeconds, stageStartPercent, stageEndPercent, statusText, () => msiResult = msi.ExecuteInstall());
                    HandleActionType(msiResult, msi.Name!);
                    break;
                case MSIRemovalExec msiRem:
                    _log.WriteLog($"Executing MSI removal: {msiRem.Name}", "Execution", Log.Severity.Info);
                    ActionType msiRemResult = ActionType.Continue;
                    RunWithEstimatedProgress(msiRem.EstimatedUninstallSeconds, stageStartPercent, stageEndPercent, statusText, () => msiRemResult = msiRem.Execute());
                    HandleActionType(msiRemResult, msiRem.Name!);
                    break;
                case MSIxExec msix:
                    _log.WriteLog($"Installing MSIx package: {msix.Name}", "Execution", Log.Severity.Info);
                    RunWithEstimatedProgress(msix.EstimatedInstallSeconds, stageStartPercent, stageEndPercent, statusText, () => msix.ExecuteInstall());
                    break;
                case MSIxRemovalExec msixRem:
                    _log.WriteLog($"Executing MSIx removal: {msixRem.Name}", "Execution", Log.Severity.Info);
                    RunWithEstimatedProgress(msixRem.EstimatedUninstallSeconds, stageStartPercent, stageEndPercent, statusText, () => msixRem.Execute());
                    break;
                case OtherExec other:
                    _log.WriteLog($"Installing Other package: {other.Name}", "Execution", Log.Severity.Info);
                    ActionType otherResult = ActionType.Continue;
                    RunWithEstimatedProgress(other.EstimatedInstallSeconds, stageStartPercent, stageEndPercent, statusText, () => otherResult = other.ExecuteInstall());
                    HandleActionType(otherResult, other.Name!, other.RestartCountdown);
                    break;
                case OtherRemovalExec otherRem:
                    _log.WriteLog($"Executing Other removal: {otherRem.Name}", "Execution", Log.Severity.Info);
                    ActionType otherRemResult = ActionType.Continue;
                    RunWithEstimatedProgress(otherRem.EstimatedUninstallSeconds, stageStartPercent, stageEndPercent, statusText, () => otherRemResult = otherRem.ExecuteUninstall());
                    HandleActionType(otherRemResult, otherRem.Name!, otherRem.RestartCountdown);
                    break;
                default:
                    _log.WriteLog($"Unknown package type: {package.GetType().Name} for {package.Name}", "Execution", Log.Severity.Warning);
                    break;
            }
        }

        private void ExecutePackageRemove(PackageBase package, double stageStartPercent, double stageEndPercent, string? statusText)
        {
            switch (package)
            {
                case MSIExec msi:
                    _log.WriteLog($"Uninstalling MSI package: {msi.Name}", "Execution", Log.Severity.Info);
                    ActionType msiResult = ActionType.Continue;
                    RunWithEstimatedProgress(msi.EstimatedUninstallSeconds, stageStartPercent, stageEndPercent, statusText, () => msiResult = msi.ExecuteUninstall());
                    HandleActionType(msiResult, msi.Name!);
                    break;
                case MSIxExec msix:
                    _log.WriteLog($"Uninstalling MSIx package: {msix.Name}", "Execution", Log.Severity.Info);
                    RunWithEstimatedProgress(msix.EstimatedUninstallSeconds, stageStartPercent, stageEndPercent, statusText, () => msix.ExecuteUninstall());
                    break;
                case OtherExec other:
                    _log.WriteLog($"Uninstalling Other package: {other.Name}", "Execution", Log.Severity.Info);
                    ActionType otherResult = ActionType.Continue;
                    RunWithEstimatedProgress(other.EstimatedUninstallSeconds, stageStartPercent, stageEndPercent, statusText, () => otherResult = other.ExecuteUninstall());
                    HandleActionType(otherResult, other.Name!, other.RestartCountdown);
                    break;
                case MSIRemovalExec:
                case MSIxRemovalExec:
                case OtherRemovalExec:
                    _log.WriteLog($"Skipping {package.GetType().Name} ({package.Name}) during removal - no reverse action available", "Execution", Log.Severity.Info);
                    break;
                default:
                    _log.WriteLog($"Unknown package type for removal: {package.GetType().Name} ({package.Name})", "Execution", Log.Severity.Warning);
                    break;
            }
        }

        private void ExecutePackageRollback(PackageBase package, double stageStartPercent, double stageEndPercent, string? statusText)
        {
            switch (package)
            {
                case MSIExec msi:
                    _log.WriteLog($"Rolling back MSI package: {msi.Name}", "Execution", Log.Severity.Info);
                    ActionType msiResult = ActionType.Continue;
                    int msiRollbackEstimate = msi.EstimatedUninstallSeconds + (msi.Rollback?.EstimatedInstallSeconds ?? 0);
                    RunWithEstimatedProgress(msiRollbackEstimate, stageStartPercent, stageEndPercent, statusText, () => msiResult = msi.ExecuteRollback());
                    HandleActionType(msiResult, msi.Name!);
                    break;
                case OtherExec other:
                    _log.WriteLog($"Rolling back Other package: {other.Name}", "Execution", Log.Severity.Info);
                    ActionType otherResult = ActionType.Continue;
                    int otherRollbackEstimate = other.EstimatedUninstallSeconds + other.EstimatedInstallSeconds;
                    RunWithEstimatedProgress(otherRollbackEstimate, stageStartPercent, stageEndPercent, statusText, () => otherResult = other.ExecuteRollback());
                    HandleActionType(otherResult, other.Name!, other.RestartCountdown);
                    break;
                case MSIxExec msix:
                    _log.WriteLog($"Rolling back MSIx package: {msix.Name}", "Execution", Log.Severity.Info);
                    int msixRollbackEstimate = msix.EstimatedUninstallSeconds + (msix.Rollback?.EstimatedInstallSeconds ?? 0);
                    RunWithEstimatedProgress(msixRollbackEstimate, stageStartPercent, stageEndPercent, statusText, () => msix.ExecuteRollback());
                    break;
                case MSIRemovalExec:
                case MSIxRemovalExec:
                case OtherRemovalExec:
                    _log.WriteLog($"Skipping {package.GetType().Name} ({package.Name}) during rollback", "Execution", Log.Severity.Info);
                    break;
                default:
                    _log.WriteLog($"Unknown package type for rollback: {package.GetType().Name} ({package.Name})", "Execution", Log.Severity.Warning);
                    break;
            }
        }

        private void HandleActionType(ActionType actionType, string packageName, int restartCountdown = 60)
        {
            switch (actionType)
            {
                case ActionType.Continue:
                    break;
                case ActionType.Abort:
                    throw new Exception($"Package {packageName} returned Abort");
                case ActionType.RestartImmediate:
                    _log.WriteLog($"Package {packageName} requested an immediate restart, rebooting in {restartCountdown} seconds", "Execution", Log.Severity.Warning);
                    // Register a recovery task first, regardless of the general FailSafe build setting, so the
                    // suite resumes after this deliberate restart and continues with any remaining packages -
                    // mirrors RestartOnFailure's own use of CreateRestartRetryTask in Suite.cs.
                    CreateRestartRetryTask();
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                        SystemPaths.Shutdown,
                        $"/r /t {restartCountdown} /c \"This computer will restart in {restartCountdown} seconds to complete a software installation.\""
                    ) { UseShellExecute = false, CreateNoWindow = true });
                    Environment.Exit(0);
                    break;
                case ActionType.RestartDelayed:
                    _log.WriteLog($"Package {packageName} requested a delayed restart, exiting with reboot code 3010", "Execution", Log.Severity.Warning);
                    Environment.Exit(3010);
                    break;
            }
        }
    }
}
