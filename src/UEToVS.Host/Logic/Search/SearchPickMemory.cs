using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UEToVS.Core.Query;

namespace UEToVS.Host.Logic.Search
{
    /// <summary>
    /// Search Everywhere remembers which result was opened for an input (IDEA does the same): the next time the same text
    /// is typed, that result goes first in its group. One pick per input, the <see cref="Capacity"/> most recent inputs.
    /// The input text itself is never stored, only a hash of it. Persisted as a small text file in
    /// &lt;solution&gt;/.vs/UEToVS/Search. Not thread-safe: use from the UI thread.
    /// </summary>
    public sealed class SearchPickMemory
    {
        /// <summary>Inputs remembered; the least recently picked one goes first.</summary>
        public const int Capacity = 500;

        /// <summary>Score added to the remembered row: above any name score, below a pasted full path (<see cref="SearchEverywhereModel.PathMatchBonus"/>).</summary>
        public const int Bonus = 20000;

        private readonly Dictionary<string, LinkedListNode<KeyValuePair<string, string>>> _map =
            new Dictionary<string, LinkedListNode<KeyValuePair<string, string>>>(StringComparer.Ordinal);
        private readonly LinkedList<KeyValuePair<string, string>> _order = new LinkedList<KeyValuePair<string, string>>(); // most recent first

        public int Count => _map.Count;

        /// <summary>True after a change that has not been saved yet.</summary>
        public bool IsDirty { get; private set; }

        /// <summary>
        /// Key of what was typed: the name pattern and its qualifier, case-insensitive, hashed (FNV-1a 64). Null for an
        /// input that has nothing to remember (empty, a prefix listing, ":120").
        /// </summary>
        public static string QueryKey(SearchQuery q)
        {
            if (q == null || q.IsEmpty || q.IsPrefixCommandListing || q.CurrentFileLine) return null;
            string text = (q.Container ?? string.Empty) + "\u001f" + (q.Pattern ?? string.Empty);
            ulong h = 14695981039346656037UL;
            foreach (char c in text.ToLowerInvariant())
            {
                h ^= c;
                h *= 1099511628211UL;
            }
            return h.ToString("x16", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// What a result row is, independent of line numbers (they move with every edit): kind + qualified name + file name
        /// for code, the path for a file, the object path for an asset. Null for rows that are not results.
        /// </summary>
        public static string RowKey(SearchRow row)
        {
            if (row == null) return null;
            switch (row.Kind)
            {
                case SearchRowKind.Type:
                case SearchRowKind.Symbol:
                    if (row.Symbol == null) return null;
                    return (row.Kind == SearchRowKind.Type ? "T|" : "S|") + (row.Symbol.Container ?? string.Empty) + "::" + (row.Symbol.Name ?? string.Empty) + "|" +
                           (row.FilePath == null ? string.Empty : Path.GetFileName(row.FilePath).ToLowerInvariant());
                case SearchRowKind.File:
                    return row.FilePath == null ? null : "F|" + row.FilePath.Replace('/', '\\').ToLowerInvariant();
                case SearchRowKind.Asset:
                    {
                        string path = row.Asset?.ObjectPath ?? row.Asset?.FilePath ?? row.FilePath;
                        return path == null ? null : "A|" + path.ToLowerInvariant();
                    }
                default:
                    return null;
            }
        }

        /// <summary>The user opened <paramref name="row"/> for the input <paramref name="queryKey"/>.</summary>
        public void Record(string queryKey, SearchRow row)
        {
            string rowKey = RowKey(row);
            if (queryKey == null || rowKey == null) return;
            Put(queryKey, rowKey, true);
            IsDirty = true;
        }

        public bool IsPicked(string queryKey, SearchRow row)
        {
            if (queryKey == null || !_map.TryGetValue(queryKey, out var node)) return false;
            return string.Equals(node.Value.Value, RowKey(row), StringComparison.Ordinal);
        }

        /// <summary>
        /// Adds <see cref="Bonus"/> to the remembered row of <paramref name="queryKey"/> and moves it to the front of its
        /// list (the other rows keep their order). Returns true when a row moved.
        /// </summary>
        public bool Apply(string queryKey, List<SearchRow> rows)
        {
            if (queryKey == null || rows == null || rows.Count == 0 || !_map.TryGetValue(queryKey, out var node)) return false;
            string want = node.Value.Value;
            for (int i = 0; i < rows.Count; i++)
            {
                if (!string.Equals(RowKey(rows[i]), want, StringComparison.Ordinal)) continue;
                var row = rows[i];
                row.Score += Bonus;
                rows.RemoveAt(i);
                rows.Insert(0, row);
                return true;
            }
            return false;
        }

        public void Clear()
        {
            _map.Clear();
            _order.Clear();
            IsDirty = false;
        }

        /// <summary>One "queryKey TAB rowKey" per line, most recent first. Malformed lines are skipped.</summary>
        public void Load(TextReader reader)
        {
            Clear();
            if (reader == null) return;
            string line;
            while ((line = reader.ReadLine()) != null && _map.Count < Capacity)
            {
                int tab = line.IndexOf('\t');
                if (tab <= 0 || tab == line.Length - 1) continue;
                Put(line.Substring(0, tab), line.Substring(tab + 1), false);
            }
        }

        public void Save(TextWriter writer)
        {
            if (writer == null) return;
            foreach (var e in _order) writer.WriteLine(e.Key + "\t" + e.Value);
            IsDirty = false;
        }

        private void Put(string queryKey, string rowKey, bool front)
        {
            if (_map.TryGetValue(queryKey, out var old))
            {
                if (!front) return; // loading: the first (most recent) line of a key wins
                _order.Remove(old);
            }
            var node = new LinkedListNode<KeyValuePair<string, string>>(new KeyValuePair<string, string>(queryKey, rowKey));
            if (front) _order.AddFirst(node);
            else _order.AddLast(node);
            _map[queryKey] = node;
            while (_map.Count > Capacity)
            {
                var last = _order.Last;
                _order.RemoveLast();
                _map.Remove(last.Value.Key);
            }
        }
    }
}
