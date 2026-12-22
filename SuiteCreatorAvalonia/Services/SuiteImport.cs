using Avalonia.Threading;
using SuiteCreatorAvalonia.Enums;
using SuiteCreatorAvalonia.Models.Common;
using SuiteCreatorAvalonia.Models.Common.TreeNodes;
using SuiteCreatorAvalonia.Models.Events;
using SuiteCreatorAvalonia.Models.Package;
using SuiteOperations;
using SuiteOperations.Package;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Environment = SuiteCreatorAvalonia.Models.Events.Environment;
using FileIO = SuiteCreatorAvalonia.Models.Events.FileSysIO;
using PowerShell = SuiteCreatorAvalonia.Models.Events.PowerShell;
using RuleSet = SuiteCreatorAvalonia.Models.Rules.RuleSet;

namespace SuiteCreatorAvalonia.Services
{
    public static class SuiteImport
    {
        private const int SfxMagic = unchecked((int)0x53554632); // 'SUF2' — matches SuiteSfxStub
        private const int SidecarSfxMagic = unchecked((int)0x53554633); // 'SUF3' — payload in a data file beside the exe
        private const int LegacySfxMagic = unchecked((int)0x53554658); // 'SUFX' — older builds, 2GB payload limit
        private const string SuiteConfigFileName = "SuiteConfig.scfg";

        /// <summary>
        /// Validates the SFX trailer ([zipBytes][int64 zipLength][int32 magic 'SUF2'], or the legacy
        /// [zipBytes][int32 zipLength][int32 magic 'SUFX']) and returns where the embedded zip payload
        /// starts and how long it is, without reading the payload itself. Suites too big for an exe use a
        /// sidecar trailer ([utf8 fileName][int32 nameByteCount][int64 zipLength][int32 magic 'SUF3']) whose zip
        /// is the whole of a data file beside the exe; in that case the returned path is that data file.
        /// </summary>
        private static (string PayloadPath, long ZipStart, long ZipLength) LocateZipPayload(string exePath)
        {
            using FileStream fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            const string notSuiteMsg = "The selected file does not contain a valid Suite payload. Make sure you select a Suite exe created by SuiteCreator.";
            if (fs.Length < 8)
                throw new InvalidDataException("The selected file does not appear to be a valid Suite exe.");

            fs.Seek(-4, SeekOrigin.End);
            using BinaryReader br = new BinaryReader(fs, System.Text.Encoding.UTF8, leaveOpen: true);
            int magic = br.ReadInt32();

            long zipLength;
            long trailerSize;
            if (magic == SfxMagic)
            {
                if (fs.Length < 12)
                    throw new InvalidDataException(notSuiteMsg);
                fs.Seek(-12, SeekOrigin.End);
                zipLength = br.ReadInt64();
                trailerSize = 12;
            }
            else if (magic == SidecarSfxMagic)
            {
                if (fs.Length < 16)
                    throw new InvalidDataException(notSuiteMsg);
                fs.Seek(-16, SeekOrigin.End);
                int nameLength = br.ReadInt32();
                long declaredLength = br.ReadInt64();
                if (nameLength <= 0 || nameLength > 1024 || nameLength > fs.Length - 16)
                    throw new InvalidDataException(notSuiteMsg);
                fs.Seek(-16 - nameLength, SeekOrigin.End);
                string name = System.Text.Encoding.UTF8.GetString(br.ReadBytes(nameLength));
                if (name != Path.GetFileName(name))
                    throw new InvalidDataException(notSuiteMsg);

                string sidecarPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(exePath))!, name);
                if (!File.Exists(sidecarPath))
                    throw new FileNotFoundException($"This suite's data file '{name}' was not found next to the exe. Keep it in the same folder as the exe.", sidecarPath);
                if (declaredLength <= 0 || new FileInfo(sidecarPath).Length != declaredLength)
                    throw new InvalidDataException($"The suite data file '{name}' is incomplete or doesn't match the exe.");
                return (sidecarPath, 0, declaredLength);
            }
            else if (magic == LegacySfxMagic)
            {
                fs.Seek(-8, SeekOrigin.End);
                zipLength = br.ReadInt32();
                trailerSize = 8;
            }
            else
            {
                throw new InvalidDataException(notSuiteMsg);
            }

            if (zipLength <= 0 || zipLength > fs.Length - trailerSize)
                throw new InvalidDataException("The Suite exe payload length is invalid.");

            return (exePath, fs.Length - trailerSize - zipLength, zipLength);
        }

        private static void ExtractZipPayload(string exePath, string outputZipPath)
        {
            (string payloadPath, long zipStart, long zipLength) = LocateZipPayload(exePath);
            using FileStream fs = new FileStream(payloadPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            fs.Seek(zipStart, SeekOrigin.Begin);

            Directory.CreateDirectory(Path.GetDirectoryName(outputZipPath)!);
            using FileStream outFs = new FileStream(outputZipPath, FileMode.Create, FileAccess.Write, FileShare.None);
            byte[] buffer = new byte[81920];
            long remaining = zipLength;
            int read;
            while (remaining > 0 && (read = fs.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining))) > 0)
            {
                outFs.Write(buffer, 0, read);
                remaining -= read;
            }
        }

        private static void ValidateSuiteExePath([NotNull] string? suiteExePath)
        {
            if (string.IsNullOrWhiteSpace(suiteExePath))
                throw new ArgumentNullException(nameof(suiteExePath));
            if (!File.Exists(suiteExePath))
                throw new FileNotFoundException($"The specified file does not exist: {suiteExePath}");
            if (!Path.GetExtension(suiteExePath).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentOutOfRangeException(nameof(suiteExePath), "Only Suite exe files (.exe) can be imported.");
        }

        internal static SuiteExecConfig DeserializeExecConfig(string json)
        {
            SuiteExecConfig? execConfig = Newtonsoft.Json.JsonConvert.DeserializeObject<SuiteExecConfig>(json, new Newtonsoft.Json.JsonSerializerSettings
            {
                TypeNameHandling = Newtonsoft.Json.TypeNameHandling.Auto,
                Converters =
                {
                    new Converters.ColorToJson(),
                    new Converters.BitmapToJson(),
                    new Converters.TextDocumentToJson(),
                },
                MaxDepth = null,
            });
            if (execConfig == null)
                throw new InvalidOperationException("Failed to deserialize the suite config from the imported exe.");
            return execConfig;
        }

        /// <summary>
        /// Reads only the SuiteConfig.scfg out of a built Suite exe, leaving the rest of the payload
        /// (packages, executor binaries, etc.) untouched on disk. Used by the read-only Suite Viewer so a
        /// suite can be inspected without running the full import/extract.
        /// </summary>
        public static async Task<SuiteExecConfig> ReadSuiteConfigAsync(string? suiteExePath)
        {
            ValidateSuiteExePath(suiteExePath);

            return await Task.Run(() =>
            {
                (string payloadPath, long zipStart, long zipLength) = LocateZipPayload(suiteExePath);
                using FileStream fs = new FileStream(payloadPath, FileMode.Open, FileAccess.Read, FileShare.Read);

                // A seekable window over just the zip bytes lets ZipArchive read the central directory
                // and the one entry we want, rather than copying the whole (potentially huge) payload.
                using PayloadSubStream payload = new PayloadSubStream(fs, zipStart, zipLength);
                using ZipArchive zip = new ZipArchive(payload, ZipArchiveMode.Read, leaveOpen: true);
                ZipArchiveEntry? entry = zip.Entries.FirstOrDefault(e =>
                    !e.FullName.Contains('/') && e.Name.Equals(SuiteConfigFileName, StringComparison.OrdinalIgnoreCase));
                if (entry == null)
                    throw new FileNotFoundException($"No {SuiteConfigFileName} was found inside the selected Suite exe.");

                using Stream entryStream = entry.Open();
                using StreamReader reader = new StreamReader(entryStream);
                string json = reader.ReadToEnd();
                SuiteExecConfig config = DeserializeExecConfig(json);
                LoadLinkedPowerShellScripts(zip, config);
                return config;
            });
        }

        /// <summary>
        /// PowerShell events that were linked to a .ps1 file when the suite was built carry no script text in
        /// SuiteConfig.scfg - the file itself is bundled at PowerShell/{eventId}/*.ps1 in the payload. Read that
        /// file's text into the event's ScriptDoc so the viewer can preview it like an inline script.
        ///
        /// This runs inside ReadSuiteConfigAsync's Task.Run, i.e. on a background thread, but ScriptDoc is an
        /// AvaloniaEdit TextDocument, which (like TextDocumentToJson's own converter) can only be created or
        /// read on the UI thread that owns it - touching one from any other thread throws
        /// "Call from invalid thread", so every read or write of ScriptDoc here is explicitly marshaled over.
        /// </summary>
        private static void LoadLinkedPowerShellScripts(ZipArchive zip, SuiteExecConfig config)
        {
            if (config.PowerShellEvents == null) return;
            foreach (SuiteOperations.Events.PowerShellExecEvent psEvent in config.PowerShellEvents)
            {
                bool hasInlineText = Dispatcher.UIThread.InvokeAsync(
                    () => !string.IsNullOrWhiteSpace(psEvent.ScriptDoc?.Text)).GetAwaiter().GetResult();
                if (hasInlineText) continue;

                // Only the script directly in the event folder; the "Support" subfolder holds supporting files.
                string prefix = $"PowerShell/{psEvent.Id}/";
                ZipArchiveEntry? scriptEntry = zip.Entries.FirstOrDefault(e =>
                {
                    string name = e.FullName.Replace('\\', '/');
                    return name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        && !name.Substring(prefix.Length).Contains('/')
                        && name.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase);
                });
                if (scriptEntry == null) continue;

                try
                {
                    string scriptText;
                    using (Stream scriptStream = scriptEntry.Open())
                    using (StreamReader scriptReader = new StreamReader(scriptStream))
                    {
                        scriptText = scriptReader.ReadToEnd();
                    }
                    Dispatcher.UIThread.InvokeAsync(
                        () => psEvent.ScriptDoc = new AvaloniaEdit.Document.TextDocument(scriptText)).Wait();
                }
                catch (Exception ex) when (ex is IOException || ex is InvalidDataException)
                {
                    AppLog.Warning($"Could not read linked PowerShell script for event {psEvent.Id}: {ex.Message}", "SuiteViewer");
                }
            }
        }

        /// <summary>Read-only, seekable view over a fixed byte range of another stream.</summary>
        private sealed class PayloadSubStream : Stream
        {
            private readonly Stream _inner;
            private readonly long _start;
            private readonly long _length;
            private long _position;

            public PayloadSubStream(Stream inner, long start, long length)
            {
                _inner = inner;
                _start = start;
                _length = length;
            }

            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => false;
            public override long Length => _length;

            public override long Position
            {
                get => _position;
                set => Seek(value, SeekOrigin.Begin);
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_position >= _length) return 0;
                int toRead = (int)Math.Min(count, _length - _position);
                _inner.Seek(_start + _position, SeekOrigin.Begin);
                int read = _inner.Read(buffer, offset, toRead);
                _position += read;
                return read;
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                long target = origin switch
                {
                    SeekOrigin.Begin => offset,
                    SeekOrigin.Current => _position + offset,
                    SeekOrigin.End => _length + offset,
                    _ => throw new ArgumentOutOfRangeException(nameof(origin)),
                };
                if (target < 0)
                    throw new IOException("Attempted to seek before the start of the payload.");
                _position = target;
                return _position;
            }

            public override void Flush() { }
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        public static async Task<SuiteProjectConfig> ImportSuiteAsync(string? importFilePath, string outputFolder, IProgress<string>? progress = null)
        {
            ValidateSuiteExePath(importFilePath);
            if (string.IsNullOrWhiteSpace(outputFolder))
                throw new ArgumentNullException(nameof(outputFolder));

            void Report(string s) => progress?.Report(s);

            // Extract zip payload from the SFX exe to a temp path, then extract into outputFolder
            Report("Extracting suite package");
            string tempZipPath = Path.Combine(Path.GetTempPath(), $"SuiteImport_{Guid.NewGuid():N}.zip");
            try
            {
                await Task.Run(() => ExtractZipPayload(importFilePath, tempZipPath));
                await Task.Run(() =>
                {
                    CleanOutputFolder(outputFolder);

                    Directory.CreateDirectory(outputFolder);
                    using ZipArchive zip = ZipFile.OpenRead(tempZipPath);
                    foreach (ZipArchiveEntry entry in zip.Entries)
                    {
                        // Only extract SuiteConfig.scfg from the root; skip all other root-level files (executor binaries etc.)
                        bool isRootEntry = !entry.FullName.Contains('/');
                        if (isRootEntry && !entry.Name.Equals("SuiteConfig.scfg", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (entry.Name.Equals("SuiteUserPopup.exe", StringComparison.OrdinalIgnoreCase))
                            continue;

                        string destPath = Path.GetFullPath(Path.Combine(outputFolder, entry.FullName));
                        string outputFolderNormalised = Path.GetFullPath(outputFolder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                        if (!destPath.StartsWith(outputFolderNormalised, StringComparison.OrdinalIgnoreCase))
                            continue; // zip-slip guard to protect again malicious zips extracting to folders outside the project output

                        if (entry.FullName.EndsWith('/')) // directory entry
                        {
                            Directory.CreateDirectory(destPath);
                        }
                        else
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                            entry.ExtractToFile(destPath, overwrite: true);
                        }
                    }
                });
            }
            finally
            {
                try { if (File.Exists(tempZipPath)) File.Delete(tempZipPath); } catch { }
            }

            // Locate the .scfg inside the extracted folder
            string? scfgPath = Directory.EnumerateFiles(outputFolder, "*.scfg", SearchOption.AllDirectories).FirstOrDefault();
            if (scfgPath == null)
                throw new FileNotFoundException($"No .scfg config file was found in the extracted suite content at: {outputFolder}");

            string extractRoot = Path.GetDirectoryName(scfgPath)!;

            Report("Reading suite configuration");
            SuiteExecConfig execConfig = await Task.Run(() => DeserializeExecConfig(File.ReadAllText(scfgPath)));
            SuiteProjectConfig newConfig = await CreateProjectConfigAsync(execConfig, extractRoot, progress);

            // The .scfg config has now been fully read into newConfig; the extracted copy is no longer needed.
            try { File.Delete(scfgPath); } catch { }

            return newConfig;
        }

        /// <summary>
        /// Maps a deserialized exec config back to project data, recovering bundled file paths from the
        /// extracted suite folder at <paramref name="extractRoot"/>.
        /// </summary>
        internal static async Task<SuiteProjectConfig> CreateProjectConfigAsync(SuiteExecConfig execConfig, string extractRoot, IProgress<string>? progress = null)
        {
            void Report(string s) => progress?.Report(s);

            string GetPkgDir(Guid pkgId) => Path.Combine(extractRoot, "Package", pkgId.ToString());
            string GetEventDir(string eventType, Guid id) => Path.Combine(extractRoot, eventType, id.ToString());

            var newConfig = new SuiteProjectConfig
            {
                ProjectName = execConfig.ProjectName,
                Packages = new ObservableCollection<PackageBase>(),
                RuleSets = new ObservableCollection<RuleSet>(execConfig.RuleSets ?? new List<RuleSet>()),
                CertEvents = new ObservableCollection<Cert>(),
                DriverEvents = new ObservableCollection<Driver>(),
                FontEvents = new ObservableCollection<SystemFont>(),
                ProcClosureEvents = new ObservableCollection<ProcessClosure>((execConfig.ProcClosureEvents ?? new List<SuiteOperations.Events.ProcClosureExecEvent>()).Select(e => new ProcessClosure
                {
                    Id = e.Id,
                    Name = e.Name,
                    Action = e.Action,
                    Schedules = e.Schedules?.Select(s => s.Clone()).ToList() ?? new List<Schedule>()
                })),
                EnvironmentEvents = new ObservableCollection<Environment>((execConfig.EnvironmentEvents ?? new List<SuiteOperations.Events.EnvExecEvent>()).Select(e => new Environment
                {
                    Id = e.Id,
                    Name = e.Name,
                    Value = e.Value,
                    Behaviour = e.Behaviour,
                    Separator = e.Separator,
                    IsPermanent = e.IsPermanent,
                    Schedules = e.Schedules?.Select(s => s.Clone()).ToList() ?? new List<Schedule>()
                })),
                ExecutableEvents = new ObservableCollection<Executable>(),
                ExtensionEvents = new ObservableCollection<BrowserExt>(),
                FileEvents = new ObservableCollection<FileIO>(),
                PowerShellEvents = new ObservableCollection<PowerShell>(),
                RegistryEvents = new ObservableCollection<Registry>(),
                ServiceClosureEvents = new ObservableCollection<ServiceClosure>((execConfig.ServiceClosureEvents ?? new List<SuiteOperations.Events.ServiceClosureExecEvent>()).Select(e => new ServiceClosure
                {
                    Id = e.Id,
                    Name = e.Name,
                    Type = e.Type,
                    Schedules = e.Schedules?.Select(s => s.Clone()).ToList() ?? new List<Schedule>()
                })),
                ShortcutEvents = new ObservableCollection<Shortcut>((execConfig.ShortcutEvents ?? new List<SuiteOperations.Events.ShortcutExecEvent>()).Select(e => new Shortcut
                {
                    Id = e.Id,
                    Name = e.Name,
                    ShortAction = e.ShortAction,
                    Context = e.Context,
                    ShortcutType = e.ShortcutType,
                    Target = e.Target,
                    Arguments = e.Arguments,
                    PlacementList = e.PlacementList != null ? new List<ShortcutPlacement>(e.PlacementList) : null,
                    WorkingDIR = e.WorkingDIR,
                    IsManualIcon = e.IsManualIcon,
                    IsPathIcon = e.IsPathIcon,
                    IconIndex = e.IconIndex,
                    IconPath = e.IconPath,
                    IsPermanent = e.IsPermanent,
                    Schedules = e.Schedules?.Select(s => s.Clone()).ToList() ?? new List<Schedule>()
                })),
                Stages = execConfig.Stages != null ? new ObservableCollection<Models.Common.Stage>(execConfig.Stages.Select(s => s.Clone())) : null,
                BuildSettings = execConfig.BuildSettings ?? new Build(),
                PopupSettings = execConfig.PopupSettings ?? new Popup()
            };

            Report("Importing packages");
            foreach (PackageBase pkg in execConfig.Packages ?? new List<PackageBase>())
            {
                switch (pkg)
                {
                    case MSIExec msiExec:
                    {
                        MSIPkg msiPkg = new MSIPkg
                        {
                            Id = msiExec.Id,
                            Name = msiExec.Name,
                            RequirementRuleSetId = msiExec.RequirementRuleSetId,
                            SecureTransforms = msiExec.SecureTransforms,
                            Context = msiExec.Context,
                            IsCreateLog = msiExec.IsCreateLog,
                            IsRemoveFamily = msiExec.IsRemoveFamily,
                            LegacyLongFilePath = msiExec.LegacyLongFilePath,
                            LogPath = msiExec.LogPath,
                            RestartBehavior = msiExec.RestartBehavior,
                            Properties = msiExec.Properties?.Select(p => p.Clone()).ToList(),
                            RemoveOnSuiteRemoval = msiExec.RemoveOnSuiteRemoval,
                            EstimatedInstallSeconds = msiExec.EstimatedInstallSeconds,
                            EstimatedUninstallSeconds = msiExec.EstimatedUninstallSeconds,
                        };
                        string msiDir = GetPkgDir(msiExec.Id);
                        if (Directory.Exists(msiDir))
                        {
                            AssignMsiFiles(msiPkg, msiExec, msiDir);
                            msiPkg.MSIPath ??= string.Empty;
                        }
                        if (msiExec.Rollback != null)
                        {
                            // Rollback is only ever built/serialized as a plain MSI (see SuiteBuilder), so its
                            // own MSIPath/TransformsPath/PatchPath must be recovered from the Rollback subfolder
                            // (the deserialized object only carries the file names).
                            MSIPkg rollbackPkg = new MSIPkg
                            {
                                Id = msiExec.Rollback.Id,
                                Name = msiExec.Rollback.Name,
                                RequirementRuleSetId = msiExec.Rollback.RequirementRuleSetId,
                                SecureTransforms = msiExec.Rollback.SecureTransforms,
                                Context = msiExec.Rollback.Context,
                                IsCreateLog = msiExec.Rollback.IsCreateLog,
                                IsRemoveFamily = msiExec.Rollback.IsRemoveFamily,
                                LegacyLongFilePath = msiExec.Rollback.LegacyLongFilePath,
                                LogPath = msiExec.Rollback.LogPath,
                                RestartBehavior = msiExec.Rollback.RestartBehavior,
                                Properties = msiExec.Rollback.Properties?.Select(p => p.Clone()).ToList(),
                                EstimatedInstallSeconds = msiExec.Rollback.EstimatedInstallSeconds,
                                EstimatedUninstallSeconds = msiExec.Rollback.EstimatedUninstallSeconds,
                            };
                            string rollbackDir = Path.Combine(msiDir, "Rollback");
                            if (Directory.Exists(rollbackDir))
                            {
                                AssignMsiFiles(rollbackPkg, msiExec.Rollback as MSIExec, rollbackDir);
                            }
                            msiPkg.Rollback = rollbackPkg;
                        }
                        // Not stored in the config, but the files are only there if it was turned on
                        msiPkg.IncludeAdjacentFiles = msiPkg.GetAdjacentNodes().Count > 0;
                        if (msiPkg.Rollback is MSIPkg importedRollback)
                            importedRollback.IncludeAdjacentFiles = importedRollback.GetAdjacentNodes().Count > 0;
                        newConfig.Packages.Add(msiPkg);
                        break;
                    }
                    case MSIRemovalExec msiRemExec:
                    {
                        MSIRemoval msiRem = new MSIRemoval
                        {
                            Id = msiRemExec.Id,
                            Name = msiRemExec.Name,
                            RequirementRuleSetId = msiRemExec.RequirementRuleSetId,
                            RemovalCode = msiRemExec.RemovalCode,
                            IsProductRemoval = msiRemExec.IsProductRemoval,
                            IsCreateLog = msiRemExec.IsCreateLog,
                            LogPath = msiRemExec.LogPath,
                            Architecture = msiRemExec.Architecture,
                            Context = msiRemExec.Context,
                            RestartBehavior = msiRemExec.RestartBehavior,
                            Properties = msiRemExec.Properties?.Select(p => p.Clone()).ToList(),
                            RepairOldProductOnFailure = msiRemExec.RepairOldProductOnFailure,
                            EstimatedUninstallSeconds = msiRemExec.EstimatedUninstallSeconds,
                        };
                        if (msiRemExec.RepairOldProductOnFailure)
                        {
                            string repairDir = Path.Combine(GetPkgDir(msiRemExec.Id), "Repair");
                            if (Directory.Exists(repairDir))
                            {
                                msiRem.RepairMsiPath = Directory.GetFiles(repairDir, "*.msi").FirstOrDefault();
                            }
                        }
                        newConfig.Packages.Add(msiRem);
                        break;
                    }
                    case MSIxExec msixExec:
                    {
                        MSIxPkg msixPkg = new MSIxPkg
                        {
                            Id = msixExec.Id,
                            Name = msixExec.Name,
                            RequirementRuleSetId = msixExec.RequirementRuleSetId,
                            IsForceCloseFamily = msixExec.IsForceCloseFamily,
                            IsForceThisVersion = msixExec.IsForceThisVersion,
                            IsDeferInUse = msixExec.IsDeferInUse,
                            HasDependents = msixExec.HasDependents,
                            Dependents = msixExec.Dependents?.Select(d => Path.Combine(GetPkgDir(msixExec.Id), d)).ToList(),
                            RemoveOnSuiteRemoval = msixExec.RemoveOnSuiteRemoval,
                            EstimatedInstallSeconds = msixExec.EstimatedInstallSeconds,
                            EstimatedUninstallSeconds = msixExec.EstimatedUninstallSeconds,
                        };
                        string msixDir = GetPkgDir(msixExec.Id);
                        if (Directory.Exists(msixDir))
                        {
                            string? msixFile = Directory.GetFiles(msixDir, "*.msix").FirstOrDefault()
                                           ?? Directory.GetFiles(msixDir, "*.msixbundle").FirstOrDefault();
                            if (msixFile != null) msixPkg.MSIxPath = msixFile;
                        }
                        if (msixExec.Rollback != null)
                        {
                            // As with MSI, the rollback file lives in a Rollback subfolder and isn't captured
                            // on the deserialized Rollback object itself.
                            MSIxPkg rollbackPkg = new MSIxPkg
                            {
                                Id = msixExec.Rollback.Id,
                                Name = msixExec.Rollback.Name,
                                RequirementRuleSetId = msixExec.Rollback.RequirementRuleSetId,
                                IsForceCloseFamily = msixExec.Rollback.IsForceCloseFamily,
                                IsForceThisVersion = msixExec.Rollback.IsForceThisVersion,
                                IsDeferInUse = msixExec.Rollback.IsDeferInUse,
                                HasDependents = msixExec.Rollback.HasDependents,
                                Dependents = msixExec.Rollback.Dependents?.Select(d => Path.Combine(GetPkgDir(msixExec.Id), d)).ToList(),
                                EstimatedInstallSeconds = msixExec.Rollback.EstimatedInstallSeconds,
                                EstimatedUninstallSeconds = msixExec.Rollback.EstimatedUninstallSeconds,
                            };
                            string rollbackDir = Path.Combine(msixDir, "Rollback");
                            if (Directory.Exists(rollbackDir))
                            {
                                string? rollbackMsixFile = Directory.GetFiles(rollbackDir, "*.msix").FirstOrDefault()
                                                       ?? Directory.GetFiles(rollbackDir, "*.msixbundle").FirstOrDefault();
                                if (rollbackMsixFile != null) rollbackPkg.MSIxPath = rollbackMsixFile;
                            }
                            msixPkg.Rollback = rollbackPkg;
                        }
                        newConfig.Packages.Add(msixPkg);
                        break;
                    }
                    case MSIxRemovalExec msixRemExec:
                    {
                        MSIxRemoval msixRem = new MSIxRemoval
                        {
                            Id = msixRemExec.Id,
                            Name = msixRemExec.Name,
                            RequirementRuleSetId = msixRemExec.RequirementRuleSetId,
                            IsSpecificVersionRemoval = msixRemExec.IsSpecificVersionRemoval,
                            PFN = msixRemExec.PFN,
                            EstimatedUninstallSeconds = msixRemExec.EstimatedUninstallSeconds,
                        };
                        newConfig.Packages.Add(msixRem);
                        break;
                    }
                    case OtherExec otherExec:
                    {
                        string otherDir = GetPkgDir(otherExec.Id);
                        OtherPkg otherPkg = new OtherPkg
                        {
                            Id = otherExec.Id,
                            Name = otherExec.Name,
                            RequirementRuleSetId = otherExec.RequirementRuleSetId,
                            DetectionRuleSetId = otherExec.DetectionRuleSetId,
                            RollbackDetectionRuleSetId = otherExec.RollbackDetectionRuleSetId,
                            RemovalType = otherExec.RemovalType,
                            Removal = otherExec.Removal?.Clone(),
                            Context = otherExec.Context,
                            SecureParams = otherExec.SecureParams,
                            LegacyLongFilePath = otherExec.LegacyLongFilePath,
                            RestartBehavior = otherExec.RestartBehavior,
                            RestartCountdown = otherExec.RestartCountdown,
                            CustomExitCodes = otherExec.CustomExitCodes,
                            ExitCodes = otherExec.ExitCodes?.Select(e => e.Clone()).ToList(),
                            InstallType = otherExec.InstallType,
                            PowerShellScriptPath = ResolvePackageFilePath(otherExec.PowerShellScriptPath, otherDir),
                            PowerShellScriptArgs = otherExec.PowerShellScriptArgs,
                            RollbackInstallType = otherExec.RollbackInstallType,
                            RollbackPowerShellScriptPath = ResolvePackageFilePath(otherExec.RollbackPowerShellScriptPath, otherDir),
                            RollbackPowerShellScriptArgs = otherExec.RollbackPowerShellScriptArgs,
                            RemovePowerShellScriptPath = ResolvePackageFilePath(otherExec.RemovePowerShellScriptPath, otherDir),
                            RemovePowerShellScriptArgs = otherExec.RemovePowerShellScriptArgs,
                            InstallCommand = ResolveRelativeFileVars(otherExec.InstallCommand?.Select(c => c.Clone()).ToList(), otherDir),
                            RollbackCommand = ResolveRelativeFileVars(otherExec.RollbackCommand?.Select(c => c.Clone()).ToList(), otherDir),
                            RemoveOnSuiteRemoval = otherExec.RemoveOnSuiteRemoval,
                            EstimatedInstallSeconds = otherExec.EstimatedInstallSeconds,
                            EstimatedUninstallSeconds = otherExec.EstimatedUninstallSeconds,
                        };
                        if (Directory.Exists(otherDir))
                        {
                            FileSystemNode packageRoot = new FileSystemNode("PackageRoot", new ObservableCollection<FileSystemNode>());
                            List<FileSystemNode> otherNodes = await NodeFileSystem.GetNodesFromDirectoryAsync(otherDir, new Progress<NodeFileSystem.NodeProgress>(), CancellationToken.None);
                            packageRoot.SubNodes = new ObservableCollection<FileSystemNode>(otherNodes);
                            otherPkg.Files = new List<FileSystemNode> { packageRoot };
                        }
                        newConfig.Packages.Add(otherPkg);
                        break;
                    }
                    case OtherRemovalExec otherRemExec:
                    {
                        string otherRemDir = GetPkgDir(otherRemExec.Id);
                        OtherRemovalPkg otherRemPkg = new OtherRemovalPkg
                        {
                            Id = otherRemExec.Id,
                            Name = otherRemExec.Name,
                            RequirementRuleSetId = otherRemExec.RequirementRuleSetId,
                            DetectionRuleSetId = otherRemExec.DetectionRuleSetId,
                            RemovalType = otherRemExec.RemovalType,
                            Removal = otherRemExec.Removal?.Clone(),
                            Context = otherRemExec.Context,
                            SecureParams = otherRemExec.SecureParams,
                            LegacyLongFilePath = otherRemExec.LegacyLongFilePath,
                            RestartBehavior = otherRemExec.RestartBehavior,
                            RestartCountdown = otherRemExec.RestartCountdown,
                            CustomExitCodes = otherRemExec.CustomExitCodes,
                            ExitCodes = otherRemExec.ExitCodes?.Select(e => e.Clone()).ToList(),
                            InstallType = otherRemExec.InstallType,
                            PowerShellScriptPath = ResolvePackageFilePath(otherRemExec.PowerShellScriptPath, otherRemDir),
                            PowerShellScriptArgs = otherRemExec.PowerShellScriptArgs,
                            EstimatedUninstallSeconds = otherRemExec.EstimatedUninstallSeconds,
                        };
                        if (Directory.Exists(otherRemDir))
                        {
                            FileSystemNode packageRoot = new FileSystemNode("PackageRoot", new ObservableCollection<FileSystemNode>());
                            List<FileSystemNode> otherRemNodes = await NodeFileSystem.GetNodesFromDirectoryAsync(otherRemDir, new Progress<NodeFileSystem.NodeProgress>(), CancellationToken.None);
                            packageRoot.SubNodes = new ObservableCollection<FileSystemNode>(otherRemNodes);
                            otherRemPkg.Files = new List<FileSystemNode> { packageRoot };
                        }
                        newConfig.Packages.Add(otherRemPkg);
                        break;
                    }
                    default:
                        throw new InvalidOperationException($"Unrecognised package exec type during import: {pkg.GetType().FullName}");
                }
            }

            Report("Importing events");
            AssignCertEventFiles(execConfig.CertEvents ?? new List<SuiteOperations.Events.CertExecEvent>(), newConfig, GetEventDir);
            AssignDriverEventFiles(execConfig.DriverEvents ?? new List<SuiteOperations.Events.DriverExecEvent>(), newConfig, GetEventDir);
            AssignFontEventFiles(execConfig.FontEvents ?? new List<SuiteOperations.Events.FontExecEvent>(), newConfig, GetEventDir);
            await AssignExecutableEventFiles(execConfig.ExecutableEvents ?? new List<SuiteOperations.Events.ExecutableExecEvent>(), newConfig, GetEventDir);
            AssignExtensionEventFiles(execConfig.ExtensionEvents ?? new List<SuiteOperations.Events.BrowserExExecEvent>(), newConfig, GetEventDir);
            AssignFileEventFiles(execConfig.FileEvents ?? new List<SuiteOperations.Events.FileExecEvent>(), newConfig, GetEventDir);
            await AssignPowerShellEventFiles(execConfig.PowerShellEvents ?? new List<SuiteOperations.Events.PowerShellExecEvent>(), newConfig, GetEventDir);
            AssignRegistryEventFiles(execConfig.RegistryEvents ?? new List<SuiteOperations.Events.RegExecEvent>(), newConfig, GetEventDir);

            return newConfig;
        }

        private static string? ExtractSingleFileFromDir(string dir, string searchPattern = "*")
        {
            if (Directory.Exists(dir))
            {
                return Directory.GetFiles(dir, searchPattern).FirstOrDefault();
            }
            return null;
        }

        // Suites built before the file names were stored only ever had one of each to find, unless adjacent files
        // were included, so take the first as those suites do on the device.
        private static void AssignMsiFiles(MSIPkg msiPkg, MSIExec? built, string dir)
        {
            bool hasNames = !string.IsNullOrWhiteSpace(built?.MSIFile);
            string? Find(string? name, string pattern) => hasNames
                ? (string.IsNullOrWhiteSpace(name) ? null : Path.Combine(dir, Path.GetFileName(name)))
                : Directory.GetFiles(dir, pattern).FirstOrDefault();

            msiPkg.MSIPath = Find(built?.MSIFile, "*.msi");
            msiPkg.TransformsPath = Find(built?.TransformsFile, "*.mst");
            msiPkg.PatchPath = Find(built?.PatchFile, "*.msp");
        }

        // OtherExec/OtherRemovalExec only serialize the PowerShell script's path within the package (see
        // SuiteBuilder), since the script itself is deployed in the package's own extracted folder.
        private static string? ResolvePackageFilePath(string? fileName, string baseDir)
        {
            return string.IsNullOrWhiteSpace(fileName) ? null : Path.Combine(baseDir, fileName);
        }

        private static List<VariableText>? ResolveRelativeFileVars(List<VariableText>? command, string baseDir)
        {
            if (command == null) return null;
            return command.Select(v =>
            {
                if (v is RelativeFileVar rel && !string.IsNullOrEmpty(rel.RelativePath))
                {
                    string fullPath = Path.Combine(baseDir, rel.RelativePath);
                    return (VariableText)new FileVar(new FileSystemNode(fullPath));
                }
                return v.Clone();
            }).ToList();
        }

        private static void AssignCertEventFiles(IEnumerable<SuiteOperations.Events.CertExecEvent> certEvents, SuiteProjectConfig config, Func<string, Guid, string> getEventDir)
        {
            foreach (var cert in certEvents)
            {
                var certDir = getEventDir("Certificate", cert.Id);
                var file = ExtractSingleFileFromDir(certDir);
                if (file != null) cert.FilePath = file;
                config.CertEvents.Add(new Cert
                {
                    Id = cert.Id,
                    Action = cert.Action,
                    Store = cert.Store,
                    FilePath = cert.FilePath,
                    Thumbprint = cert.Action == CertAction.Remove ? cert.Thumbprint : null,
                    Password = cert.Password,
                    IsPermanent = cert.IsPermanent,
                    Schedules = cert.Schedules?.Select(s => s.Clone()).ToList() ?? new List<Schedule>()
                });
            }
        }

        private static void AssignDriverEventFiles(IEnumerable<SuiteOperations.Events.DriverExecEvent> driverEvents, SuiteProjectConfig config, Func<string, Guid, string> getEventDir)
        {
            foreach (var driver in driverEvents)
            {
                var driverDir = getEventDir("Driver", driver.Id);
                if (Directory.Exists(driverDir))
                {
                    string[] infFiles = Directory.GetFiles(driverDir, "*.inf", SearchOption.AllDirectories);
                    string? infFile = infFiles.FirstOrDefault(f =>
                        !string.IsNullOrWhiteSpace(driver.InfName) &&
                        Path.GetFileName(f).Equals(driver.InfName, StringComparison.OrdinalIgnoreCase))
                        ?? infFiles.FirstOrDefault();
                    if (infFile != null) driver.InfPath = infFile;
                }
                config.DriverEvents.Add(new Driver
                {
                    Id = driver.Id,
                    Action = driver.Action,
                    InfPath = driver.InfPath,
                    InfName = driver.InfName,
                    IsPermanent = driver.IsPermanent,
                    Schedules = driver.Schedules?.Select(s => s.Clone()).ToList() ?? new List<Schedule>()
                });
            }
        }

        private static void AssignFontEventFiles(IEnumerable<SuiteOperations.Events.FontExecEvent> fontEvents, SuiteProjectConfig config, Func<string, Guid, string> getEventDir)
        {
            foreach (var font in fontEvents)
            {
                var fontDir = getEventDir("Font", font.Id);
                if (Directory.Exists(fontDir))
                {
                    // Installs are bundled flat into the event's folder, so point at the folder (or the single file in it)
                    string[] fontFiles = Directory.GetFiles(fontDir, "*", SearchOption.TopDirectoryOnly).Where(SystemFont.IsFontFile).ToArray();
                    font.FontPath = fontFiles.Length == 1 ? fontFiles[0] : fontDir;
                }
                config.FontEvents.Add(new SystemFont
                {
                    Id = font.Id,
                    Action = font.Action,
                    FontPath = font.FontPath,
                    FontFileName = font.FontFileName,
                    IsPermanent = font.IsPermanent,
                    Schedules = font.Schedules?.Select(s => s.Clone()).ToList() ?? new List<Schedule>()
                });
            }
        }

        private static async Task AssignExecutableEventFiles(IEnumerable<SuiteOperations.Events.ExecutableExecEvent> execEvents, SuiteProjectConfig config, Func<string, Guid, string> getEventDir)
        {
            foreach (var exe in execEvents)
            {
                var exeDir = getEventDir("Executable", exe.Id);
                FileSystemNode execRoot = new FileSystemNode("ExecRoot", new ObservableCollection<FileSystemNode>());
                if (Directory.Exists(exeDir))
                {
                    List<FileSystemNode> execNodes = await NodeFileSystem.GetNodesFromDirectoryAsync(exeDir, new Progress<NodeFileSystem.NodeProgress>(), CancellationToken.None);
                    execRoot.SubNodes = new ObservableCollection<FileSystemNode>(execNodes);
                }
                config.ExecutableEvents.Add(new Executable
                {
                    Id = exe.Id,
                    Command = ResolveRelativeFileVars(exe.Command?.Select(c => c.Clone()).ToList(), exeDir),
                    WorkingDIR = exe.WorkingDIR?.Select(w => w.Clone()).ToList(),
                    TreeNodes = new List<FileSystemNode> { execRoot },
                    ContinueOnError = exe.ContinueOnError,
                    ContinueOnNotFound = exe.ContinueOnNotFound,
                    SecureParams = exe.SecureParams,
                    Schedules = exe.Schedules?.Select(s => s.Clone()).ToList() ?? new List<Schedule>(),
                });
            }
        }

        private static void AssignExtensionEventFiles(IEnumerable<SuiteOperations.Events.BrowserExExecEvent> extEvents, SuiteProjectConfig config, Func<string, Guid, string> getEventDir)
        {
            foreach (var ext in extEvents)
            {
                var extDir = getEventDir("BrowserExt", ext.Id);
                var file = ExtractSingleFileFromDir(extDir);
                if (file != null) ext.ExtPath = file;
                config.ExtensionEvents.Add(new BrowserExt
                {
                    Id = ext.Id,
                    Action = ext.Action,
                    ExtensionId = ext.ExtensionId,
                    Browser = ext.Browser,
                    Source = ext.Source,
                    ExtPath = ext.ExtPath,
                    IsPermanent = ext.IsPermanent,
                    Schedules = ext.Schedules?.Select(s => s.Clone()).ToList() ?? new List<Schedule>()
                });
            }
        }

        private static void AssignFileEventFiles(IEnumerable<SuiteOperations.Events.FileExecEvent> fileEvents, SuiteProjectConfig config, Func<string, Guid, string> getEventDir)
        {
            foreach (var fileEvent in fileEvents)
            {
                List<VariableText>? sourcePath = fileEvent.SourcePath?.Select(v => v.Clone()).ToList();
                if (fileEvent.Action == FileSysIOAction.Deploy)
                {
                    string? fileDir = getEventDir("File", fileEvent.Id);
                    string? file = ExtractSingleFileFromDir(fileDir);
                    if (string.IsNullOrWhiteSpace(file)) throw new FileNotFoundException($"File cannot be found for FileEvent: {fileEvent.Id}");
                    sourcePath = new List<VariableText> { new LiteralText(file) };
                }
                config.FileEvents.Add(new FileIO
                {
                    Id = fileEvent.Id,
                    Action = fileEvent.Action,
                    FileSysIOType = fileEvent.FileSysIOType,
                    SourcePath = sourcePath,
                    DestinationPath = fileEvent.DestinationPath?.Select(v => v.Clone()).ToList(),
                    ReplaceExisting = fileEvent.ReplaceExisting,
                    DeleteOnlyIfEmpty = fileEvent.DeleteOnlyIfEmpty,
                    OverridePermissions = fileEvent.OverridePermissions,
                    Permissions = fileEvent.Permissions?.Select(p => p.Clone()).ToList(),
                    IsPermanent = fileEvent.IsPermanent,
                    Schedules = fileEvent.Schedules?.Select(s => s.Clone()).ToList() ?? new List<Schedule>()
                });
            }
        }

        private static async Task AssignPowerShellEventFiles(IEnumerable<SuiteOperations.Events.PowerShellExecEvent> psEvents, SuiteProjectConfig config, Func<string, Guid, string> getEventDir)
        {
            foreach (var psEvent in psEvents)
            {
                string psDir = getEventDir("PowerShell", psEvent.Id);
                string? file = ExtractSingleFileFromDir(psDir, "*.ps1");
                if (file != null) psEvent.ScriptPath = file;

                // Supporting files live in a "Support" subfolder (see SuiteBuilder.BuildAsync), flattened
                // directly beneath it — not nested under a "Support" node — so re-nesting it here would
                // double up the path on the next build and break the script's relative file lookups.
                ObservableCollection<FileSystemNode> supportingFiles = new ObservableCollection<FileSystemNode>();
                string supportDir = Path.Combine(psDir, "Support");
                if (Directory.Exists(supportDir))
                {
                    List<FileSystemNode> supportNodes = await NodeFileSystem.GetNodesFromDirectoryAsync(supportDir, new Progress<NodeFileSystem.NodeProgress>(), CancellationToken.None);
                    foreach (FileSystemNode node in supportNodes)
                    {
                        supportingFiles.Add(node);
                    }
                }

                config.PowerShellEvents.Add(new PowerShell
                {
                    Id = psEvent.Id,
                    ScriptName = psEvent.ScriptName,
                    ScriptDoc = psEvent.ScriptDoc,
                    ScriptPath = psEvent.ScriptPath,
                    ScriptArgs = psEvent.ScriptArgs,
                    SupportingFiles = supportingFiles,
                    Schedules = psEvent.Schedules?.Select(s => s.Clone()).ToList() ?? new List<Schedule>(),
                    Context = psEvent.Context,
                    LinkedPackageId = psEvent.LinkedPackageId,
                });
            }
        }

        private static void AssignRegistryEventFiles(IEnumerable<SuiteOperations.Events.RegExecEvent> regEvents, SuiteProjectConfig config, Func<string, Guid, string> getEventDir)
        {
            foreach (var regEvent in regEvents)
            {
                var regDir = getEventDir("Registry", regEvent.Id);
                var file = ExtractSingleFileFromDir(regDir);
                if (file != null)
                {
                    regEvent.RegFilePath = new Uri(file);
                }
                config.RegistryEvents.Add(new Registry
                {
                    Id = regEvent.Id,
                    Action = regEvent.Action,
                    KeyPath = regEvent.KeyPath,
                    RegFilePath = regEvent.RegFilePath,
                    PropertyType = regEvent.PropertyType,
                    PropertyName = regEvent.PropertyName,
                    PropertyValue = regEvent.PropertyValue,
                    Overwrite = regEvent.Overwrite,
                    IsPermanent = regEvent.IsPermanent,
                    Schedules = regEvent.Schedules?.Select(s => s.Clone()).ToList() ?? new List<Schedule>()
                });
            }
        }

        private static void CleanOutputFolder(string outputFolder)
        {
            if (string.IsNullOrWhiteSpace(outputFolder)) return;

            try
            {
                Directory.CreateDirectory(outputFolder);

                // Delete SuiteConfig.scfg at the root of the output folder (case-insensitive)
                string? scfgFile = Directory.EnumerateFiles(outputFolder, "*").FirstOrDefault(f =>
                    string.Equals(Path.GetFileName(f), "SuiteConfig.scfg", StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(scfgFile))
                {
                    try { File.Delete(scfgFile); } catch { }
                }

                // Named folders to remove if present at the root
                string[] foldersToDelete = { "Certificate", "Driver", "Executable", "File", "Font", "Package", "Popup" };
                foreach (string folderName in foldersToDelete)
                {
                    string? dir = Directory.EnumerateDirectories(outputFolder, "*").FirstOrDefault(d =>
                        string.Equals(Path.GetFileName(d), folderName, StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    {
                        try { Directory.Delete(dir, recursive: true); } catch { }
                    }
                }
            }
            catch
            {
                // Swallow any errors — cleanup failure shouldn't prevent importing in most cases
            }
        }
    }
}


