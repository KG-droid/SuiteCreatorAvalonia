using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SuiteCreatorAvalonia.Services
{
    /// <summary>Per-user list of recently opened/saved project files, newest first.</summary>
    public static class RecentProjects
    {
        private const int MaxEntries = 10;
        private static readonly string FilePath = Path.Combine(AppSettingsControl.AppLocalAppDataPath, "RecentProjects.json");

        public static List<string> Get()
        {
            try
            {
                if (File.Exists(FilePath))
                    return JsonConvert.DeserializeObject<List<string>>(File.ReadAllText(FilePath)) ?? new();
            }
            catch (Exception ex)
            {
                AppLog.Warning($"Failed to read recent projects: {ex.Message}", "Settings");
            }
            return new();
        }

        public static void Add(string projectPath)
        {
            string fullPath = Path.GetFullPath(projectPath);
            List<string> entries = Get();
            entries.RemoveAll(p => string.Equals(p, fullPath, StringComparison.OrdinalIgnoreCase));
            entries.Insert(0, fullPath);
            Save(entries.Take(MaxEntries));
        }

        public static void Remove(string projectPath)
        {
            List<string> entries = Get();
            entries.RemoveAll(p => string.Equals(p, projectPath, StringComparison.OrdinalIgnoreCase));
            Save(entries);
        }

        public static void Clear() => Save(Enumerable.Empty<string>());

        private static void Save(IEnumerable<string> entries)
        {
            try
            {
                Directory.CreateDirectory(AppSettingsControl.AppLocalAppDataPath);
                File.WriteAllText(FilePath, JsonConvert.SerializeObject(entries, Formatting.Indented));
            }
            catch (Exception ex)
            {
                AppLog.Warning($"Failed to save recent projects: {ex.Message}", "Settings");
            }
        }
    }
}
