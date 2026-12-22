using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.VisualStudio.Shell;
using UEToVS.Contracts;
using UEToVS.Core.Diagnostics;
using UEToVS.Core.Query;
using UEToVS.Host.Diagnostics;
using UEToVS.Host.Engine;
using UEToVS.Host.Integration;
using UEToVS.Host.Logic.Actions;
using UEToVS.Host.Logic.Localization;
using UEToVS.Host.Logic.Navigation;
using UEToVS.Host.Logic.Search;
using UEToVS.Host.Navigation;
using UEToVS.Host.Shell;
using UEToVS.UI.Logic;
using UEToVS.UI.Molecules;
using UEToVS.UI.Patterns;
using UEToVS.UI.Shells;

namespace UEToVS.Host.Search
{
    /// <summary>
    /// Search Everywhere (Rider): double Shift or the Go to … commands open one <see cref="CommandPalette{T}"/> with the
    /// tabs 全部 / 类型 / 符号 / 文件 / 资产（蓝图） / 操作. Created on first use and kept (instant re-open, remembered
    /// query, size and history). Double Shift while open toggles "include non-project items".
    /// </summary>
    internal sealed class SearchEverywhere
    {
        private static readonly Logger L = Log.For("Search");
        public const string FilterNonProject = "nonProject";
        public const string FilterReflected = "reflected";
        public const string FilterMatchCase = "matchCase";
        public const string FilterWholeWord = "wholeWord";

        private readonly HostPackage _package;
        private SearchEverywhereSource _source;
        private CommandPalette<SearchRow> _palette;

        public SearchEverywhere(HostPackage package) => _package = package;

        public static SearchEverywhere Instance { get; private set; }

        public static void Initialize(HostPackage package) => Instance = new SearchEverywhere(package);

        public bool IsOpen => _palette?.IsVisible == true;

        /// <summary>Opens on <paramref name="tab"/>. Same tab again while open (or double Shift) toggles non-project items.</summary>
        public void Show(SearchTab tab, string text = null, string trigger = "command")
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            using (UiThread.Measure(L, "search.show", ("tab", tab.ToString()), ("trigger", trigger)))
            {
                EnsurePalette();
                string tabId = SearchEverywhereModel.TabId(tab);
                if (text == null && _palette.IsVisible && (_palette.CurrentTabId == tabId || trigger == "doubleShift"))
                {
                    _palette.ToggleFilter(FilterNonProject);
                    L.Info("search.nonProject.toggled", null, ("on", _palette.IsFilterOn(FilterNonProject)), ("trigger", trigger));
                    return;
                }
                if (text == null) text = VsEditor.SelectedText(VsEditor.ActiveTextView()); // Rider seeds with the selection
                IntPtr owner = VsMainWindow.Handle;
                _palette.OwnerHandle = owner;
                _palette.Show(owner != IntPtr.Zero ? PopupAnchor.CenterOf(owner) : null, text, tabId);
                L.Info("search.shown", null, ("tab", tabId), ("seeded", text != null), ("trigger", trigger),
                       ("engine", _package.Engine?.State.ToString() ?? "None"));
            }
        }

        private void EnsurePalette()
        {
            if (_palette != null) return;
            _source = new SearchEverywhereSource(_package, this);
            _palette = new CommandPalette<SearchRow>("uetovs.searchEverywhere", _source, new Size(820, 520));
            // Real editor view for the preview (VS + UEToVS colouring); the built-in plain preview stays the fallback.
            Safe.Execute(L, "search.preview.attach", () => EditorCodePreview.Attach(_palette.Preview));
        }

        internal void SelectTab(SearchTab tab) => _palette?.SelectTab(SearchEverywhereModel.TabId(tab));

        internal void SetText(string text) => _palette?.SetText(text);

        internal void Dismiss() => _palette?.Dismiss();

        /// <summary>Index finished etc.: refresh an open palette.</summary>
        public void Refresh() => _palette?.Refresh();
    }

    /// <summary><see cref="ICommandPaletteSource{T}"/> of Search Everywhere over the engine, the action registry and the navigation state.</summary>
    internal sealed class SearchEverywhereSource : ICommandPaletteSource<SearchRow>
    {
        private static readonly Logger L = Log.For("Search");
        private readonly HostPackage _package;
        private readonly SearchEverywhere _owner;

        public SearchEverywhereSource(HostPackage package, SearchEverywhere owner)
        {
            _package = package;
            _owner = owner;
            Tabs = SearchEverywhereModel.Tabs.Select(t =>
            {
                var tab = t;
                return new PaletteTab(SearchEverywhereModel.TabId(tab), () => SearchEverywhereModel.TabTitle(tab), tab == SearchTab.Actions ? 0 : tab == SearchTab.Text ? 150 : 40)
                {
                    SupportsPreview = tab != SearchTab.Actions && tab != SearchTab.Assets,
                    Placeholder = () => FeatureStrings.SearchPlaceholder,
                    EmptyHint = () => tab == SearchTab.Assets ? FeatureStrings.AssetsEmptyHint : tab == SearchTab.Text ? FeatureStrings.TextEmptyHint : FeatureStrings.SearchEmptyHint,
                };
            }).ToList();
            Filters = new[]
            {
                new PaletteFilter(SearchEverywhere.FilterNonProject, () => FeatureStrings.FilterNonProject) { Shortcut = "Shift, Shift" },
                new PaletteFilter(SearchEverywhere.FilterReflected, () => FeatureStrings.FilterReflected),
                // v0.13.0: only the Text tab reads these two
                new PaletteFilter(SearchEverywhere.FilterMatchCase, () => FeatureStrings.FilterMatchCase),
                new PaletteFilter(SearchEverywhere.FilterWholeWord, () => FeatureStrings.FilterWholeWord),
            };
        }

        public IReadOnlyList<PaletteTab> Tabs { get; }

        public IReadOnlyList<PaletteFilter> Filters { get; }

        public IItemPresenter<SearchRow> Presenter => SearchRowPresenter.Instance;

        private SearchOptions Options(PaletteQuery q)
        {
            var s = _package.Settings?.Effective;
            return new SearchOptions
            {
                IncludeNonProject = q.IsFilterOn(SearchEverywhere.FilterNonProject),
                OnlyReflected = q.IsFilterOn(SearchEverywhere.FilterReflected),
                MaxResultsPerCategory = s?.SearchMaxResultsPerCategory ?? 200,
                RecentPaths = NavigationService.Instance.State.Recent.Items.Select(e => e.Path).ToList(),
                ProjectRoot = ProjectRoot(),
                Picks = SearchPicks.For(_package.SolutionDirectory),
            };
        }

        /// <summary>The document the palette was opened over (":120" jumps inside it).</summary>
        private static string CurrentFile()
        {
            try
            {
                var view = VsEditor.ActiveTextView();
                return view == null ? null : VsEditor.FilePathOf(view.TextBuffer);
            }
            catch (Exception ex)
            {
                L.Debug("search.currentFile.failed", ex.Message);
                return null;
            }
        }

        private string ProjectRoot()
        {
            string uproject = _package.Unreal?.ProjectFile;
            return uproject != null ? System.IO.Path.GetDirectoryName(uproject) : _package.SolutionDirectory;
        }

        private List<SearchRow> ActionRows(string pattern, int max)
        {
            var ctx = _package.CreateActionContext(ActionSource.FindAction);
            return _package.Actions.Query(pattern, ctx, max)
                           .Where(m => !string.Equals(m.Action.Id, ActionIds.FindAction, StringComparison.OrdinalIgnoreCase))
                           .Select(SearchEverywhereModel.FromAction)
                           .ToList();
        }

        public async Task<PaletteResult<SearchRow>> QueryAsync(PaletteQuery query, IProgress<PaletteResult<SearchRow>> partial, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            string text = query.Text ?? string.Empty;
            var q = SearchQuery.Parse(text);
            var selected = SearchEverywhereModel.TabFromId(query.TabId) ?? SearchTab.All;
            var o = Options(query);
            o.PickKey = SearchPickMemory.QueryKey(q);
            SearchRowSet set;
            string outcome = "ok";
            int level = 0;
            bool inheritedHit = false;

            if (TextSearchModel.IsTextQuery(text, q, selected))
            {
                return await QueryTextAsync(query, text, o, sw, ct).ConfigureAwait(true);
            }
            else if (q.IsPrefixCommandListing)
            {
                set = SearchEverywhereModel.PrefixRows(text);
                outcome = "prefix";
            }
            else if (q.CurrentFileLine)
            {
                o.CurrentFile = CurrentFile();
                set = SearchEverywhereModel.LineRows(q, o);
                outcome = "line";
            }
            else
            {
                var tab = SearchEverywhereModel.EffectiveTab(q, selected);
                if (q.IsEmpty)
                {
                    set = tab == SearchTab.Actions
                        ? SearchEverywhereModel.BuildRows(q, tab, null, o, ActionRows(null, 200))
                        : SearchEverywhereModel.EmptyRows(tab, o);
                    outcome = "empty";
                }
                else
                {
                    var actions = ActionsFor(q, tab);
                    var engine = _package.Engine;
                    if (!SearchEverywhereModel.NeedsEngine(tab))
                    {
                        set = SearchEverywhereModel.BuildRows(q, tab, null, o, actions);
                    }
                    else if (engine == null || !engine.IsConnected)
                    {
                        set = SearchEverywhereModel.BuildRows(q, tab == SearchTab.All ? SearchTab.All : tab, new SearchResponse(), o, actions);
                        set.Status = FeatureStrings.EngineNotReady;
                        outcome = "noEngine";
                    }
                    else
                    {
                        // Partial: actions first (instant), engine hits follow.
                        if (tab == SearchTab.All && actions != null && actions.Count > 0)
                            partial?.Report(new PaletteResult<SearchRow> { Items = SearchEverywhereModel.BuildRows(q, SearchTab.All, new SearchResponse { IndexReady = true }, o, actions).Rows, IsComplete = false });
                        // The input as typed first; only when the engine finds nothing, its other readings (without the
                        // class, the function of a stack frame …) and last typo tolerance. See SearchEverywhereModel.Attempts.
                        var attempts = SearchEverywhereModel.Attempts(q);
                        set = null;
                        SearchRowSet first = null;
                        try
                        {
                            foreach (var attempt in attempts)
                            {
                                var aq = attempt.Query;
                                var attemptActions = ReferenceEquals(aq, q) ? actions : ActionsFor(aq, tab);
                                var req = SearchEverywhereModel.BuildRequest(aq, tab, o, attempt.Tolerant);
                                bool fellBack = false, toppedUp = false;
                                var resp = await EngineQueries.SearchAsync(engine, req, ct).ConfigureAwait(true);
                                if (SearchEverywhereModel.ShouldFallBackToNonProject(o, resp, req))
                                {
                                    // nothing or only a few matches in the project: show the engine's along with them
                                    toppedUp = resp.Hits.Count > 0;
                                    req.IncludeNonProject = true;
                                    resp = await EngineQueries.SearchAsync(engine, req, ct).ConfigureAwait(true);
                                    fellBack = true;
                                }
                                var rows = SearchEverywhereModel.BuildRows(aq, tab, resp, o, attemptActions);
                                rows.ShowingNonProjectFallback = fellBack;
                                bool capped = tab != SearchTab.All && SearchEverywhereModel.HitCap(resp, req);
                                rows.Status = SearchEverywhereModel.StatusFor(resp, o, fellBack, engine.LastStatus, toppedUp, capped ? req.MaxResultsPerCategory : 0);
                                L.Debug("search.engine", null, ("tab", tab.ToString()), ("hits", resp.Hits.Count), ("nonProject", resp.NonProjectHitCount),
                                        ("engineMs", Math.Round(resp.ElapsedMs, 1)), ("indexReady", resp.IndexReady), ("fallback", fellBack),
                                        ("toppedUp", toppedUp), ("capped", capped),
                                        ("level", attempt.Level), ("tolerant", attempt.Tolerant));
                                first = first ?? rows;
                                if (SearchEverywhereModel.EngineRowCount(rows) == 0)
                                {
                                    // "UFoo::Bar" as typed found nothing: Bar may be declared in a base class of UFoo
                                    var inherited = attempt.Level == 0 ? await InheritedAsync(engine, q, tab, o, actions, ct).ConfigureAwait(true) : null;
                                    if (inherited == null) continue;
                                    set = inherited;
                                    inheritedHit = true;
                                    break;
                                }
                                SearchEverywhereModel.AddNote(rows, attempt);
                                set = rows;
                                level = attempt.Level;
                                break;
                            }
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex) when (ex is EngineUnavailableException || ex is TimeoutException || ex is StreamJsonRpc.RemoteInvocationException)
                        {
                            L.Warn("search.query.failed", "Engine search failed", ex, ("tab", tab.ToString()), ("len", text.Length));
                            set = SearchEverywhereModel.BuildRows(q, tab, new SearchResponse(), o, actions);
                            set.Status = FeatureStrings.SearchFailed(ex.Message);
                            return ToResult(set, "failed", query, sw, q, 0);
                        }
                        if (set == null)
                        {
                            // nothing in any reading: the rows of the input as typed (actions, the status line)
                            set = first;
                            level = -1;
                        }
                    }
                    SearchEverywhereModel.AddSuggestions(set, tab, o);
                }
            }
            return ToResult(set, inheritedHit ? "inherited" : outcome, query, sw, q, level);
        }

        /// <summary>v0.13.0 "Text" tab: the input as typed, looked for literally in the indexed sources.</summary>
        private async Task<PaletteResult<SearchRow>> QueryTextAsync(PaletteQuery query, string raw, SearchOptions o, Stopwatch sw, CancellationToken ct)
        {
            string text = TextSearchModel.TextOf(raw);
            SearchRowSet set;
            string outcome = "text";
            var engine = _package.Engine;
            if (text.Length == 0)
            {
                set = new SearchRowSet();
                outcome = "text.empty";
            }
            else if (engine == null || !engine.IsConnected)
            {
                set = new SearchRowSet { Status = FeatureStrings.EngineNotReady };
                outcome = "noEngine";
            }
            else
            {
                try
                {
                    var req = TextSearchModel.BuildRequest(text, o, query.IsFilterOn(SearchEverywhere.FilterMatchCase), query.IsFilterOn(SearchEverywhere.FilterWholeWord));
                    var resp = await EngineQueries.SearchTextAsync(engine, req, ct).ConfigureAwait(true);
                    bool fellBack = false;
                    if (TextSearchModel.ShouldFallBackToNonProject(o, resp))
                    {
                        req.IncludeNonProject = true;
                        resp = await EngineQueries.SearchTextAsync(engine, req, ct).ConfigureAwait(true);
                        fellBack = true;
                    }
                    set = TextSearchModel.BuildRows(resp, o);
                    set.ShowingNonProjectFallback = fellBack;
                    set.Status = TextSearchModel.StatusFor(resp, o, fellBack);
                    L.Debug("search.text", null, ("len", text.Length), ("hits", resp.Hits.Count), ("files", resp.FilesWithHits), ("truncated", resp.Truncated),
                            ("nonProjectCandidates", resp.NonProjectCandidates), ("state", resp.State.ToString()), ("fallback", fellBack),
                            ("engineMs", Math.Round(resp.ElapsedMs, 1)));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is EngineUnavailableException || ex is TimeoutException || ex is StreamJsonRpc.RemoteInvocationException)
                {
                    L.Warn("search.text.failed", "Engine text search failed", ex, ("len", text.Length));
                    set = new SearchRowSet { Status = FeatureStrings.SearchFailed(ex.Message) };
                    outcome = "failed";
                }
            }
            return ToResult(set, outcome, query, sw, null, 0);
        }

        /// <summary>Members of the type named in "Type::member" that come from its base classes and match; null when there are none.</summary>
        private static async Task<SearchRowSet> InheritedAsync(EngineClient engine, SearchQuery q, SearchTab tab, SearchOptions o, List<SearchRow> actions, CancellationToken ct)
        {
            var request = SearchEverywhereModel.InheritedRequest(q, tab);
            if (request == null) return null;
            var members = await engine.GetMembersAsync(request, ct).ConfigureAwait(true);
            if (!members.Ok) return null;
            var rows = SearchEverywhereModel.InheritedRows(q, tab, members.Value, o, actions);
            L.Debug("search.inherited", null, ("members", members.Value.Members.Count), ("rows", SearchEverywhereModel.EngineRowCount(rows)),
                    ("truncated", members.Value.Truncated), ("ms", Math.Round(members.ElapsedMs, 1)));
            return SearchEverywhereModel.EngineRowCount(rows) == 0 ? null : rows;
        }

        private List<SearchRow> ActionsFor(SearchQuery q, SearchTab tab) =>
            tab == SearchTab.All ? ActionRows(q.Pattern, SearchEverywhereModel.AllTabGroupSize + 1)
            : tab == SearchTab.Actions ? ActionRows(q.Pattern, 200)
            : null;

        /// <param name="relaxed">Ladder level that produced the rows: 0 = as typed, 1.. = a relaxed reading, -1 = nothing in any reading.</param>
        private static PaletteResult<SearchRow> ToResult(SearchRowSet set, string outcome, PaletteQuery query, Stopwatch sw, SearchQuery q, int relaxed)
        {
            // The input text is never logged; its shape says what kind of thing was pasted.
            L.Info("search.query", null, ("tab", query.TabId), ("len", query.Text?.Length ?? 0), ("rows", set.Rows.Count), ("outcome", outcome),
                   ("ms", Math.Round(sw.Elapsed.TotalMilliseconds, 1)), ("filters", query.ActiveFilters?.ToArray()),
                   ("shape", q?.Shape), ("hints", q?.ParameterHints.Count ?? 0), ("relaxed", relaxed));
            return new PaletteResult<SearchRow>
            {
                Items = set.Rows,
                TabCounts = set.TabCounts,
                IsComplete = true,
                Status = set.Status,
            };
        }

        public CodePreviewRequest GetPreview(SearchRow row)
        {
            if (row?.FilePath == null || row.Kind == SearchRowKind.Asset) return null;
            return new CodePreviewRequest
            {
                FilePath = row.FilePath,
                Line = Math.Max(0, row.Line) + 1,
                Column = row.Line >= 0 ? row.Column : 0,
                Length = row.Kind == SearchRowKind.Text ? row.MatchLength : row.Symbol?.Name != null && row.Line >= 0 ? row.Symbol.Name.Length : 0,
            };
        }

        public bool Invoke(SearchRow row, InvokeKind kind, PaletteQuery query, IReadOnlyList<SearchRow> all)
        {
            if (row == null) return false;
            L.Info("search.invoke", null, ("kind", row.Kind.ToString()), ("invoke", kind.ToString()), ("tab", query?.TabId), ("score", row.Score));
            if (kind == InvokeKind.OpenInResults && row.IsSelectable)
            {
                SearchResultsWindow.ShowResults(_package, all, query?.Text);
                return true;
            }
            switch (row.Kind)
            {
                case SearchRowKind.Header:
                case SearchRowKind.More:
                    if (row.TargetTab.HasValue) _owner.SelectTab(row.TargetTab.Value);
                    return false;
                case SearchRowKind.PrefixCommand:
                    _owner.SetText(row.Title + " ");
                    return false;
                case SearchRowKind.Hint:
                    return false;
                case SearchRowKind.Action:
                    {
                        string id = row.ActionId;
                        var ctx = _package.CreateActionContext(ActionSource.FindAction);
                        Safe.RunAsync(L, "search.action", async () =>
                        {
                            await Task.Yield(); // let the palette close first
                            if (!await _package.Actions.ExecuteAsync(id, ctx)) VsStatusBar.SetText(Strings.ActionFailed(row.Title));
                        }, ("id", id));
                        return true;
                    }
                case SearchRowKind.Asset:
                    Safe.Execute(L, "search.picks.record", () => SearchPicks.Record(_package.SolutionDirectory, SearchPickMemory.QueryKey(SearchQuery.Parse(query?.Text ?? string.Empty)), row));
                    AssetReveal.Reveal(row.Asset);
                    return true;
                case SearchRowKind.Text:
                    return Open(row, kind == InvokeKind.OpenInNewTab); // a line, not a named thing: nothing to remember for the input
                default:
                    Safe.Execute(L, "search.picks.record", () => SearchPicks.Record(_package.SolutionDirectory, SearchPickMemory.QueryKey(SearchQuery.Parse(query?.Text ?? string.Empty)), row));
                    return Open(row, kind == InvokeKind.OpenInNewTab);
            }
        }

        internal static bool Open(SearchRow row, bool newTab)
        {
            if (row?.FilePath == null) return false;
            return NavigationService.Instance.JumpTo(row.FilePath, row.Line, row.Column, JumpReasons.Search, newTab);
        }
    }
}
