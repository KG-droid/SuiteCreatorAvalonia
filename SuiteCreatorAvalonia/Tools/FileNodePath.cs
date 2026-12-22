using SuiteCreatorAvalonia.Models.Common.TreeNodes;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SuiteCreatorAvalonia.Tools
{
    /// <summary>Works out where a file in a package or event's file tree ends up, relative to its folder in the built suite.</summary>
    internal static class FileNodePath
    {
        /// <summary>The relative path of the first node that matches, or null if there isn't one.</summary>
        public static string? Find(IEnumerable<FileSystemNode>? nodes, Func<FileSystemNode, bool> match)
        {
            if (nodes == null) return null;
            foreach (FileSystemNode node in nodes)
            {
                string name = node.Name ?? string.Empty;
                if (match(node)) return name;
                string? subPath = Find(node.SubNodes, match);
                if (subPath != null) return Path.Combine(name, subPath);
            }
            return null;
        }

        /// <summary>
        /// The bundled path of a picked file, given its path on this machine and the tree it was picked from (whose
        /// first node is the root, not a folder in the suite). Falls back to the file's name if it isn't in the tree.
        /// </summary>
        public static string? GetBundledPath(string? fullPath, IEnumerable<FileSystemNode>? tree)
        {
            if (string.IsNullOrWhiteSpace(fullPath)) return null;
            return Find(tree?.FirstOrDefault()?.SubNodes, n => n.IsFile && string.Equals(n.FullPath, fullPath, StringComparison.OrdinalIgnoreCase))
                ?? Path.GetFileName(fullPath);
        }
    }
}
