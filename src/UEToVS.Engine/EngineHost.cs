using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using UEToVS.Contracts;
using UEToVS.Core.Diagnostics;
using UEToVS.Core.Storage;
using UEToVS.Engine.Health;
using UEToVS.Engine.Indexing;
using UEToVS.Engine.Rpc;
using UEToVS.Engine.Scheduling;
using UEToVS.Engine.Search;
using UEToVS.Engine.Unreal;
using UEToVS.Engine.Vfs;

namespace UEToVS.Engine
{
    /// <summary>
    /// Composition root of the engine process: scheduler, index orchestration, search, file watching, health.
    /// Independent of transport (the pipe server and the CLI both drive it). Logging is set up by the caller.
    /// </summary>
    public sealed class EngineHost : IDisposable
    {
        private static readonly Logger L = Log.For("Engine");

        /// <summary>§9.2: Engine private bytes budget.</summary>
        public const long PrivateBytesBudget = 1536L * 1024 * 1024; // warning threshold for resource.over_budget (large UE projects need ~1 GB)

        private readonly CancellationTokenSource _shutdown = new CancellationTokenSource();
        private readonly object _gate = new object();
        private long _indexBytesOnDisk;
        private DateTime _indexBytesSampledUtc;
        private IndexPhase _indexBytesPhase;
        private int _stopped;

        public EngineHost(EngineOptions options, ISymbolIndexBackend backend = null, IFileParser parser = null)
        {
            Options = options;
            Paths = StoragePaths.ForSolution(options.SolutionDir).EnsureCreated();
            Scheduler = new RequestScheduler(options.MaxParallelism);
            var config = IndexingConfig.From(options.InitialIndexingSettings());
            FileLister.SkippedDirectories = config.ExcludedFolders?.ToList();
            Scheduler.BuildPolicy = config.DuringBuild;
            Index = new IndexOrchestrator(Paths.Index, Scheduler, backend ?? new SegmentedIndexBackend(), parser ?? new SyntaxFileParser(), config);
            Scheduler.StateChanged += SyncThrottles;
            L.Info("index.settings.initial", null, ("settings", config.ToString()), ("cores", Environment.ProcessorCount));
            Search = new SearchService(Index);
            TextSearch = new TextSearchService(Index, System.IO.Path.Combine(Paths.Root, TextSearchService.FolderName), _shutdown.Token); // v0.13.0
            Navigation = new Navigation.NavigationService(Index.Backend, Index.Files, () => Index.Phase == IndexPhase.Ready);
            Navigation.Documents.Buffers = Index.Buffers; // v0.7.5: unsaved editor text of other open files
            IntelliSense = new IntelliSense.IntelliSenseService(Index.Backend, Index.Files, () => Index.Phase == IndexPhase.Ready, Navigation.Documents,
                assets: Index.Assets, indexStamp: () => Index.Revision); // phase change / re-indexed file: drop colouring decided against the older index
            // v0.11.1: the include closure behind auto #include is built on the background lane, never while a list waits
            IntelliSense.RunInBackground = (name, work) => Scheduler.RunAsync(WorkPriority.Background, name, work);
            UeCode = new UeCode.UeCodeService(Index); // v0.4.5 editor link: tests / log sites, scanned on demand
            Refactoring = new Refactoring.RefactoringService(Index.Backend, Index.Files, Navigation.Documents, () => Index.Phase == IndexPhase.Ready)
            {
                MemberTables = IntelliSense.MemberTables, // v0.4.5: Introduce Variable types expressions with the IntelliSense member tables
            };
            Changes = new FileChangeTracker(ApplyChangesAsync);
            Watchdog = new Watchdog { Context = () => QueueContext() };
            Performance = new PerformanceMonitor();
            // v0.9.0：Lua 归 IntelliJ IDEA 的 EmmyLua 插件，UEToVS 不再建 Lua 索引；旧版留在 .vs/UEToVS/Lua 下的索引文件顺手删掉。
            if (Paths.DeleteLegacyLuaIndex()) L.Info("lua.legacyIndex.deleted", "Removed the Lua index left by an older UEToVS", ("dir", Paths.LegacyLua));
            Index.WorkspaceDiscovered += OnWorkspaceDiscovered;
            // ---- v0.4.5 heavy features (on demand; switches from the settings window)
            Inspection = new Inspection.ProjectInspectionService(IntelliSense, plugins => UEToVS.Engine.Inspection.ProjectInspectionService.ProjectFiles(Index.Files, plugins),
                () => Index.Config.CppThreads, () => Index.Phase == IndexPhase.Ready, System.IO.Path.Combine(Paths.Root, "inspections"), options.SolutionDir)
            {
                ShouldPause = () => Scheduler.IsUserPaused || (Scheduler.IsBuildInProgress && Scheduler.BuildPolicy == BuildPolicy.Pause),
            };
            Upgrade = new Deprecation.DeprecationScanService(Index.Backend, Index.Files, () => Index.Phase == IndexPhase.Ready);
            Blueprints = new BlueprintIndexService(Index, Paths.Root, _shutdown.Token);
            ApplyHeavyFeatureSettings(options.InitialIndexingSettings());
        }

        /// <summary>v0.7.3 offline Blueprint index (derived Blueprints, Blueprint usages) read from the project's .uasset files.</summary>
        public BlueprintIndexService Blueprints { get; }

        /// <summary>v0.4.5 whole-project UE rule inspection.</summary>
        public Inspection.ProjectInspectionService Inspection { get; }

        /// <summary>v0.4.5 engine upgrade assistant (deprecated API references).</summary>
        public Deprecation.DeprecationScanService Upgrade { get; }

        /// <summary>v0.13.0 full-text search ("Text" tab).</summary>
        public TextSearchService TextSearch { get; }

        /// <summary>File changes go to the symbol index first (it classifies new files), then to the full-text index.</summary>
        private async Task ApplyChangesAsync(ChangeBatch batch)
        {
            await Index.ApplyChangesAsync(batch, _shutdown.Token).ConfigureAwait(false);
            TextSearch.OnChanges(batch);
        }

        /// <summary>The three heavy-feature switches; off cancels a running job and frees the template cache.</summary>
        private void ApplyHeavyFeatureSettings(IndexingSettings settings)
        {
            if (settings == null) return;
            Inspection.Enabled = settings.ProjectInspectionEnabled;
            Upgrade.Enabled = settings.UpgradeAssistantEnabled;
            IntelliSense.ConfigureTemplates(settings.TemplateInstantiationEnabled, settings.TemplateCacheCapacity);
            TextSearch.Configure(settings.TextIndexEnabled, settings.TextIndexIncludeEngine);
        }

        public EngineOptions Options { get; }
        public StoragePaths Paths { get; }
        public RequestScheduler Scheduler { get; }
        public IndexOrchestrator Index { get; }

        public SearchService Search { get; }
        public Navigation.NavigationService Navigation { get; }
        public IntelliSense.IntelliSenseService IntelliSense { get; }

        /// <summary>M4 refactoring queries (read-only; the host edits).</summary>
        public Refactoring.RefactoringService Refactoring { get; }

        /// <summary>v0.4.5: automation tests and log categories in the project sources (on demand, cached per file).</summary>
        public UeCode.UeCodeService UeCode { get; }
        public FileChangeTracker Changes { get; }
        public Watchdog Watchdog { get; }
        public PerformanceMonitor Performance { get; }

        public CancellationToken ShutdownToken => _shutdown.Token;
        public string ShutdownReason { get; private set; }
        public int ExitCode { get; private set; }

        public string LogDirectory => Paths.Logs;

        public static string Version =>
            typeof(EngineHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(EngineHost).Assembly.GetName().Version?.ToString() ?? "0.0.0";

        /// <summary>Number of open host connections (set by the pipe server).</summary>
        public int Connections;

        public WorkspaceOptions CurrentWorkspaceOptions { get; private set; }

        public WorkspaceOptions BuildWorkspaceOptions(string projectFile = null, string engineRoot = null) => new WorkspaceOptions
        {
            SolutionDir = Options.SolutionDir,
            ProjectFile = projectFile ?? Options.ProjectFile,
            EngineRootOverride = engineRoot ?? Options.EngineRoot,
            IncludeEngine = !Options.SkipEngine && Index.Config.IncludeEngine,
        };

        /// <summary>Scheduler build flag / user pause → the C++ and asset worker throttles.</summary>
        private void SyncThrottles()
        {
            bool building = Scheduler.IsBuildInProgress, paused = Scheduler.IsUserPaused;
            foreach (var t in new[] { Index.CppThrottle, Index.AssetThrottle })
            {
                t.SetBuilding(building);
                t.SetUserPaused(paused);
            }
        }

        /// <summary>
        /// Settings window → engine, at runtime: thread counts and the build policy apply immediately (running workers
        /// adapt at their next file); engine on/off, excluded folders and the engine cache location restart the run.
        /// </summary>
        public void ApplyIndexingSettings(IndexingSettings settings)
        {
            var config = IndexingConfig.From(settings);
            Scheduler.BuildPolicy = config.DuringBuild;
            ApplyHeavyFeatureSettings(settings);
            bool restart = Index.ApplyConfig(config);
            if (restart && CurrentWorkspaceOptions != null)
            {
                CurrentWorkspaceOptions = BuildWorkspaceOptions(CurrentWorkspaceOptions.ProjectFile, CurrentWorkspaceOptions.EngineRootOverride);
                _ = Index.Start(CurrentWorkspaceOptions, _shutdown.Token);
            }
        }

        /// <summary>Rebuild (project / engine / both C++ parts, assets, all). Returns at once; progress via status.</summary>
        public void RebuildIndex(RebuildScope scope)
        {
            if (Index.Options == null && CurrentWorkspaceOptions == null)
            {
                L.Warn("index.rebuild.not_started", "Rebuild requested before indexing started", ("scope", scope.ToString()));
                return;
            }
            if (scope == RebuildScope.Text)
            {
                TextSearch.RequestSync("rebuild", rebuild: true);
                return;
            }
            Index.Rebuild(scope, _shutdown.Token);
            // "All" also rebuilds the full-text index, once the symbol index is ready again (its sync starts by itself then)
            if (scope == RebuildScope.All) TextSearch.RequestSync("rebuildAll", rebuild: true);
        }

        public Task StartIndexing()
        {
            CurrentWorkspaceOptions = BuildWorkspaceOptions();
            return Index.Start(CurrentWorkspaceOptions, _shutdown.Token);
        }

        /// <summary>Handshake supplied a different project / engine: re-run discovery and indexing.</summary>
        public void Reconfigure(string projectFile, string engineRoot)
        {
            var cur = CurrentWorkspaceOptions ?? BuildWorkspaceOptions();
            bool projectChanged = !string.IsNullOrEmpty(projectFile) && !SamePath(projectFile, Index.Workspace?.ProjectFile ?? cur.ProjectFile);
            bool engineChanged = !string.IsNullOrEmpty(engineRoot) && !SamePath(engineRoot, Index.Workspace?.EngineRoot ?? cur.EngineRootOverride);
            if (!projectChanged && !engineChanged) return;
            L.Info("workspace.reconfigure", "Host requested a different project/engine; re-indexing",
                ("project", projectFile), ("engine", engineRoot));
            CurrentWorkspaceOptions = BuildWorkspaceOptions(projectChanged ? projectFile : cur.ProjectFile, engineChanged ? engineRoot : cur.EngineRootOverride);
            _ = Index.Start(CurrentWorkspaceOptions, _shutdown.Token);
        }

        private static bool SamePath(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            try
            {
                return string.Equals(System.IO.Path.GetFullPath(a).TrimEnd('/', '\\'), System.IO.Path.GetFullPath(b).TrimEnd('/', '\\'), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception) { return false; }
        }

        private void OnWorkspaceDiscovered(Workspace ws)
        {
            if (Options.NoWatch) return;
            var dirs = IndexOrchestrator.WatchDirectories(ws, Options.WatchEngine && !Options.SkipEngine).ToList();
            ReplaceWatchers(dirs);
        }

        private FileChangeTracker _watchTracker;

        private void ReplaceWatchers(List<WatchDir> dirs)
        {
            // The tracker that receives host notifications (Changes) never goes away; watchers live in their own
            // tracker instance feeding the same apply function so restarts can replace them.
            lock (_gate)
            {
                _watchTracker?.Dispose();
                _watchTracker = new FileChangeTracker(ApplyChangesAsync);
                _watchTracker.Watch(dirs);
                L.Info("fs.watching", null, ("dirs", dirs.Count), ("recursive", dirs.Count(d => d.Recursive)), ("topLevel", dirs.Count(d => !d.Recursive)),
                    ("watchers", _watchTracker.WatcherCount), ("engine", Options.WatchEngine && !Options.SkipEngine));
            }
        }

        public EngineStatus GetStatus()
        {
            var ws = Index.Workspace;
            var stats = Index.Backend.GetStats();
            var status = new EngineStatus
            {
                Phase = Index.Phase,
                FileCount = Index.Files.Count,
                SymbolCount = stats.Symbols,
                AssetCount = Index.Assets.Count,
                FilesParsed = Index.FilesParsed,
                FilesToParse = Index.FilesToParse,
                ProjectRoot = ws?.ProjectRoot,
                EngineRoot = ws?.EngineRoot,
                UnrealVersion = ws?.EngineVersion?.ToString(),
                Resources = PerformanceMonitor.Resources(IndexBytesOnDisk()),
                LastError = Index.LastError,
            };
            return status;
        }

        /// <summary>Index folder size, refreshed at most every 10 s (it walks the directory) or when the phase changes.</summary>
        public long IndexBytesOnDisk()
        {
            var now = DateTime.UtcNow;
            var phase = Index.Phase;
            if ((now - _indexBytesSampledUtc).TotalSeconds > 10 || phase != _indexBytesPhase)
            {
                _indexBytesPhase = phase;
                _indexBytesOnDisk = IndexStateStore.DirectoryBytes(Paths.Index);
                _indexBytesSampledUtc = now;
            }
            return _indexBytesOnDisk;
        }

        public PerformanceSnapshot GetPerformanceSnapshot()
        {
            var snap = new PerformanceSnapshot
            {
                TakenUtc = DateTime.UtcNow,
                ProcessId = Environment.ProcessId,
                UptimeSeconds = Math.Round(Performance.UptimeSeconds, 1),
                CpuPercent = Performance.CpuPercent,
                History = Performance.History(),
                Status = GetStatus(),
                Phases = Index.Phases.Snapshot(),
                ScheduledInteractive = Scheduler.QueueLength(WorkPriority.Interactive) + Scheduler.QueueLength(WorkPriority.Visible),
                ScheduledBackground = Scheduler.QueueLength(WorkPriority.Background),
                BackgroundPaused = Scheduler.IsBackgroundPaused,
                IndexingSettings = Index.Config.ToSettings(),
            };
            snap.Resources = snap.Status.Resources;
            snap.Throughput.AddRange(Index.Throughput());

            snap.IndexParts.AddRange(Index.Backend.GetMemoryParts());
            long fileTable = Index.Files.Count * 360L; // ListedFile + entry + path string, estimated
            snap.IndexParts.Add(new MemoryPart { Name = "file-table", ManagedBytes = fileTable });
            snap.IndexParts.Add(new MemoryPart { Name = "asset-table", ManagedBytes = Index.Assets.Count * 420L + Index.Assets.PackageDirCount * 120L });
            snap.IndexParts.Add(new MemoryPart { Name = "index-folder", DiskBytes = IndexBytesOnDisk() });

            foreach (var s in Log.LatencySinceStart.Snapshot())
            {
                snap.Operations.Add(new OperationStats
                {
                    Name = s.Key,
                    Count = s.Count,
                    Errors = s.Errors,
                    P50Ms = Math.Round(s.P50, 2),
                    P95Ms = Math.Round(s.P95, 2),
                    MaxMs = Math.Round(s.Max, 2),
                    BudgetMs = RpcBudgets.ForKey(s.Key),
                });
            }

            snap.Active.AddRange(Index.ActiveWork());
            foreach (var (name, priority, ms) in Scheduler.RunningItems())
            {
                if (priority == WorkPriority.Background && name.StartsWith("index.parse", StringComparison.Ordinal)) continue; // summarised above
                snap.Active.Add(new ActiveWork { Name = name, Lane = priority.ToString(), ElapsedMs = Math.Round(ms, 1) });
            }
            return snap;
        }

        /// <summary>Extra fields for the 60 s resource.sample line.</summary>
        public IEnumerable<(string Key, object Value)> ResourceExtras()
        {
            var stats = Index.Backend.GetStats();
            return new (string, object)[]
            {
                ("phase", Index.Phase.ToString()),
                ("files", Index.Files.Count),
                ("symbols", stats.Symbols),
                ("assets", Index.Assets.Count),
                ("indexManagedMB", Math.Round(stats.ManagedBytes / 1048576.0, 1)),
                ("indexDiskMB", Math.Round(IndexBytesOnDisk() / 1048576.0, 1)),
                ("cpuPct", Performance.CpuPercent),
                ("queueInteractive", Scheduler.QueueLength(WorkPriority.Interactive)),
                ("queueVisible", Scheduler.QueueLength(WorkPriority.Visible)),
                ("queueBackground", Scheduler.QueueLength(WorkPriority.Background)),
                ("buildInProgress", Scheduler.IsBuildInProgress),
                ("cppThreads", Index.CppThrottle.Effective),
                ("assetThreads", Index.AssetThrottle.Effective),
                ("connections", Volatile.Read(ref Connections)),
                ("inFlight", Watchdog.InFlight),
            };
        }

        private IEnumerable<(string Key, object Value)> QueueContext() => new (string, object)[]
        {
            ("queueInteractive", Scheduler.QueueLength(WorkPriority.Interactive)),
            ("queueVisible", Scheduler.QueueLength(WorkPriority.Visible)),
            ("queueBackground", Scheduler.QueueLength(WorkPriority.Background)),
            ("phase", Index.Phase.ToString()),
        };

        /// <summary>Asks the process to stop (RPC Shutdown, parent exit, Ctrl+C, SIGTERM). First reason wins.</summary>
        public void RequestShutdown(string reason, int exitCode = 0)
        {
            lock (_gate)
            {
                if (ShutdownReason != null) return;
                ShutdownReason = reason;
                ExitCode = exitCode;
            }
            L.Info("process.shutdown.requested", null, ("reason", reason), ("exitCode", exitCode));
            try { _shutdown.Cancel(); }
            catch (Exception ex) { L.Warn("process.shutdown.cancel_failed", "Cancelling work failed", ex); }
        }

        /// <summary>Graceful stop: cancel indexing, wait briefly, save the index, release watchers and threads.</summary>
        public async Task StopAsync(TimeSpan timeout)
        {
            if (Interlocked.Exchange(ref _stopped, 1) == 1) return;
            RequestShutdown(ShutdownReason ?? "stop");
            try
            {
                var run = Index.RunTask;
                var done = await Task.WhenAny(run, Task.Delay(timeout)).ConfigureAwait(false);
                if (done != run) L.Warn("process.shutdown.index_timeout", "Index run did not stop in time", ("timeoutMs", timeout.TotalMilliseconds));
            }
            catch (Exception ex)
            {
                L.Warn("process.shutdown.wait_failed", "Waiting for the index run failed", ex);
            }
            // delta first (bounded, cheap); SaveState then has nothing left to compact and only writes the manifest and file states
            // (when the flush did not finish, SaveState compacts as before; being killed meanwhile loses nothing on disk)
            Index.FlushForShutdown(IndexOrchestrator.ShutdownFlushBudget);
            Index.SaveState();
            Dispose();
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _stopped, 1);
            try { _shutdown.Cancel(); } catch { }
            Inspection.Dispose();
            Upgrade.Dispose();
            Blueprints.Dispose();
            TextSearch.Dispose();
            lock (_gate) _watchTracker?.Dispose();
            Changes.Dispose();
            Watchdog.Dispose();
            Performance.Dispose();
            Scheduler.Dispose();
            Index.Dispose();
        }
    }
}
