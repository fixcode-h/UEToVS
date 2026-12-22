using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using UEToVS.Contracts;

namespace UEToVS.Engine.Index.Text
{
    /// <summary>A file that may contain the query: its contents still have to be scanned.</summary>
    public struct TextCandidate
    {
        public string Path;
        public ItemOrigin Origin;
        /// <summary>Changed since it was indexed (or not indexed yet): scanned whatever the query is.</summary>
        public bool Pending;
    }

    public sealed class TextIndexStats
    {
        public int Files { get; set; }
        public int Shards { get; set; }
        public int Dead { get; set; }
        public int Pending { get; set; }
        public long DiskBytes { get; set; }
    }

    /// <summary>
    /// The full-text index of a workspace: a folder of immutable shards (<see cref="TextShard"/>) plus the files that
    /// changed since and are not in a shard yet ("pending": every query scans them, so results are current without
    /// rewriting anything on each save). Nothing but the pending list and one bit per indexed file lives in memory.
    /// </summary>
    public sealed class TextIndex : IDisposable
    {
        public const string Extension = ".utx";
        /// <summary>Pairs (key, file) per shard: bounds the build buffer to about 32 MB.</summary>
        public const int PairsPerShard = 4 * 1024 * 1024;
        public const int FilesPerShard = 16384;

        private readonly object _gate = new object();
        private readonly string _dir;
        private TextShard[] _shards = Array.Empty<TextShard>();
        private readonly Dictionary<string, ItemOrigin> _pending = new Dictionary<string, ItemOrigin>(StringComparer.OrdinalIgnoreCase);
        private TextShardBuilder _builder = new TextShardBuilder();
        private readonly List<TextFileRecord> _building = new List<TextFileRecord>();
        private int _nextShard;
        private bool _disposed;

        public TextIndex(string directory)
        {
            _dir = directory;
            Directory.CreateDirectory(_dir);
            var shards = new List<TextShard>();
            foreach (string path in Directory.GetFiles(_dir, "*" + Extension).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    shards.Add(new TextShard(path));
                    if (int.TryParse(Path.GetFileNameWithoutExtension(path), out int n)) _nextShard = Math.Max(_nextShard, n + 1);
                }
                catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is UnauthorizedAccessException)
                {
                    TryDelete(path); // an older format or a half-written file: its files are indexed again
                    TryDelete(path + ".dead");
                }
            }
            foreach (string tmp in Directory.GetFiles(_dir, "*.tmp")) TryDelete(tmp);
            _shards = shards.ToArray();
        }

        public string Directory_ => _dir;

        private static void TryDelete(string path)
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public TextIndexStats Stats()
        {
            lock (_gate)
            {
                var s = new TextIndexStats { Shards = _shards.Length, Pending = _pending.Count };
                foreach (var sh in _shards)
                {
                    s.Files += sh.LiveCount;
                    s.Dead += sh.DeadCount;
                    s.DiskBytes += sh.DiskBytes;
                }
                return s;
            }
        }

        /// <summary>Is <paramref name="path"/> indexed with exactly this size and write time?</summary>
        public bool IsCurrent(string path, long size, long ticks)
        {
            ulong hash = TextShard.PathHash(path);
            lock (_gate)
            {
                foreach (var sh in _shards)
                {
                    int id = sh.Find(path, hash);
                    if (id < 0 || sh.IsDead(id)) continue;
                    var f = sh.File_(id);
                    if (f.Size == size && f.Ticks == ticks) return true;
                }
                return false;
            }
        }

        /// <summary>The file changed or went away: its indexed copy no longer counts.</summary>
        public bool Invalidate(string path)
        {
            ulong hash = TextShard.PathHash(path);
            lock (_gate)
            {
                bool any = _pending.Remove(path);
                foreach (var sh in _shards)
                {
                    int id = sh.Find(path, hash);
                    if (id >= 0 && sh.Kill(id)) any = true;
                }
                return any;
            }
        }

        /// <summary>The file changed and still exists: scanned by every query until it is in a shard again.</summary>
        public void MarkPending(string path, ItemOrigin origin)
        {
            lock (_gate)
            {
                Invalidate(path);
                _pending[path] = origin;
            }
        }

        public int PendingCount
        {
            get { lock (_gate) return _pending.Count; }
        }

        public List<TextCandidate> PendingFiles()
        {
            lock (_gate) return _pending.Select(p => new TextCandidate { Path = p.Key, Origin = p.Value, Pending = true }).ToList();
        }

        /// <summary>Drops every indexed file <paramref name="keep"/> rejects (deleted, out of scope). Returns how many.</summary>
        public int RemoveWhere(Func<TextFileRecord, bool> keep, CancellationToken ct = default)
        {
            int removed = 0;
            TextShard[] shards;
            lock (_gate) shards = _shards;
            foreach (var sh in shards)
            {
                for (int id = 0; id < sh.FileCount; id++)
                {
                    if ((id & 255) == 0) ct.ThrowIfCancellationRequested();
                    if (sh.IsDead(id)) continue;
                    var f = sh.File_(id);
                    if (keep(f)) continue;
                    lock (_gate)
                        if (sh.Kill(id)) removed++;
                }
            }
            lock (_gate)
            {
                foreach (string path in _pending.Keys.ToList())
                    if (!keep(new TextFileRecord { Path = path, Origin = _pending[path], Size = -1, Ticks = -1 }) && _pending.Remove(path)) removed++;
            }
            return removed;
        }

        /// <summary>
        /// Shards that are mostly dead are deleted; the files still alive in them are returned to be indexed again.
        /// </summary>
        public List<TextFileRecord> DropWornShards(double deadRatio = 0.5)
        {
            var again = new List<TextFileRecord>();
            lock (_gate)
            {
                var keep = new List<TextShard>();
                foreach (var sh in _shards)
                {
                    if (sh.FileCount > 0 && sh.DeadCount < sh.FileCount * deadRatio)
                    {
                        keep.Add(sh);
                        continue;
                    }
                    for (int id = 0; id < sh.FileCount; id++)
                        if (!sh.IsDead(id)) again.Add(sh.File_(id));
                    sh.Dispose();
                    TryDelete(sh.FilePath);
                    TryDelete(sh.FilePath + ".dead");
                }
                _shards = keep.ToArray();
            }
            return again;
        }

        /// <summary>Adds an indexed file; a shard is written whenever enough have come together.</summary>
        public void Add(TextFileRecord file, int[] keys)
        {
            lock (_gate)
            {
                if (_disposed) return;
                _builder.Add(file, keys);
                _building.Add(file);
                if (_builder.PairCount >= PairsPerShard || _builder.FileCount >= FilesPerShard) FlushLocked();
            }
        }

        /// <summary>Writes what <see cref="Add"/> collected as a shard and saves the dead bits.</summary>
        public void Flush()
        {
            lock (_gate)
            {
                if (_disposed) return;
                FlushLocked();
                foreach (var sh in _shards) sh.SaveDead();
            }
        }

        private void FlushLocked()
        {
            if (_builder.FileCount == 0) return;
            string path = Path.Combine(_dir, (_nextShard++).ToString("D6") + Extension);
            _builder.Write(path);
            var shard = new TextShard(path);
            // the copies in the new shard replace older ones and whatever was pending under these paths
            foreach (var f in _building)
            {
                ulong hash = TextShard.PathHash(f.Path);
                foreach (var sh in _shards)
                {
                    int id = sh.Find(f.Path, hash);
                    if (id >= 0) sh.Kill(id);
                }
                _pending.Remove(f.Path);
            }
            _building.Clear();
            var list = new List<TextShard>(_shards) { shard };
            _shards = list.ToArray();
        }

        /// <summary>
        /// The files that can contain <paramref name="query"/>: those whose keys all match, plus the pending ones.
        /// Null when the query is too short to narrow anything down (fewer than two characters).
        /// </summary>
        public List<TextCandidate> Candidates(string query, CancellationToken ct = default)
        {
            if (query == null || query.Length < 2) return null;
            var keys = Trigrams.OfQuery(query);
            var result = new List<TextCandidate>();
            lock (_gate)
            {
                if (_disposed) return result;
                foreach (var sh in _shards)
                {
                    ct.ThrowIfCancellationRequested();
                    var ids = keys.Length > 0 ? sh.Intersect(keys) : sh.Union(Trigrams.PrefixOfPair(query), 256);
                    foreach (int id in ids)
                    {
                        var f = sh.File_(id);
                        result.Add(new TextCandidate { Path = f.Path, Origin = f.Origin });
                    }
                }
                foreach (var p in _pending) result.Add(new TextCandidate { Path = p.Key, Origin = p.Value, Pending = true });
            }
            return result;
        }

        /// <summary>Deletes everything (the "rebuild" button).</summary>
        public void Clear()
        {
            lock (_gate)
            {
                foreach (var sh in _shards)
                {
                    sh.Dispose();
                    TryDelete(sh.FilePath);
                    TryDelete(sh.FilePath + ".dead");
                }
                _shards = Array.Empty<TextShard>();
                _pending.Clear();
                _building.Clear();
                _builder = new TextShardBuilder();
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                foreach (var sh in _shards)
                {
                    try { sh.SaveDead(); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    sh.Dispose();
                }
                _shards = Array.Empty<TextShard>();
            }
        }
    }
}
