using SuiteCreatorAvalonia.Models.Common.TreeNodes;
using SuiteCreatorAvalonia.Tools;
using System;
using System.Collections.Generic;
using System.Linq;

namespace SuiteCreatorAvalonia.Models.Package
{
    /// <summary>A package whose files a PowerShell script can be linked to.</summary>
    public class LinkablePackage
    {
        public Guid Id { get; }
        public string Name { get; }
        public string TypeLabel { get; }

        /// <summary>The files and folders at the root of the package.</summary>
        public IReadOnlyList<FileSystemNode> Files => _files.Value;

        private readonly Lazy<IReadOnlyList<FileSystemNode>> _files;

        /// <summary>For a package with a file tree, whose first node is the package root itself rather than a folder in the built suite.</summary>
        public LinkablePackage(Guid id, string? name, string typeLabel, IEnumerable<FileSystemNode>? packageTree)
            : this(id, name, typeLabel, () => packageTree?.FirstOrDefault()?.SubNodes?.ToList() ?? new List<FileSystemNode>())
        {
        }

        /// <summary>For a package whose files are read from disk, which is put off until they are needed.</summary>
        public LinkablePackage(Guid id, string? name, string typeLabel, Func<List<FileSystemNode>> getFiles)
        {
            Id = id;
            Name = string.IsNullOrWhiteSpace(name) ? "(Unnamed Package)" : name;
            TypeLabel = typeLabel;
            _files = new Lazy<IReadOnlyList<FileSystemNode>>(getFiles);
        }

        /// <summary>The path of a file or folder relative to the package's folder on the target device, or null if it isn't in this package.</summary>
        public string? GetRelativePath(FileSystemNode node)
        {
            return FileNodePath.Find(Files, n => ReferenceEquals(n, node));
        }
    }
}
