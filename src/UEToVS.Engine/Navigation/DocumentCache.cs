using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using UEToVS.Core.Diagnostics;
using UEToVS.Engine.Indexing;

namespace UEToVS.Engine.Navigation
{
    /// <summary>
    /// Bounded LRU of parsed documents. Editor buffers are keyed by (path, TextVersion); files on disk by
    /// (path, mtime, length), so a save invalidates them. Both an entry count and a byte budget apply.
    /// Thread-safe; parsing happens outside the lock (two threads may parse the same file once each).
    /// </summary>
    public sealed class DocumentCache
    {
        private static readonly Logger L = Log.For("Nav");

        private readonly object _gate = new object();
        private readonly Dictionary<string, LinkedListNode<Entry>> _map = new Dictionary<string, LinkedListNode<Entry>>(StringComparer.OrdinalIgnoreCase);
        private readonly LinkedList<Entry> _lru = new LinkedList<Entry>();
        private long _bytes;
        private long _hits, _misses;

        public DocumentCache(int maxEntries = 96, long maxBytes = 96L * 1024 * 1024)
        {
            MaxEntries = Math.Max(4, maxEntries);
            MaxBytes = Math.Max(1024 * 1024, maxBytes);
        }

        public int MaxEntries { get; }
        public long MaxBytes { get; }

        public int Count
        {
            get { lock (_gate) return _map.Count; }
        }

        public long Bytes
        {
            get { lock (_gate) return _bytes; }
        }

        /// <summary>Unsaved editor text that replaces the file on disk (set by the engine host; null in tests / offline tools).</summary>
        public UnsavedBuffers Buffers { get; set; }

        public long Hits => Interlocked.Read(ref _hits);
        public long Misses => Interlocked.Read(ref _misses);

        /// <summary>
        /// Bumped whenever a document leaves the cache (evicted, replaced by a newer parse, cleared). Caches built on top of
        /// cached documents (<see cref="UEToVS.Engine.IntelliSense.MemberTableCache"/>) compare it to know when to drop
        /// entries that still point at documents the LRU already let go: otherwise they keep those parses alive and the
        /// byte budget here bounds nothing (v0.12.1: thousands of headers were retained through member tables).
        /// </summary>
        public long Generation => Interlocked.Read(ref _generation);
        private long _generation;

        /// <summary>The cached parse of <paramref name="path"/> without checking the file or parsing it; null when not cached.</summary>
        public DocumentModel Peek(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            lock (_gate) return _map.TryGetValue(path, out var node) ? node.Value.Doc : null;
        }

        private sealed class Entry
        {
            public string Key;
            public string Stamp;
            public DocumentModel Doc;
        }

        /// <summary>Document for an editor buffer (text != null) or the file on disk; null when the file cannot be read.</summary>
        public DocumentModel Get(string path, string text, long textVersion)
        {
            if (string.IsNullOrEmpty(path)) path = "<buffer>";
            if (text != null)
            {
                string stamp = "b:" + (textVersion != 0 ? textVersion.ToString() : "h" + text.Length + ":" + StableHash(text));
                return GetOrAdd(path, stamp, () => DocumentModel.Parse(path, textVersion, text));
            }
            return GetFile(path);
        }

        /// <summary>Document for a file on disk, re-parsed when its mtime or length changes; the unsaved editor text instead while there is one.</summary>
        public DocumentModel GetFile(string path)
        {
            if (Buffers != null && Buffers.TryGet(path, out var buffer))
                return GetOrAdd(path, "u:" + buffer.Version, () => DocumentModel.Parse(path, buffer.Version, buffer.Bytes));
            FileInfo fi;
            try
            {
                fi = new FileInfo(path);
                if (!fi.Exists) return null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            {
                return null;
            }
            long ticks = fi.LastWriteTimeUtc.Ticks;
            string fileStamp = "f:" + ticks + ":" + fi.Length;
            return GetOrAdd(path, fileStamp, () =>
            {
                try
                {
                    return DocumentModel.Parse(path, ticks, File.ReadAllBytes(path));
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    L.Warn("nav.read_failed", "Could not read file for navigation", ex, ("path", path));
                    return null;
                }
            });
        }

        private DocumentModel GetOrAdd(string path, string stamp, Func<DocumentModel> parse)
        {
            lock (_gate)
            {
                if (_map.TryGetValue(path, out var node) && node.Value.Stamp == stamp)
                {
                    _lru.Remove(node);
                    _lru.AddFirst(node);
                    Interlocked.Increment(ref _hits);
                    return node.Value.Doc;
                }
            }
            Interlocked.Increment(ref _misses);
            var doc = parse();
            if (doc == null) return null;
            lock (_gate)
            {
                if (_map.TryGetValue(path, out var old))
                {
                    _lru.Remove(old);
                    _bytes -= old.Value.Doc.ApproxBytes;
                    _map.Remove(path);
                    _generation++;
                }
                var node = _lru.AddFirst(new Entry { Key = path, Stamp = stamp, Doc = doc });
                _map[path] = node;
                _bytes += doc.ApproxBytes;
                while ((_map.Count > MaxEntries || _bytes > MaxBytes) && _lru.Count > 1)
                {
                    var last = _lru.Last;
                    _lru.RemoveLast();
                    _map.Remove(last.Value.Key);
                    _bytes -= last.Value.Doc.ApproxBytes;
                    _generation++;
                }
            }
            return doc;
        }

        public void Clear()
        {
            lock (_gate)
            {
                _map.Clear();
                _lru.Clear();
                _bytes = 0;
                _generation++;
            }
        }

        private static ulong StableHash(string s)
        {
            ulong h = 14695981039346656037UL;
            foreach (char c in s)
            {
                h ^= c;
                h *= 1099511628211UL;
            }
            return h;
        }
    }
}
