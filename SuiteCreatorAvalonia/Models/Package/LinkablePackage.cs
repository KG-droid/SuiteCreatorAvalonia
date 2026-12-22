using SuiteCreatorAvalonia.Models.Common.TreeNodes;
using System;
using System.Collections.Generic;
using System.IO;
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
        public IReadOnlyList<FileSystemNode> Files { get; }

        public LinkablePackage(Guid id, string? name, string typeLabel, IEnumerable<FileSystemNode>? packageFiles)
        {
            Id = id;
            Name = string.IsNullOrWhiteSpace(name) ? "(Unnamed Package)" : name;
            TypeLabel = typeLabel;
            // The first node is the package root itself, which isn't a folder in the built suite.
            Files = packageFiles?.FirstOrDefault()?.SubNodes?.ToList() ?? new List<FileSystemNode>();
        }

        /// <summary>The path of a file or folder relative to the package's folder on the target device, or null if it isn't in this package.</summary>
        public string? GetRelativePath(FileSystemNode node)
        {
            return FindRelativePath(Files, node);
        }

        private static string? FindRelativePath(IEnumerable<FileSystemNode> nodes, FileSystemNode target)
        {
            foreach (FileSystemNode node in nodes)
            {
                string name = node.Name ?? string.Empty;
                if (ReferenceEquals(node, target)) return name;
                if (node.SubNodes == null) continue;
                string? subPath = FindRelativePath(node.SubNodes, target);
                if (subPath != null) return Path.Combine(name, subPath);
            }
            return null;
        }
    }
}
