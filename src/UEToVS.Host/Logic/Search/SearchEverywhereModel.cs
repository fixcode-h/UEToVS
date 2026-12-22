using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UEToVS.Contracts;
using UEToVS.Core.Query;
using UEToVS.Host.Logic.Actions;
using UEToVS.Host.Logic.Localization;
using UiBadge = UEToVS.UI.Logic.BadgeKind;
using UiGlyph = UEToVS.UI.Logic.SymbolKind;

namespace UEToVS.Host.Logic.Search
{
    public enum SearchRowKind
    {
        Type,
        Symbol,
        File,
        Asset,
        Action,
        Recent,
        Header,
        More,
        Hint,
        PrefixCommand,
        /// <summary>v0.13.0: a line that contains the text ("Text" tab).</summary>
        Text,
    }

    /// <summary>One row of Search Everywhere (pure data; the host presenter maps it to a UEToVS.UI row).</summary>
    public sealed class SearchRow
    {
        public SearchRowKind Kind { get; set; }
        public string Title { get; set; }

        /// <summary>[start, length] pairs into <see cref="Title"/>.</summary>
        public int[] Highlights { get; set; } = Array.Empty<int>();

        public string Detail { get; set; }
        public string Right { get; set; }
        public UiGlyph? Glyph { get; set; }
        public List<KeyValuePair<string, UiBadge>> Badges { get; } = new List<KeyValuePair<string, UiBadge>>();
        public int Score { get; set; }

        /// <summary>Target file; null for actions/assets/headers.</summary>
        public string FilePath { get; set; }

        /// <summary>0-based line; -1 = just open the file.</summary>
        public int Line { get; set; } = -1;

        public int Column { get; set; }

        /// <summary>Text rows: length of the match at <see cref="Column"/> (the preview selects it).</summary>
        public int MatchLength { get; set; }

        public bool IsNonProject { get; set; }
        public int? GroupCount { get; set; }
        public SymbolInfo Symbol { get; set; }
        public AssetItem Asset { get; set; }

        /// <summary>Headers/"More" rows and prefix commands: the tab they lead to.</summary>
        public SearchTab? TargetTab { get; set; }

        /// <summary>Action rows: the action id; prefix rows: the prefix text.</summary>
        public string ActionId { get; set; }

        public string Shortcut { get; set; }

        public bool IsSelectable => Kind != SearchRowKind.Header && Kind != SearchRowKind.Hint;

        public override string ToString() => $"{Kind} {Title} {FilePath}:{Line}";
    }

    public sealed class SearchRowSet
    {
        public List<SearchRow> Rows { get; } = new List<SearchRow>();

        /// <summary>Footer status (null = none).</summary>
        public string Status { get; set; }

        public Dictionary<string, int> TabCounts { get; } = new Dictionary<string, int>();
        public bool ShowingNonProjectFallback { get; set; }
    }

    /// <summary>Options of one Search Everywhere query (from the palette chips and settings).</summary>
    public sealed class SearchOptions
    {
        public bool IncludeNonProject { get; set; }

        /// <summary>Types: only UCLASS/USTRUCT/UENUM/UINTERFACE; symbols: only UFUNCTION/UPROPERTY.</summary>
        public bool OnlyReflected { get; set; }

        public int MaxResultsPerCategory { get; set; } = 200;

        /// <summary>Recently opened files, most recent first.</summary>
        public IReadOnlyList<string> RecentPaths { get; set; } = Array.Empty<string>();

        public string ProjectRoot { get; set; }

        /// <summary>The active document, for ":120" (line of the current file); null when no document is open.</summary>
        public string CurrentFile { get; set; }

        /// <summary>Disk check for a pasted absolute path (tests replace it).</summary>
        public Func<string, bool> FileExists { get; set; }

        /// <summary>Results the user opened before (null = no memory): the one opened for this input goes first in its group.</summary>
        public SearchPickMemory Picks { get; set; }

        /// <summary><see cref="SearchPickMemory.QueryKey"/> of the input as typed (the same for every relaxed reading of it).</summary>
        public string PickKey { get; set; }
    }

    /// <summary>One reading of the input to try; every reading after the first explains itself with <see cref="Note"/>.</summary>
    public sealed class SearchAttempt
    {
        public SearchQuery Query { get; set; }

        /// <summary>Also accept typos and letters in order (only ever a later attempt).</summary>
        public bool Tolerant { get; set; }

        /// <summary>Shown above the results of a relaxed attempt; null for the query as typed.</summary>
        public string Note { get; set; }

        /// <summary>Position in the ladder, for the log (0 = as typed).</summary>
        public int Level { get; set; }
    }

    /// <summary>
    /// Search Everywhere behaviour (Rider, ported from the prototype): tabs, SearchQuery syntax ("/types foo",
    /// "AActor::Tick", "Foo.cpp:120:8", path fragments), group order in "All" by best match, "more" rows, automatic
    /// fallback to non-project items, recent files for an empty query. Pure: the host does the RPC and the UI.
    /// </summary>
    public static class SearchEverywhereModel
    {
        public const int AllTabGroupSize = 8;
        public const int RecentShown = 15;

        /// <summary>Palette tab order: 全部 / 类型 / 符号 / 文件 / 文本 / 资产（蓝图） / 操作.</summary>
        public static readonly SearchTab[] Tabs = { SearchTab.All, SearchTab.Types, SearchTab.Symbols, SearchTab.Files, SearchTab.Text, SearchTab.Assets, SearchTab.Actions };

        public static string TabId(SearchTab tab) => tab.ToString().ToLowerInvariant();

        public static SearchTab? TabFromId(string id)
        {
            foreach (var t in Tabs)
                if (string.Equals(TabId(t), id, StringComparison.OrdinalIgnoreCase)) return t;
            return null;
        }

        public static string TabTitle(SearchTab tab)
        {
            switch (tab)
            {
                case SearchTab.All: return FeatureStrings.TabAll;
                case SearchTab.Types: return FeatureStrings.TabTypes;
                case SearchTab.Symbols: return FeatureStrings.TabSymbols;
                case SearchTab.Files: return FeatureStrings.TabFiles;
                case SearchTab.Text: return FeatureStrings.TabText;
                case SearchTab.Assets: return FeatureStrings.TabAssets;
                case SearchTab.Actions: return FeatureStrings.TabActions;
                default: return tab.ToString();
            }
        }

        /// <summary>The tab a query runs on: a "/xxx" prefix wins.</summary>
        public static SearchTab EffectiveTab(SearchQuery q, SearchTab selected)
        {
            var t = q.TabOverride ?? selected;
            return Array.IndexOf(Tabs, t) >= 0 ? t : SearchTab.All;
        }

        /// <summary>True when the tab needs the engine (everything except Actions).</summary>
        public static bool NeedsEngine(SearchTab tab) => tab != SearchTab.Actions;

        /// <summary>At most this many readings of one input are sent to the engine.</summary>
        public const int MaxAttempts = 3;

        /// <summary>Shorter patterns are not retried with typo tolerance (they would match almost anything).</summary>
        public const int TolerantMinLength = 3;

        /// <summary>Score added to the file / asset whose full path is the one that was pasted.</summary>
        public const int PathMatchBonus = 50000;

        /// <summary>
        /// What to try, in order, until something is found: the input as typed, its first other reading ("UFoo::Bar"
        /// without the class, the function of a stack frame …), then the last reading with typo tolerance. A quoted
        /// (exact) query is never relaxed. The later attempts only run after an attempt found nothing.
        /// </summary>
        public static List<SearchAttempt> Attempts(SearchQuery q)
        {
            var list = new List<SearchAttempt> { new SearchAttempt { Query = q } };
            if (q == null || q.IsEmpty || q.IsExact) return list;
            var last = q;
            if (q.Alternatives.Count > 0)
            {
                last = q.Alternatives[0];
                list.Add(new SearchAttempt { Query = last, Note = FeatureStrings.RelaxedTo(last.Display), Level = 1 });
            }
            if (last.Pattern.Length >= TolerantMinLength)
                list.Add(new SearchAttempt { Query = last, Tolerant = true, Note = FeatureStrings.RelaxedTypos, Level = list.Count });
            if (list.Count > MaxAttempts) list.RemoveRange(MaxAttempts, list.Count - MaxAttempts);
            return list;
        }

        /// <summary>Rows the engine found (types, symbols, files, assets): zero means "try the next attempt".</summary>
        public static int EngineRowCount(SearchRowSet set)
        {
            int n = 0;
            foreach (var r in set.Rows)
                if (r.Kind == SearchRowKind.Type || r.Kind == SearchRowKind.Symbol || r.Kind == SearchRowKind.File || r.Kind == SearchRowKind.Asset) n++;
            return n;
        }

        /// <summary>Puts the "no exact match; showing …" line of a relaxed attempt above its rows.</summary>
        public static void AddNote(SearchRowSet set, SearchAttempt attempt)
        {
            if (attempt?.Note == null || set.Rows.Count == 0) return;
            set.Rows.Insert(0, new SearchRow { Kind = SearchRowKind.Hint, Title = attempt.Note });
        }

        /// <summary>
        /// Nothing found at all: rows that say what to do next instead of a blank page (search every tab, the
        /// "UE reflected only" filter). Leaves a set with rows alone.
        /// </summary>
        public static void AddSuggestions(SearchRowSet set, SearchTab tab, SearchOptions o)
        {
            if (set.Rows.Count > 0) return;
            if (o != null && o.OnlyReflected && (tab == SearchTab.All || tab == SearchTab.Types || tab == SearchTab.Symbols))
                set.Rows.Add(new SearchRow { Kind = SearchRowKind.Hint, Title = FeatureStrings.ReflectedFilterOn });
            if (tab != SearchTab.All)
                set.Rows.Add(new SearchRow { Kind = SearchRowKind.More, Title = FeatureStrings.SearchInAllTabs, TargetTab = SearchTab.All, Glyph = UiGlyph.Keyword });
            // no name matches: the text may still occur in the code (a call, a comment, a string)
            if (tab != SearchTab.Text && tab != SearchTab.Actions && tab != SearchTab.Assets)
                set.Rows.Add(new SearchRow { Kind = SearchRowKind.More, Title = FeatureStrings.SearchInText, TargetTab = SearchTab.Text, Glyph = UiGlyph.Keyword });
        }

        /// <summary>":120": one row that jumps to that line of the active document; empty without one.</summary>
        public static SearchRowSet LineRows(SearchQuery q, SearchOptions o)
        {
            var set = new SearchRowSet();
            if (q == null || !q.CurrentFileLine || !q.Line.HasValue || string.IsNullOrEmpty(o?.CurrentFile)) return set;
            var row = new SearchRow
            {
                Kind = SearchRowKind.File,
                Title = Path.GetFileName(o.CurrentFile),
                Detail = FeatureStrings.GoToLine(q.Line.Value),
                Glyph = UiGlyph.File,
                FilePath = o.CurrentFile,
                Line = Math.Max(0, q.Line.Value - 1),
                Column = Math.Max(0, (q.Column ?? 1) - 1),
            };
            AddFileBadge(row, o.CurrentFile);
            set.Rows.Add(row);
            return set;
        }

        public static SearchRequest BuildRequest(SearchQuery q, SearchTab tab, SearchOptions o, bool tolerant = false)
        {
            var req = new SearchRequest
            {
                Pattern = q.Pattern, // the engine matches file names; path fragments are applied in BuildRows
                Container = q.Container,
                IncludeTypes = tab == SearchTab.All || tab == SearchTab.Types,
                IncludeSymbols = tab == SearchTab.All || tab == SearchTab.Symbols,
                IncludeFiles = tab == SearchTab.All || tab == SearchTab.Files,
                IncludeAssets = tab == SearchTab.All || tab == SearchTab.Assets,
                IncludeNonProject = o.IncludeNonProject,
                MaxResultsPerCategory = tab == SearchTab.All ? AllTabGroupSize * 3 : Math.Max(10, o.MaxResultsPerCategory),
                RecentPaths = (o.RecentPaths ?? Array.Empty<string>()).Take(50).ToArray(),
                ParameterHints = q.ParameterHints.Count == 0 ? null : q.ParameterHints.ToArray(),
                PreferCallable = q.CallLike,
                Exact = q.IsExact,
                Tolerant = tolerant,
            };
            if (q.LooksLikeFile && tab == SearchTab.All)
            {
                // "Foo.cpp" / "Engine/Ren/Scene": files first; types are still useful for "Foo".
                req.IncludeSymbols = false;
                req.IncludeAssets = false;
            }
            if (tab == SearchTab.Symbols && o.OnlyReflected) req.RequireUe = UeFlags.UFunction | UeFlags.UProperty;
            return req;
        }

        /// <summary>Fewer project matches than this and the matches outside the project are shown along with them.</summary>
        public const int NonProjectTopUpBelow = AllTabGroupSize;

        /// <summary>
        /// Rider: nothing in the project but matches outside → query again with non-project items. Since v0.12.1 also when
        /// the project has only a few matches: a project file called "MyActor.cpp" used to keep every engine "Actor" symbol
        /// hidden, because any hit counted. With types or symbols asked for, only those count; project matches stay on top
        /// (the engine ranks them above non-project ones).
        /// </summary>
        public static bool ShouldFallBackToNonProject(SearchOptions o, SearchResponse r, SearchRequest req = null)
        {
            if (o.IncludeNonProject || r == null || r.NonProjectHitCount <= 0) return false;
            return ProjectMatchCount(r, req) < NonProjectTopUpBelow;
        }

        /// <summary>The hits that decide whether the project alone answers the query: code when code was asked for, else all.</summary>
        public static int ProjectMatchCount(SearchResponse r, SearchRequest req = null)
        {
            if (r == null) return 0;
            if (req == null || !(req.IncludeTypes || req.IncludeSymbols)) return r.Hits.Count;
            int n = 0;
            foreach (var h in r.Hits)
                if (h.Category == ResultCategory.Type || h.Category == ResultCategory.Symbol) n++;
            return n;
        }

        /// <summary>The cap of a single tab was reached in a category: there may be more than what is listed.</summary>
        public static bool HitCap(SearchResponse r, SearchRequest req)
        {
            if (r == null || req == null || req.MaxResultsPerCategory <= 0) return false;
            var counts = new Dictionary<ResultCategory, int>();
            foreach (var h in r.Hits)
            {
                counts.TryGetValue(h.Category, out int n);
                if (++n >= req.MaxResultsPerCategory) return true;
                counts[h.Category] = n;
            }
            return false;
        }

        /// <summary>Rows for "/" or a partial prefix command.</summary>
        public static SearchRowSet PrefixRows(string text)
        {
            var set = new SearchRowSet();
            string t = (text ?? string.Empty).Trim();
            foreach (var kv in SearchQuery.PrefixCommands)
            {
                if (!kv.Key.StartsWith(t, StringComparison.OrdinalIgnoreCase)) continue;
                if (Array.IndexOf(Tabs, kv.Value) < 0) continue;
                set.Rows.Add(new SearchRow
                {
                    Kind = SearchRowKind.PrefixCommand,
                    Title = kv.Key,
                    Detail = FeatureStrings.SwitchToTab(TabTitle(kv.Value)),
                    Glyph = UiGlyph.Keyword,
                    TargetTab = kv.Value,
                    ActionId = kv.Key,
                });
            }
            return set;
        }

        /// <summary>Empty query: recently opened files (not on the Actions tab).</summary>
        public static SearchRowSet EmptyRows(SearchTab tab, SearchOptions o, Func<string, bool> fileExists = null)
        {
            var set = new SearchRowSet();
            if (tab == SearchTab.Actions || tab == SearchTab.Assets || tab == SearchTab.Text) return set;
            fileExists = fileExists ?? File.Exists;
            var recent = (o.RecentPaths ?? Array.Empty<string>()).Where(p => !string.IsNullOrEmpty(p) && fileExists(p)).Take(RecentShown).ToList();
            if (recent.Count == 0) return set;
            set.Rows.Add(new SearchRow { Kind = SearchRowKind.Header, Title = FeatureStrings.RecentFilesGroup, GroupCount = recent.Count });
            foreach (var p in recent) set.Rows.Add(RecentFileRow(p, o.ProjectRoot, false));
            return set;
        }

        public static SearchRow RecentFileRow(string path, string projectRoot, bool edited)
        {
            var row = new SearchRow
            {
                Kind = SearchRowKind.Recent,
                Title = Path.GetFileName(path),
                Detail = ShortDir(path, projectRoot),
                Right = edited ? FeatureStrings.Edited : null,
                Glyph = UiGlyph.File,
                FilePath = path,
                Line = -1,
            };
            AddFileBadge(row, path);
            return row;
        }

        /// <summary>Turns an engine response (plus the action rows for "All"/"Actions") into the palette rows.</summary>
        public static SearchRowSet BuildRows(SearchQuery q, SearchTab tab, SearchResponse resp, SearchOptions o, IReadOnlyList<SearchRow> actions)
        {
            var set = new SearchRowSet();
            actions = actions ?? Array.Empty<SearchRow>();
            if (tab == SearchTab.Actions)
            {
                set.Rows.AddRange(actions);
                set.TabCounts[TabId(SearchTab.Actions)] = actions.Count;
                return set;
            }

            var hits = resp?.Hits ?? new List<SearchHit>();
            var types = hits.Where(h => h.Category == ResultCategory.Type && h.Symbol != null).Select(h => FromSymbol(h, q, true, true)).ToList();
            if (o.OnlyReflected) types = types.Where(r => (r.Symbol.Ue & (UeFlags.UClass | UeFlags.UStruct | UeFlags.UEnum | UeFlags.UInterface)) != 0).ToList();
            var symbols = hits.Where(h => h.Category == ResultCategory.Symbol && h.Symbol != null).Select(h => FromSymbol(h, q, false, true)).ToList();
            if (o.OnlyReflected) symbols = symbols.Where(r => (r.Symbol.Ue & (UeFlags.UFunction | UeFlags.UProperty)) != 0).ToList();
            var files = hits.Where(h => h.Category == ResultCategory.File && h.File != null && MatchesFragments(h.File.RelativePath ?? h.File.Path, q.PathFragments))
                            .Select(h => FromFile(h, q)).ToList();
            var assets = hits.Where(h => h.Category == ResultCategory.Asset && h.Asset != null).Select(FromAsset).ToList();
            ApplyPastedPath(q, o, files, assets);
            if (o.Picks != null && o.PickKey != null)
            {
                // what was opened for this input last time leads its group (and, by its score, the group order of "All")
                o.Picks.Apply(o.PickKey, types);
                o.Picks.Apply(o.PickKey, symbols);
                o.Picks.Apply(o.PickKey, files);
                o.Picks.Apply(o.PickKey, assets);
            }
            if (q.AbsolutePath != null) files = files.OrderByDescending(r => r.Score).ToList();
            if (q.AssetPath != null) assets = assets.OrderByDescending(r => r.Score).ToList();

            set.TabCounts[TabId(SearchTab.Types)] = types.Count;
            set.TabCounts[TabId(SearchTab.Symbols)] = symbols.Count;
            set.TabCounts[TabId(SearchTab.Files)] = files.Count;
            set.TabCounts[TabId(SearchTab.Assets)] = assets.Count;

            if (tab == SearchTab.All)
            {
                var groups = new List<(SearchTab Tab, List<SearchRow> Rows)>
                {
                    (SearchTab.Types, types),
                    (SearchTab.Files, files),
                    (SearchTab.Symbols, symbols),
                    (SearchTab.Assets, assets),
                };
                // Rider orders groups by their best match; a file-looking query puts files first.
                groups = q.LooksLikeFile
                    ? groups.OrderByDescending(g => g.Tab == SearchTab.Files).ToList()
                    : groups.OrderByDescending(g => g.Rows.Count == 0 ? int.MinValue : g.Rows.Max(r => r.Score)).ToList();
                foreach (var g in groups) AddGroup(set, g.Tab, g.Rows);
                AddGroup(set, SearchTab.Actions, actions.ToList());
                set.TabCounts[TabId(SearchTab.Actions)] = actions.Count;
                set.TabCounts[TabId(SearchTab.All)] = types.Count + files.Count + symbols.Count + assets.Count + actions.Count;
            }
            else
            {
                var rows = tab == SearchTab.Types ? types : tab == SearchTab.Symbols ? symbols : tab == SearchTab.Files ? files : assets;
                set.Rows.AddRange(rows.OrderByDescending(r => r.Score));
            }
            return set;
        }

        /// <summary>
        /// "UMyComponent::GetOwner" found nothing: the member may be declared in a base class. The request for the members
        /// of the named type including inherited ones, or null when the input is not "Type::member" (or the tab has no symbols).
        /// </summary>
        public static MembersRequest InheritedRequest(SearchQuery q, SearchTab tab)
        {
            if (q == null || string.IsNullOrEmpty(q.Container) || q.Pattern.Length == 0 || q.LooksLikeFile || q.IsExact) return null;
            if (tab != SearchTab.All && tab != SearchTab.Symbols) return null;
            string type = q.Container;
            int sep = type.LastIndexOf("::", StringComparison.Ordinal);
            return new MembersRequest
            {
                TypeName = sep < 0 ? type : type.Substring(sep + 2),
                Container = sep < 0 ? null : type.Substring(0, sep),
                IncludeInherited = true,
            };
        }

        /// <summary>
        /// Rows for the members of <paramref name="members"/> that come from a base class and match the member part of
        /// <paramref name="q"/> (typo tolerance only when nothing matches without it), under a line that says so. Empty when none.
        /// </summary>
        public static SearchRowSet InheritedRows(SearchQuery q, SearchTab tab, MembersResponse members, SearchOptions o, IReadOnlyList<SearchRow> actions)
        {
            var hits = new List<SearchHit>();
            if (q != null && members?.Members != null && members.Type != null)
            {
                foreach (bool tolerant in new[] { false, true })
                {
                    if (tolerant && (hits.Count > 0 || q.Pattern.Length < TolerantMinLength)) break;
                    var matcher = new UEToVS.Core.Matching.FuzzyMatcher(q.Pattern, tolerant);
                    foreach (var m in members.Members)
                    {
                        if (m == null || string.IsNullOrEmpty(m.Name) || !UEToVS.Host.Logic.Navigation.ScopeModel.IsInherited(m, members.Type)) continue;
                        var r = matcher.Match(m.Name);
                        if (r.Kind == UEToVS.Core.Matching.MatchKind.None) continue;
                        var marks = new int[r.Ranges.Count * 2];
                        for (int i = 0; i < r.Ranges.Count; i++)
                        {
                            marks[i * 2] = r.Ranges[i].Start;
                            marks[i * 2 + 1] = r.Ranges[i].Length;
                        }
                        hits.Add(new SearchHit { Category = ResultCategory.Symbol, Score = r.Score, Highlights = marks, Symbol = m });
                    }
                }
            }
            int max = Math.Max(1, o?.MaxResultsPerCategory ?? 200);
            hits = hits.OrderByDescending(h => h.Score).Take(max).ToList();
            var set = BuildRows(q, tab, new SearchResponse { Hits = hits, IndexReady = true }, o ?? new SearchOptions(), actions);
            if (hits.Count > 0)
                set.Rows.Insert(0, new SearchRow { Kind = SearchRowKind.Hint, Title = FeatureStrings.InheritedMembers(UEToVS.Host.Logic.Navigation.ScopeModel.Qualify(members.Type)) });
            return set;
        }

        /// <summary>
        /// A pasted absolute path or asset path names one item: it goes first whatever its name score. An existing file
        /// the index does not know (outside the project and the engine) still gets a row, so the path can be opened.
        /// </summary>
        private static void ApplyPastedPath(SearchQuery q, SearchOptions o, List<SearchRow> files, List<SearchRow> assets)
        {
            if (q == null) return;
            if (q.AssetPath != null)
            {
                foreach (var a in assets)
                {
                    string path = a.Asset?.ObjectPath;
                    if (path == null || !path.StartsWith(q.AssetPath, StringComparison.OrdinalIgnoreCase)) continue;
                    if (path.Length == q.AssetPath.Length || path[q.AssetPath.Length] == '.') a.Score += PathMatchBonus;
                }
            }
            if (q.AbsolutePath == null) return;
            bool found = false;
            foreach (var f in files)
            {
                if (!SamePath(f.FilePath, q.AbsolutePath)) continue;
                f.Score += PathMatchBonus;
                found = true;
            }
            if (found) return;
            var exists = o?.FileExists ?? File.Exists;
            bool onDisk;
            try { onDisk = exists(q.AbsolutePath); }
            catch (Exception) { onDisk = false; } // a malformed path is just "not there"
            if (!onDisk) return;
            var row = new SearchRow
            {
                Kind = SearchRowKind.File,
                Title = Path.GetFileName(q.AbsolutePath),
                Detail = ShortDir(q.AbsolutePath, o?.ProjectRoot),
                Right = FeatureStrings.OpenFileOutsideIndex,
                Glyph = UiGlyph.File,
                Score = PathMatchBonus * 2,
                FilePath = q.AbsolutePath,
                Line = q.Line.HasValue ? q.Line.Value - 1 : -1,
                Column = Math.Max(0, (q.Column ?? 1) - 1),
                IsNonProject = true,
            };
            AddFileBadge(row, q.AbsolutePath);
            files.Insert(0, row);
        }

        private static bool SamePath(string a, string b) =>
            a != null && b != null && string.Equals(a.Replace('/', '\\'), b.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase);

        /// <summary>"(int32 X, bool bY = false)" of a function's rendered signature, shortened; null for anything else.</summary>
        public static string ParameterText(SymbolInfo s, int maxLength = 60)
        {
            if (s == null || string.IsNullOrEmpty(s.Signature)) return null;
            if (s.Kind != Contracts.SymbolKind.Method && s.Kind != Contracts.SymbolKind.Function && s.Kind != Contracts.SymbolKind.Constructor) return null;
            int open = s.Signature.IndexOf('(');
            if (open < 0) return null;
            int depth = 0, close = -1;
            for (int i = open; i < s.Signature.Length && close < 0; i++)
            {
                if (s.Signature[i] == '(') depth++;
                else if (s.Signature[i] == ')' && --depth == 0) close = i;
            }
            string inner = (close < 0 ? s.Signature.Substring(open + 1) : s.Signature.Substring(open + 1, close - open - 1)).Trim();
            if (inner.Length > maxLength) inner = inner.Substring(0, maxLength - 1) + "…";
            return "(" + inner + ")";
        }

        /// <summary>Footer text: index progress, non-project hint, fallback note. Null when nothing to say.</summary>
        public static string StatusFor(SearchResponse resp, SearchOptions o, bool fellBack, EngineStatus status, bool toppedUp = false, int cap = 0)
        {
            var parts = new List<string>();
            if (resp != null && !resp.IndexReady)
            {
                if (status != null && status.Phase == IndexPhase.Parsing && status.FilesToParse > 0)
                    parts.Add(FeatureStrings.IndexingProgress(status.FilesParsed, status.FilesToParse));
                else parts.Add(FeatureStrings.IndexNotReady);
            }
            if (fellBack) parts.Add(toppedUp ? FeatureStrings.ToppedUpWithNonProject : FeatureStrings.ShowingNonProject);
            else if (resp != null && !o.IncludeNonProject && resp.NonProjectHitCount > 0) parts.Add(FeatureStrings.MoreNonProject(resp.NonProjectHitCount));
            if (cap > 0) parts.Add(FeatureStrings.SearchCapReached(cap));
            return parts.Count == 0 ? null : string.Join(" · ", parts);
        }

        /// <summary>"Engine/Ren/SceneRen": every directory fragment must appear, in order, in the file's directory path.</summary>
        public static bool MatchesFragments(string path, IReadOnlyList<string> fragments)
        {
            if (fragments == null || fragments.Count == 0) return true;
            if (string.IsNullOrEmpty(path)) return false;
            string p = path.Replace('\\', '/');
            int slash = p.LastIndexOf('/');
            string dir = slash < 0 ? string.Empty : p.Substring(0, slash);
            int at = 0;
            foreach (var f in fragments)
            {
                if (string.IsNullOrEmpty(f)) continue;
                int i = dir.IndexOf(f, at, StringComparison.OrdinalIgnoreCase);
                if (i < 0) return false;
                at = i + f.Length;
            }
            return true;
        }

        private static void AddGroup(SearchRowSet set, SearchTab tab, List<SearchRow> rows)
        {
            if (rows.Count == 0) return;
            set.Rows.Add(new SearchRow { Kind = SearchRowKind.Header, Title = TabTitle(tab), TargetTab = tab, GroupCount = rows.Count });
            set.Rows.AddRange(rows.Take(AllTabGroupSize));
            if (rows.Count > AllTabGroupSize)
                set.Rows.Add(new SearchRow { Kind = SearchRowKind.More, Title = FeatureStrings.MoreIn(TabTitle(tab)), TargetTab = tab, Glyph = UiGlyph.Keyword });
        }

        public static bool IsTypeKind(Contracts.SymbolKind k) =>
            k == Contracts.SymbolKind.Class || k == Contracts.SymbolKind.Struct || k == Contracts.SymbolKind.Enum ||
            k == Contracts.SymbolKind.Union || k == Contracts.SymbolKind.Typedef || k == Contracts.SymbolKind.Delegate;

        /// <param name="showParameters">Search Everywhere: a function shows its parameter list, so overloads can be told apart.</param>
        public static SearchRow FromSymbol(SearchHit h, SearchQuery q, bool isType, bool showParameters = false)
        {
            var s = h.Symbol;
            string path = s.Location?.FilePath;
            int line = s.Location?.Line ?? 0, col = s.Location?.Column ?? 0;
            if (q != null && q.Line.HasValue)
            {
                line = q.Line.Value - 1;
                col = (q.Column ?? 1) - 1;
            }
            string parameters = showParameters ? ParameterText(s) : null;
            var row = new SearchRow
            {
                Kind = isType ? SearchRowKind.Type : SearchRowKind.Symbol,
                Title = s.Name,
                Highlights = h.Highlights ?? Array.Empty<int>(),
                Detail = (parameters == null ? "" : parameters + "  ") + (string.IsNullOrEmpty(s.Container) ? "" : s.Container + "  ") +
                         (path == null ? "" : Path.GetFileName(path) + ":" + ((s.Location?.Line ?? 0) + 1)),
                Right = OriginText(s.Module, s.Origin),
                Glyph = GlyphFor(s),
                Score = h.Score,
                FilePath = path,
                Line = Math.Max(0, line),
                Column = Math.Max(0, col),
                Symbol = s,
                IsNonProject = !IsProject(s.Origin),
            };
            AddUeBadges(row, s.Ue);
            return row;
        }

        public static SearchRow FromFile(SearchHit h, SearchQuery q)
        {
            var f = h.File;
            int line = q != null && q.Line.HasValue ? q.Line.Value - 1 : -1;
            int col = q != null && q.Column.HasValue ? q.Column.Value - 1 : 0;
            var row = new SearchRow
            {
                Kind = SearchRowKind.File,
                Title = f.Name ?? Path.GetFileName(f.Path),
                Highlights = h.Highlights ?? Array.Empty<int>(),
                Detail = DirOf(f.RelativePath ?? f.Path),
                Right = OriginText(f.Module, f.Origin),
                Glyph = UiGlyph.File,
                Score = h.Score,
                FilePath = f.Path,
                Line = line,
                Column = Math.Max(0, col),
                IsNonProject = !IsProject(f.Origin),
            };
            AddFileBadge(row, f.Path);
            return row;
        }

        public static SearchRow FromAsset(SearchHit h)
        {
            var a = h.Asset;
            var row = new SearchRow
            {
                Kind = SearchRowKind.Asset,
                Title = a.Name,
                Highlights = h.Highlights ?? Array.Empty<int>(),
                Detail = a.ObjectPath,
                Right = OriginText(null, a.Origin),
                Glyph = UiGlyph.Asset,
                Score = h.Score,
                Asset = a,
                IsNonProject = !IsProject(a.Origin),
            };
            row.Badges.Add(new KeyValuePair<string, UiBadge>(string.IsNullOrEmpty(a.ClassName) ? "Asset" : a.ClassName, UiBadge.Asset));
            return row;
        }

        public static SearchRow FromAction(ActionMatch m)
        {
            int[] hl = Array.Empty<int>();
            var ranges = m.TitleMatch?.Ranges;
            if (ranges != null && ranges.Count > 0) hl = ranges.SelectMany(r => new[] { r.Start, r.Length }).ToArray();
            return new SearchRow
            {
                Kind = SearchRowKind.Action,
                Title = m.Action.Title,
                Highlights = hl,
                Right = Strings.CategoryName(m.Action.Category),
                Glyph = UiGlyph.Action,
                Score = m.Score,
                ActionId = m.Action.Id,
            };
        }

        public static bool IsProject(ItemOrigin o) => o == ItemOrigin.Project || o == ItemOrigin.ProjectPlugin;

        public static string OriginText(string module, ItemOrigin origin)
        {
            string o = OriginLabel(origin);
            if (string.IsNullOrEmpty(module)) return o;
            return o == null ? module : module + " · " + o;
        }

        public static string OriginLabel(ItemOrigin o)
        {
            switch (o)
            {
                case ItemOrigin.ProjectPlugin: return FeatureStrings.OriginPlugin;
                case ItemOrigin.Engine: return FeatureStrings.OriginEngine;
                case ItemOrigin.EnginePlugin: return FeatureStrings.OriginEnginePlugin;
                case ItemOrigin.ThirdParty: return FeatureStrings.OriginThirdParty;
                default: return null;
            }
        }

        public static UiGlyph GlyphFor(SymbolInfo s)
        {
            if ((s.Ue & UeFlags.UInterface) != 0) return UiGlyph.Interface;
            switch (s.Kind)
            {
                case Contracts.SymbolKind.Class: return UiGlyph.Class;
                case Contracts.SymbolKind.Struct:
                case Contracts.SymbolKind.Union: return UiGlyph.Struct;
                case Contracts.SymbolKind.Enum: return UiGlyph.Enum;
                case Contracts.SymbolKind.EnumValue: return UiGlyph.EnumMember;
                case Contracts.SymbolKind.Typedef: return UiGlyph.Typedef;
                case Contracts.SymbolKind.Function: return UiGlyph.Function;
                case Contracts.SymbolKind.Method:
                case Contracts.SymbolKind.Constructor:
                case Contracts.SymbolKind.Destructor: return UiGlyph.Method;
                case Contracts.SymbolKind.Field: return (s.Ue & UeFlags.UProperty) != 0 ? UiGlyph.Property : UiGlyph.Field;
                case Contracts.SymbolKind.Variable: return UiGlyph.Variable;
                case Contracts.SymbolKind.Macro: return UiGlyph.Macro;
                case Contracts.SymbolKind.Delegate: return UiGlyph.Delegate;
                case Contracts.SymbolKind.Namespace: return UiGlyph.Namespace;
                default: return UiGlyph.Unknown;
            }
        }

        private static void AddUeBadges(SearchRow row, UeFlags ue)
        {
            if ((ue & UeFlags.UClass) != 0) row.Badges.Add(new KeyValuePair<string, UiBadge>("UCLASS", UiBadge.UClass));
            else if ((ue & UeFlags.UStruct) != 0) row.Badges.Add(new KeyValuePair<string, UiBadge>("USTRUCT", UiBadge.UStruct));
            else if ((ue & UeFlags.UEnum) != 0) row.Badges.Add(new KeyValuePair<string, UiBadge>("UENUM", UiBadge.UEnum));
            else if ((ue & UeFlags.UInterface) != 0) row.Badges.Add(new KeyValuePair<string, UiBadge>("UINTERFACE", UiBadge.UInterface));
            if ((ue & UeFlags.UFunction) != 0) row.Badges.Add(new KeyValuePair<string, UiBadge>("UFUNCTION", UiBadge.UFunction));
            if ((ue & UeFlags.UProperty) != 0) row.Badges.Add(new KeyValuePair<string, UiBadge>("UPROPERTY", UiBadge.UProperty));
            if ((ue & UeFlags.UDelegate) != 0) row.Badges.Add(new KeyValuePair<string, UiBadge>("DELEGATE", UiBadge.Delegate));
        }

        private static void AddFileBadge(SearchRow row, string path)
        {
            string ext = Path.GetExtension(path ?? string.Empty).TrimStart('.').ToLowerInvariant();
            if (path != null && path.EndsWith(".Build.cs", StringComparison.OrdinalIgnoreCase)) ext = "build.cs";
            if (ext.Length > 0) row.Badges.Add(new KeyValuePair<string, UiBadge>(ext, ext == "build.cs" ? UiBadge.Module : UiBadge.File));
        }

        private static string DirOf(string relative)
        {
            if (string.IsNullOrEmpty(relative)) return null;
            string r = relative.Replace('\\', '/');
            int i = r.LastIndexOf('/');
            return i <= 0 ? null : r.Substring(0, i);
        }

        /// <summary>Directory shown under a file: relative to the project root, otherwise the last three folders.</summary>
        public static string ShortDir(string path, string root)
        {
            string dir = Path.GetDirectoryName(path ?? string.Empty) ?? string.Empty;
            if (!string.IsNullOrEmpty(root) && dir.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return dir.Substring(root.Length).TrimStart('\\', '/');
            var parts = dir.Split('\\', '/').Where(p => p.Length > 0).ToArray();
            return parts.Length <= 3 ? dir : "…/" + string.Join("/", parts.Skip(parts.Length - 3));
        }
    }
}
