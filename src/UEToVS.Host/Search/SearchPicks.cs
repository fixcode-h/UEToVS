using System;
using System.IO;
using UEToVS.Core.Diagnostics;
using UEToVS.Core.Storage;
using UEToVS.Host.Logic.Search;

namespace UEToVS.Host.Search
{
    /// <summary>
    /// The <see cref="SearchPickMemory"/> of the open solution: loaded from &lt;solution&gt;/.vs/UEToVS/Search/picks.txt the
    /// first time Search Everywhere asks, written back after every pick (a few KB). UI thread only.
    /// </summary>
    internal static class SearchPicks
    {
        private static readonly Logger L = Log.For("Search");
        private static readonly SearchPickMemory Memory = new SearchPickMemory();
        private static string _solutionDir;
        private static string _file;

        /// <summary>The memory of <paramref name="solutionDir"/> (empty and not persisted without a solution).</summary>
        public static SearchPickMemory For(string solutionDir)
        {
            if (string.Equals(solutionDir, _solutionDir, StringComparison.OrdinalIgnoreCase)) return Memory;
            _solutionDir = solutionDir;
            _file = null;
            Memory.Clear();
            if (string.IsNullOrEmpty(solutionDir)) return Memory;
            try
            {
                _file = Path.Combine(StoragePaths.ForSolution(solutionDir).Root, "Search", "picks.txt");
                if (File.Exists(_file))
                    using (var r = new StreamReader(_file)) Memory.Load(r);
                L.Info("search.picks.loaded", null, ("count", Memory.Count));
            }
            catch (Exception ex)
            {
                L.Warn("search.picks.load.failed", "Cannot read the remembered search picks", ex);
            }
            return Memory;
        }

        /// <summary>Remembers that <paramref name="row"/> was opened for the input with <paramref name="queryKey"/>. Never throws.</summary>
        public static void Record(string solutionDir, string queryKey, SearchRow row)
        {
            var memory = For(solutionDir);
            memory.Record(queryKey, row);
            if (!memory.IsDirty || _file == null) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_file));
                using (var w = new StreamWriter(_file, false)) memory.Save(w);
            }
            catch (Exception ex)
            {
                L.Warn("search.picks.save.failed", "Cannot write the remembered search picks", ex);
            }
        }
    }
}
