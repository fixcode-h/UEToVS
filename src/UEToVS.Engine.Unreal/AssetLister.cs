using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using UEToVS.Contracts;

namespace UEToVS.Engine.Unreal
{
    /// <summary>Lists .uasset / .umap files under content roots and maps them to UE object paths.</summary>
    public static class AssetLister
    {
        /// <summary>
        /// One-file-per-actor folders of World Partition levels: thousands of hashed names, never useful in search.
        /// </summary>
        private static readonly HashSet<string> SkippedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "__ExternalActors__", "__ExternalObjects__",
        };

        public static bool IsAsset(string path) =>
            path.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".umap", StringComparison.OrdinalIgnoreCase);

        /// <summary>Asset that belongs in the index: right extension and not inside a skipped folder (e.g. __ExternalActors__).</summary>
        public static bool IsIndexedAsset(string path)
        {
            if (!IsAsset(path)) return false;
            foreach (var part in path.Split('/', '\\'))
                if (SkippedDirectories.Contains(part)) return false;
            return true;
        }

        public static List<AssetItem> List(IEnumerable<IndexRoot> contentRoots, int maxParallelism = 0, CancellationToken ct = default)
        {
            var bag = new ConcurrentBag<AssetItem>();
            Walk(contentRoots, (file, packageDir, root) => bag.Add(Create(file, root)), maxParallelism, ct);
            return bag.OrderBy(a => a.ObjectPath, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>
        /// Calls <paramref name="onAsset"/> (concurrently, from the walker threads) for every asset under the content roots
        /// with its package folder ("/Game/Characters", built once per directory and shared by its files). v0.12.1: the
        /// engine fills its asset table from here without first building (and sorting) a full <see cref="AssetItem"/> list:
        /// for ~1M assets that list with its object paths was several hundred MB at startup and the sort took seconds.
        /// </summary>
        public static int Walk(IEnumerable<IndexRoot> contentRoots, Action<string, string, IndexRoot> onAsset, int maxParallelism = 0, CancellationToken ct = default)
        {
            int count = 0;
            var seeds = contentRoots.Where(r => r.Kind == RootKind.Content && Directory.Exists(r.Path)).Select(r => (Dir: r.Path, Root: r)).ToList();
            ParallelDirectoryWalk.Run(seeds, item =>
            {
                FileSystemInfo[] entries;
                try { entries = new DirectoryInfo(item.Dir).GetFileSystemInfos(); }
                catch (Exception) { return Array.Empty<(string, IndexRoot)>(); }
                List<(string, IndexRoot)> subs = null;
                string packageDir = null;
                foreach (var e in entries)
                {
                    if (e is DirectoryInfo d)
                    {
                        if (SkippedDirectories.Contains(d.Name) || d.Name.StartsWith(".", StringComparison.Ordinal) || (d.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        (subs ??= new List<(string, IndexRoot)>()).Add((d.FullName, item.Root));
                    }
                    else if (IsAsset(e.Name))
                    {
                        string file = e.FullName;
                        packageDir ??= PackageDir(item.Root.ContentMount, item.Root.Path, Path.GetDirectoryName(file));
                        onAsset(file, packageDir, item.Root);
                        Interlocked.Increment(ref count);
                    }
                }
                return (IEnumerable<(string, IndexRoot)>)subs ?? Array.Empty<(string, IndexRoot)>();
            }, maxParallelism, ct);
            return count;
        }

        /// <summary>"/Game/Characters" for the folder Content/Characters mounted at /Game (the object path without "/Name.Name").</summary>
        public static string PackageDir(string mount, string contentRoot, string directory)
        {
            string rel = Path.GetRelativePath(contentRoot, directory).Replace('\\', '/');
            return (mount ?? "/Game").TrimEnd('/') + (rel == "." ? "" : "/" + rel);
        }

        public static AssetItem Create(string file, IndexRoot root)
        {
            string name = Path.GetFileNameWithoutExtension(file);
            return new AssetItem
            {
                Name = name,
                FilePath = file,
                ObjectPath = ObjectPath(root.ContentMount, root.Path, file),
                ClassName = file.EndsWith(".umap", StringComparison.OrdinalIgnoreCase) ? "World" : null,
                Origin = root.Origin,
            };
        }

        /// <summary>"/Game/Characters/BP_Hero.BP_Hero" for Content/Characters/BP_Hero.uasset mounted at /Game.</summary>
        public static string ObjectPath(string mount, string contentRoot, string file)
        {
            string name = Path.GetFileNameWithoutExtension(file);
            return PackageDir(mount, contentRoot, Path.GetDirectoryName(file)) + "/" + name + "." + name;
        }
    }
}
