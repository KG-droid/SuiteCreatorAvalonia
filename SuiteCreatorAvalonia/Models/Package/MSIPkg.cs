using SuiteCreatorAvalonia.Models.Common;
using SuiteCreatorAvalonia.Models.Common.TreeNodes;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;

namespace SuiteCreatorAvalonia.Models.Package
{
    public partial class MSIPkg : MSI
    {
        public string? MSIPath { get; set; }
        public string? TransformsPath { get; set; }
        public string? PatchPath { get; set; }
        public bool IncludeAdjacentFiles { get; set; }

        protected MSIPkg(MSIPkg source) : base(source)
        {
            MSIPath = source.MSIPath;
            TransformsPath = source.TransformsPath;
            PatchPath = source.PatchPath;
            IncludeAdjacentFiles = source.IncludeAdjacentFiles;
        }

        public MSIPkg() : base() {}

        public override MSIPkg Clone()
        {
            return new MSIPkg(this);
        }

        public override void UpdateFrom(Stage stage)
        {
            base.UpdateFrom(stage); 
            if (stage is MSIPkg msi)
            {
                MSIPath = msi.MSIPath;
                TransformsPath = msi.TransformsPath;
                PatchPath = msi.PatchPath;
                IncludeAdjacentFiles = msi.IncludeAdjacentFiles;
            }
        }

        /// <summary>
        /// The files and folders next to the MSI, other than the MSI, transforms and patch themselves. These are what
        /// gets bundled alongside it when <see cref="IncludeAdjacentFiles"/> is on.
        /// </summary>
        public List<FileSystemNode> GetAdjacentNodes()
        {
            string? sourceDir = Path.GetDirectoryName(MSIPath);
            if (string.IsNullOrWhiteSpace(sourceDir) || !Directory.Exists(sourceDir)) return new List<FileSystemNode>();

            string?[] ownFileNames = { Path.GetFileName(MSIPath), Path.GetFileName(TransformsPath), Path.GetFileName(PatchPath) };
            // An imported suite has its rollback MSI in a Rollback folder next to this one. It's bundled as the rollback.
            string rollbackDir = Path.Combine(sourceDir, "Rollback");
            bool isRollbackDirOurs = Rollback is MSIPkg rollback
                && string.Equals(Path.GetDirectoryName(rollback.MSIPath), rollbackDir, StringComparison.OrdinalIgnoreCase);

            return GetNodes(new DirectoryInfo(sourceDir))
                .Where(n => n.IsFile
                    ? !ownFileNames.Contains(n.Name, StringComparer.OrdinalIgnoreCase)
                    : !(isRollbackDirOurs && string.Equals(n.FullPath, rollbackDir, StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }

        private static List<FileSystemNode> GetNodes(DirectoryInfo directory)
        {
            const FileAttributes hiddenSystem = FileAttributes.Hidden | FileAttributes.System;
            List<FileSystemNode> nodes = directory.GetDirectories()
                // Not links, which could loop, or Windows' own folders at the root of a drive (e.g. the recycle bin)
                .Where(d => d.LinkTarget == null && (d.Attributes & hiddenSystem) != hiddenSystem)
                .Select(d => new FileSystemNode(d.FullName, new ObservableCollection<FileSystemNode>(GetNodes(d))))
                .ToList();
            nodes.AddRange(directory.GetFiles().Select(f => new FileSystemNode(f.FullName)));
            return nodes;
        }

        public override string? Validate()
        {
            if (string.IsNullOrWhiteSpace(MSIPath))
            {
                return "An MSI Path is required.";
            }
            if (!string.IsNullOrWhiteSpace(TransformsPath) && !File.Exists(TransformsPath))
            {
                return "Specified Transforms does not exist.";
            }
            if (!File.Exists(MSIPath))
            {
                return "The specified MSI file does not exist.";
            }
            if (!string.IsNullOrWhiteSpace(PatchPath) && !File.Exists(PatchPath))
            {
                return "The specified patch file does not exist.";
            }
            return base.Validate();
        }
    }
}
