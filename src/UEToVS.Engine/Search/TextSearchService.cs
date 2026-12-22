using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UEToVS.Contracts;
using UEToVS.Core.Diagnostics;
using UEToVS.Core.Text;
using UEToVS.Engine.Index.Text;
using UEToVS.Engine.Indexing;
using UEToVS.Engine.Unreal;
using UEToVS.Engine.Vfs;

namespace UEToVS.Engine.Search
{
    /// <summary>
    /// v0.13.0 full-text search (the "Text" tab of Search Everywhere). Keeps a <see cref="TextIndex"/> of every listed
    /// source file next to the symbol index and answers "which lines contain this text": the index names the files
    /// that can contain it, their contents are then scanned.
    ///
    /// Built after the symbol index is ready, on its own low-priority threads that follow the C++ indexing throttle
    /// (thread count, pause, build policy), so opening a solution is not slower than before. A saved file is scanned by
    /// every query until the next sync puts it into a shard; unsaved editor text is read instead of the disk.
    /// </summary>
    public sealed class TextSearchService : IDisposable
    {
        private static readonly Logger L = Log.For("TextIndex");
        public const string FolderName = "TextIndex";
        /// <summary>Changed files scanned by every query before a sync indexes them.</summary>
        public const int SyncAfterPending = 200;
        /// <summary>Files of a sync that stay searchable (as pending) while it runs; above this the run counts as a build.</summary>
        public const int KeepSearchableBelow = 2000;

        private readonly IndexOrchestrator _index;
        private readonly string _dir;
        private readonly CancellationToken _shutdown;
        private readonly object _gate = new object();
        private TextIndex _text;
        private CancellationTokenSource _cts;
        private Task _sync = Task.CompletedTask;
        private bool _syncAgain, _rebuildNext;
        private volatile bool _enabled, _includeEngine = true, _building, _synced;
        private IndexPhase _lastPhase;
        private int _done, _total;

        public TextSearchService(IndexOrchestrator index, string directory, CancellationToken shutdown)
        {
            _index = index;
            _dir = directory;
            _shutdown = shutdown;
            _index.StatusChanged += OnIndexStatus;
        }

        public bool Enabled => _enabled;
        public bool IncludeEngine => _includeEngine;

        /// <summary>The running sync (completed when none): tests and the CLI wait on it.</summary>
        public Task SyncTask
        {
            get { lock (_gate) return _sync; }
        }

        /// <summary>The switches from the settings window. Off: stops, closes and deletes the index.</summary>
        public void Configure(bool enabled, bool includeEngine)
        {
            bool sync = false;
            Task stop = null;
            lock (_gate)
            {
                if (enabled == _enabled && includeEngine == _includeEngine) return;
                bool scopeChanged = includeEngine != _includeEngine;
                _includeEngine = includeEngine;
                if (enabled && !_enabled)
                {
                    _enabled = true;
                    _cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown);
                    sync = true;
                }
                else if (!enabled && _enabled)
                {
                    _enabled = false;
                    _cts?.Cancel();
                    stop = _sync;
                }
                else if (scopeChanged) sync = true;
                L.Info("text.configure", null, ("enabled", enabled), ("includeEngine", includeEngine));
            }
            if (stop != null)
            {
                // outside the lock: the running sync takes it
                try { stop.Wait(TimeSpan.FromSeconds(10)); }
                catch (AggregateException) { }
                lock (_gate)
                {
                    _text?.Dispose();
                    _text = null;
                    _synced = false;
                    _building = false;
                    if (!_enabled) DeleteFolder();
                }
            }
            if (sync) RequestSync("settings");
        }

        private void DeleteFolder()
        {
            try
            {
                if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
            }
            catch (IOException ex) { L.Warn("text.delete.failed", "Could not delete the full-text index", ex); }
            catch (UnauthorizedAccessException ex) { L.Warn("text.delete.failed", "Could not delete the full-text index", ex); }
        }

        private void OnIndexStatus()
        {
            var phase = _index.Phase;
            bool becameReady;
            lock (_gate)
            {
                becameReady = phase == IndexPhase.Ready && _lastPhase != IndexPhase.Ready;
                _lastPhase = phase;
            }
            if (becameReady) RequestSync("indexReady");
        }

        /// <summary>Brings the index in line with the file table (in the background). <paramref name="rebuild"/>: from nothing.</summary>
        public void RequestSync(string reason, bool rebuild = false)
        {
            lock (_gate)
            {
                if (!_enabled) return;
                if (rebuild) _rebuildNext = true;
                if (!_sync.IsCompleted)
                {
                    _syncAgain = true;
                    return;
                }
                var ct = _cts.Token;
                _sync = Task.Run(() => SyncLoop(reason, ct));
            }
        }

        private void SyncLoop(string reason, CancellationToken ct)
        {
            while (true)
            {
                bool rebuild = false;
                // while the symbol index runs there is no file table to follow: its "ready" starts the next sync
                bool ready = _index.Phase == IndexPhase.Ready;
                lock (_gate)
                {
                    _syncAgain = false;
                    if (ready)
                    {
                        rebuild = _rebuildNext;
                        _rebuildNext = false;
                    }
                }
                try
                {
                    if (ready) Sync(reason, rebuild, ct);
                }
                catch (OperationCanceledException) { _building = false; return; }
                catch (ObjectDisposedException) { _building = false; return; }
                catch (Exception ex)
                {
                    _building = false;
                    L.Error("text.sync.failed", "Full-text index sync failed", ex);
                }
                lock (_gate)
                {
                    if (!_syncAgain || ct.IsCancellationRequested) return;
                }
                reason = "again";
            }
        }

        private TextIndex Open()
        {
            lock (_gate)
            {
                if (!_enabled) return null;
                return _text ??= new TextIndex(_dir);
            }
        }

        private bool InScope(ListedFile f) =>
            f != null && f.Size <= IndexOrchestrator.MaxParseBytes && (_includeEngine || InMemorySymbolIndex.IsProject(f.Origin));

        private bool Wanted(string path) => _index.Files.TryGet(path, out var e) && InScope(e.File);

        private void Sync(string reason, bool rebuild, CancellationToken ct)
        {
            var text = Open();
            if (text == null) return;
            var sw = Stopwatch.StartNew();
            if (rebuild) text.Clear();
            int removed = text.RemoveWhere(f => Wanted(f.Path), ct);
            int worn = text.DropWornShards().Count;

            var todo = new List<(ListedFile File, long Size, long Ticks)>();
            int unchanged = 0, gone = 0;
            foreach (var e in _index.Files.Snapshot())
            {
                ct.ThrowIfCancellationRequested();
                var f = e.File;
                if (!InScope(f)) continue;
                if (text.IsCurrent(f.Path, f.Size, f.LastWriteUtcTicks)) continue;
                // the listing can be older than the disk (a file saved since): ask the disk before reading the file again
                long size, ticks;
                try
                {
                    var info = new FileInfo(f.Path);
                    if (!info.Exists || info.Length > IndexOrchestrator.MaxParseBytes)
                    {
                        if (text.Invalidate(f.Path)) gone++;
                        continue;
                    }
                    size = info.Length;
                    ticks = info.LastWriteTimeUtc.Ticks;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException || ex is ArgumentException)
                {
                    continue;
                }
                if ((size != f.Size || ticks != f.LastWriteUtcTicks) && text.IsCurrent(f.Path, size, ticks))
                {
                    unchanged++;
                    continue;
                }
                todo.Add((f, size, ticks));
            }
            bool big = todo.Count > KeepSearchableBelow;
            Volatile.Write(ref _done, 0);
            Volatile.Write(ref _total, todo.Count);
            if (big || !_synced) _building = todo.Count > 0;
            if (!big)
                foreach (var t in todo) text.MarkPending(t.File.Path, t.File.Origin);

            int indexed = 0, failed = 0;
            long bytes = 0;
            if (todo.Count > 0)
            {
                var throttle = _index.CppThrottle;
                int workers = Math.Max(1, Math.Min(throttle.Configured, todo.Count));
                int next = -1;
                var tasks = new Task[workers];
                for (int w = 0; w < workers; w++)
                {
                    int worker = w;
                    tasks[w] = Task.Factory.StartNew(() =>
                    {
                        try { Thread.CurrentThread.Priority = ThreadPriority.BelowNormal; }
                        catch (ThreadStateException) { }
                        var collector = new TrigramCollector();
                        while (true)
                        {
                            ct.ThrowIfCancellationRequested();
                            // the user paused indexing, or a build runs: wait like the C++ workers do
                            while (worker >= throttle.Effective)
                            {
                                if (ct.WaitHandle.WaitOne(250)) ct.ThrowIfCancellationRequested();
                            }
                            int i = Interlocked.Increment(ref next);
                            if (i >= todo.Count) return;
                            var (f, size, ticks) = todo[i];
                            try
                            {
                                string content = TextFileCodec.ReadFile(f.Path, out _);
                                text.Add(new TextFileRecord { Path = f.Path, Size = size, Ticks = ticks, Origin = f.Origin }, collector.Collect(content));
                                Interlocked.Increment(ref indexed);
                                Interlocked.Add(ref bytes, size);
                            }
                            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException || ex is ArgumentException)
                            {
                                Interlocked.Increment(ref failed);
                            }
                            Interlocked.Increment(ref _done);
                        }
                    }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                }
                try { Task.WaitAll(tasks); }
                catch (AggregateException ex) when (ex.InnerExceptions.All(e => e is OperationCanceledException))
                {
                    text.Flush(); // keep what was done: the next run continues from here
                    throw new OperationCanceledException(ct);
                }
            }
            text.Flush();
            _building = false;
            _synced = true;
            var stats = text.Stats();
            L.Info("text.sync", "Full-text index up to date", ("reason", reason), ("rebuild", rebuild), ("indexed", indexed), ("unchanged", unchanged),
                ("failed", failed), ("removed", removed + gone), ("reindexedFromWornShards", worn), ("sourceBytes", bytes), ("files", stats.Files),
                ("shards", stats.Shards), ("pending", stats.Pending), ("diskBytes", stats.DiskBytes), ("includeEngine", _includeEngine),
                ("ms", Math.Round(sw.Elapsed.TotalMilliseconds)));
        }

        /// <summary>After the symbol index applied a batch of file changes.</summary>
        public void OnChanges(ChangeBatch batch)
        {
            if (!_enabled || batch == null) return;
            var text = Open();
            if (text == null) return;
            bool sync = batch.NeedsRescan;
            foreach (var change in batch.Changes)
            {
                string path = change.FilePath;
                if (string.IsNullOrEmpty(path)) continue;
                if (_index.Files.TryGet(path, out var e) && InScope(e.File)) text.MarkPending(path, e.File.Origin);
                else if (!text.Invalidate(path)) sync |= change.Kind != FileChangeKind.Changed; // maybe a folder: the file table knows by now
            }
            if (sync || text.PendingCount >= SyncAfterPending) RequestSync("changes");
        }

        public TextIndexStatus Status()
        {
            var status = new TextIndexStatus { State = State, FilesDone = Volatile.Read(ref _done), FilesTotal = Volatile.Read(ref _total) };
            TextIndex text;
            lock (_gate) text = _text;
            if (text == null) return status;
            var s = text.Stats();
            status.Files = s.Files;
            status.Shards = s.Shards;
            status.Pending = s.Pending;
            status.DiskBytes = s.DiskBytes;
            return status;
        }

        private TextIndexState State => !_enabled ? TextIndexState.Disabled : _building || !_synced ? TextIndexState.Building : TextIndexState.Ready;

        public TextSearchResponse Search(TextSearchRequest req, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            var resp = new TextSearchResponse { State = State, FilesDone = Volatile.Read(ref _done), FilesTotal = Volatile.Read(ref _total) };
            string query = req?.Text;
            var text = Open();
            if (text == null || string.IsNullOrEmpty(query)) return resp;
            var candidates = text.Candidates(query, ct);
            if (candidates == null)
            {
                resp.TooShort = true;
                return resp;
            }
            resp.FilesIndexed = text.Stats().Files;
            // unsaved editor text may contain it although the file on disk does not
            foreach (string path in _index.Buffers.Paths)
                if (_index.Files.TryGet(path, out var e) && InScope(e.File)) candidates.Add(new TextCandidate { Path = path, Origin = e.File.Origin, Pending = true });

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var files = new List<TextCandidate>(candidates.Count);
            foreach (var c in candidates)
            {
                if (!seen.Add(c.Path)) continue;
                if (!req.IncludeNonProject && !InMemorySymbolIndex.IsProject(c.Origin))
                {
                    if (!c.Pending) resp.NonProjectCandidates++;
                    continue;
                }
                files.Add(c);
            }
            files.Sort((a, b) =>
            {
                bool pa = InMemorySymbolIndex.IsProject(a.Origin), pb = InMemorySymbolIndex.IsProject(b.Origin);
                return pa != pb ? (pa ? -1 : 1) : string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
            });

            int max = req.MaxResults > 0 ? req.MaxResults : 200;
            int perFile = req.MaxPerFile > 0 ? req.MaxPerFile : 50;
            int degree = Math.Max(1, Math.Min(8, Environment.ProcessorCount / 2));
            int chunk = degree * 8;
            var options = new ParallelOptions { MaxDegreeOfParallelism = degree, CancellationToken = ct };
            int scanned = 0;
            for (int start = 0; start < files.Count && !resp.Truncated; start += chunk)
            {
                int n = Math.Min(chunk, files.Count - start);
                var found = new List<TextMatch>[n];
                int from = start;
                Parallel.For(0, n, options, i => found[i] = Scan(files[from + i].Path, query, req.MatchCase, req.WholeWord, perFile));
                scanned += n;
                for (int i = 0; i < n; i++)
                {
                    var list = found[i];
                    if (list == null || list.Count == 0) continue;
                    if (resp.Hits.Count >= max)
                    {
                        resp.Truncated = true;
                        break;
                    }
                    resp.FilesWithHits++;
                    var file = files[start + i];
                    foreach (var m in list)
                    {
                        if (resp.Hits.Count >= max)
                        {
                            resp.Truncated = true;
                            break;
                        }
                        resp.Hits.Add(new TextSearchHit
                        {
                            FilePath = file.Path, Origin = file.Origin, Line = m.Line, Column = m.Column, Length = m.Length,
                            Preview = m.Preview, PreviewColumn = m.PreviewColumn,
                        });
                    }
                }
            }
            resp.ElapsedMs = sw.Elapsed.TotalMilliseconds;
            // the query text itself is never logged
            L.Debug("text.search", null, ("len", query.Length), ("candidates", files.Count), ("scanned", scanned), ("hits", resp.Hits.Count),
                ("files", resp.FilesWithHits), ("truncated", resp.Truncated), ("nonProjectCandidates", resp.NonProjectCandidates),
                ("state", resp.State.ToString()), ("ms", Math.Round(resp.ElapsedMs, 1)));
            return resp;
        }

        private List<TextMatch> Scan(string path, string query, bool matchCase, bool wholeWord, int perFile)
        {
            try
            {
                string content;
                if (_index.Buffers.TryGet(path, out var buffer)) content = buffer.Text;
                else
                {
                    var info = new FileInfo(path);
                    if (!info.Exists || info.Length > IndexOrchestrator.MaxParseBytes) return null;
                    content = TextFileCodec.ReadFile(path, out _);
                }
                return TextScanner.Find(content, query, matchCase, wholeWord, perFile, out _);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException || ex is ArgumentException)
            {
                return null;
            }
        }

        public void Dispose()
        {
            _index.StatusChanged -= OnIndexStatus;
            Task running;
            lock (_gate)
            {
                _enabled = false;
                _cts?.Cancel();
                running = _sync;
            }
            try { running.Wait(TimeSpan.FromSeconds(5)); }
            catch (AggregateException) { }
            lock (_gate)
            {
                _text?.Dispose();
                _text = null;
            }
        }
    }
}
