using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using UEToVS.Contracts;
using UEToVS.Core.Matching;
using UEToVS.Engine.Index.Segments;
using UEToVS.Engine.Index.Storage;

namespace UEToVS.Engine.Index.Query
{
    /// <summary>
    /// Search Everywhere over one snapshot. Per segment: candidate names come from the word-start initials postings
    /// (covers exact, prefix and camel-hump matches) united with the trigram intersection (covers substrings), are
    /// filtered by a lowercase subsequence test on the mapped UTF-8 bytes, and only then materialised and scored
    /// with <see cref="FuzzyMatcher"/>. A bounded TopN keeps the best results per category.
    /// </summary>
    internal sealed class SearchExecutor
    {
        private const int CancelCheckMask = 255;

        /// <summary>Longer patterns skip the typo prefilter (its DP rows live on the stack).</summary>
        private const int MaxTypoPattern = 64;

        /// <summary>Non-project hits are counted exactly up to this many, then the count is a lower bound.</summary>
        internal const int NonProjectCountCap = 1000;

        private readonly Snapshot _snap;
        private readonly SearchRequest _req;
        private readonly CancellationToken _ct;
        private readonly FuzzyMatcher _matcher;
        private readonly FuzzyMatcher _containerMatcher;
        private readonly bool _wildcard;

        /// <summary>Tolerant (completion) search: lowercase subsequence prefilter, typo candidates while results are few.</summary>
        private readonly bool _tolerant;
        private readonly int _maxTypos;
        private bool _typoActive;
        private readonly string _filter;
        private readonly byte[] _filterUtf8;

        /// <summary>Pattern without wildcards, original case; null when it has non-ASCII characters.</summary>
        private readonly byte[] _caseFilter;

        /// <summary>Lowercase parameter type hints of a pasted call ("Foo(EBar"); null when there are none.</summary>
        private readonly string[] _hints;
        private readonly Dictionary<string, int> _recent;
        private readonly int _max;
        private readonly TopN _types;
        private readonly TopN _symbols;
        private readonly TopN _files;
        private int _nonProject;

        // per-segment state
        private Dictionary<uint, int> _segRecent;
        private Dictionary<uint, MatchResult> _segContainer;
        private bool _countOnly;
        private ulong[] _visited;
        private readonly List<uint> _scratchA = new List<uint>();
        private readonly List<uint> _scratchB = new List<uint>();

        internal struct Candidate
        {
            public int Source;      // base index, or -1 for the delta
            public int Index;       // symbol index (base) / decl index (delta) / file index
            public DeltaFile Delta;
            public string Name;
            public int Score;
            public MatchResult Match;

            // deterministic tie-breakers (identical before and after compaction)
            public ulong PathHash;
            public int Line;
            public int Offset;
        }

        private SearchExecutor(Snapshot snap, SearchRequest req, string pattern, string container, CancellationToken ct)
        {
            _snap = snap;
            _req = req;
            _ct = ct;
            _wildcard = pattern.IndexOf('*') >= 0 || pattern.IndexOf(' ') >= 0;
            _tolerant = req.Tolerant && !_wildcard;
            _matcher = new FuzzyMatcher(pattern, _tolerant);
            _containerMatcher = string.IsNullOrEmpty(container) ? null : new FuzzyMatcher(LastSegment(container));
            var sb = new StringBuilder();
            foreach (char c in pattern)
                if (c != '*' && c != ' ') sb.Append(char.ToLowerInvariant(c));
            _filter = sb.ToString();
            _filterUtf8 = Encoding.UTF8.GetBytes(_filter);
            _maxTypos = _tolerant && _filterUtf8.Length <= MaxTypoPattern ? FuzzyMatcher.MaxTypos(_filter.Length) : 0;
            string raw = pattern.Replace("*", string.Empty).Replace(" ", string.Empty);
            bool ascii = true;
            foreach (char c in raw) ascii &= c < 128;
            _caseFilter = ascii ? Encoding.ASCII.GetBytes(raw) : null;
            _hints = NormalizeHints(req.ParameterHints);
            _recent = BuildRecentMap(req.RecentPaths);
            _max = Math.Max(1, req.MaxResultsPerCategory);
            _types = new TopN(_max * 3);
            _symbols = new TopN(_max * 3);
            _files = new TopN(_max);
        }

        public static SearchResponse Run(Snapshot snap, SearchRequest req, CancellationToken ct)
        {
            var resp = new SearchResponse { IndexReady = snap.Bases.Length > 0 || snap.Delta.Count > 0 };
            if (req == null) return resp;
            string pattern = (req.Pattern ?? string.Empty).Trim();
            string container = req.Container;
            if (string.IsNullOrEmpty(container))
            {
                int sep = pattern.LastIndexOf("::", StringComparison.Ordinal);
                if (sep > 0)
                {
                    container = pattern.Substring(0, sep);
                    pattern = pattern.Substring(sep + 2);
                }
            }
            var ex = new SearchExecutor(snap, req, pattern, container, ct);
            if (ex._matcher.IsEmpty) return resp;
            ex.Execute(resp);
            return resp;
        }

        private void Execute(SearchResponse resp)
        {
            bool symbolsWanted = _req.IncludeTypes || _req.IncludeSymbols;
            for (int si = 0; si < _snap.Bases.Length; si++)
            {
                _ct.ThrowIfCancellationRequested();
                var view = _snap.Bases[si];
                PrepareSegment(view.Segment);
                if (symbolsWanted) SearchSegmentSymbols(si, view);
                if (_req.IncludeFiles) SearchSegmentFiles(si, view);
            }
            _ct.ThrowIfCancellationRequested();
            if (_snap.Delta.Count > 0)
            {
                if (symbolsWanted) SearchDeltaSymbols();
                if (_req.IncludeFiles) SearchDeltaFiles();
            }

            if (_req.IncludeTypes) resp.Hits.AddRange(FinishSymbols(_types, ResultCategory.Type));
            if (_req.IncludeSymbols) resp.Hits.AddRange(FinishSymbols(_symbols, ResultCategory.Symbol));
            if (_req.IncludeFiles) resp.Hits.AddRange(FinishFiles());
            resp.NonProjectHitCount = _nonProject;
        }

        private void PrepareSegment(Segment seg)
        {
            _segContainer = _containerMatcher == null ? null : new Dictionary<uint, MatchResult>();
            _segRecent = null;
            if (_recent.Count == 0) return;
            _segRecent = new Dictionary<uint, int>();
            foreach (var kv in _recent)
            {
                int fi = seg.FindFile(kv.Key);
                if (fi >= 0) _segRecent[(uint)fi] = kv.Value;
            }
        }

        // ------------------------------------------------------------------ base segment symbols

        private void SearchSegmentSymbols(int si, SegmentView view)
        {
            var seg = view.Segment;
            _countOnly = !_req.IncludeNonProject && !seg.HasProjectFiles;
            _visited = null;
            if (_wildcard || _filter.Length == 0)
            {
                for (int n = 0; n < seg.NameCount; n++)
                {
                    if (CountCapReached()) return;
                    ProcessName(si, view, n, n);
                }
                return;
            }

            // Phase 1: exact / prefix candidates (also "A" + pattern etc. for UE type prefixes) from the
            // lowercase-sorted name order. Once the TopN holds enough prefix-quality candidates nothing outside these
            // ranges (at best a camel-hump match, scored ~15000 lower) can enter the results.
            _visited = new ulong[(seg.NameCount + 63) / 64];
            int counter = 0;
            ProcessPrefixRange(si, view, _filterUtf8, ref counter);
            var buf = new byte[_filterUtf8.Length + 1];
            _filterUtf8.CopyTo(buf, 1);
            foreach (char p in UnrealNaming.TypePrefixes)
            {
                buf[0] = (byte)char.ToLowerInvariant(p);
                ProcessPrefixRange(si, view, buf, ref counter);
            }
            if (HasEnoughPrefixResults() || CountCapReached()) return;

            // Phase 2: word-start initials (exact, prefix, camel hump) united with trigram intersection (substrings).
            // Typo candidates (tolerant search) always start with the pattern's first letter, so they are among the
            // initials; they are only examined while the strong results are too few (a mistyped name), which keeps
            // a correctly typed prefix as fast as before.
            _typoActive = _maxTypos > 0 && !HasEnoughStrongResults();
            _scratchA.Clear();
            foreach (var n in seg.InitialPostings(_filter[0])) _scratchA.Add(n);

            if (_filter.Length >= 3)
            {
                IntersectTrigrams(seg, _scratchB);
                int i = 0, j = 0;
                while (i < _scratchA.Count || j < _scratchB.Count)
                {
                    uint n;
                    if (j >= _scratchB.Count || (i < _scratchA.Count && _scratchA[i] < _scratchB[j])) n = _scratchA[i++];
                    else if (i >= _scratchA.Count || _scratchB[j] < _scratchA[i]) n = _scratchB[j++];
                    else
                    {
                        n = _scratchA[i++];
                        j++;
                    }
                    if (IsVisited(n)) continue;
                    if (CountCapReached()) return;
                    ProcessName(si, view, (int)n, counter++);
                }
                return;
            }

            // Short pattern: word-start candidates first; non word-start (substring-only) matches score below any
            // camel-hump match, so the full scan is needed only when there are not enough strong results yet.
            for (int k = 0; k < _scratchA.Count; k++)
            {
                uint n = _scratchA[k];
                if (IsVisited(n)) continue;
                if (CountCapReached()) return;
                ProcessName(si, view, (int)n, counter++);
            }
            if (HasEnoughStrongResults()) return;
            // v0.13.1: names outside the word-start initials only match weakly (substring, subsequence, typo). A category
            // whose list is already full of better scores cannot take any of them (TopN.Add would drop each one), so
            // skip matching its symbols; when that holds for every wanted category the scan is skipped. The floors only
            // rise while scanning, so checking them once here is safe. Not without IncludeNonProject: the scan then also
            // counts non-project hits. A one or two letter completion prefix scanned and matched every name of every
            // segment (~350k names, 60–120 ms on a 1.8M-symbol index).
            _skipWeakTypes = _req.IncludeNonProject && (!_req.IncludeTypes || _types.FloorScore() > WeakMatchCeiling);
            _skipWeakSymbols = _req.IncludeNonProject && (!_req.IncludeSymbols || _symbols.FloorScore() > WeakMatchCeiling);
            try
            {
                if (_skipWeakTypes && _skipWeakSymbols) return;
                int a = 0;
                for (int n = 0; n < seg.NameCount; n++)
                {
                    if (a < _scratchA.Count && _scratchA[a] == n)
                    {
                        a++;
                        continue;
                    }
                    if (IsVisited((uint)n)) continue;
                    if (CountCapReached()) return;
                    ProcessName(si, view, n, counter++);
                }
            }
            finally
            {
                _skipWeakTypes = _skipWeakSymbols = false;
            }
        }

        /// <summary>
        /// Best score a name outside the word-start initials can reach: such a name only matches as a substring, subsequence
        /// or typo (exact, prefix and camel-hump matches start at a word start), at most <see cref="FuzzyMatcher"/>'s substring
        /// score plus its word-start bonus, plus every bonus <see cref="ProcessName"/> can add (origin, kind, container, UE,
        /// callable, declaration, recent file).
        /// </summary>
        internal const int WeakMatchCeiling = 30000 + 2000 + 3000 + 600 + 1500 + 150 + CallableBonus + 50 + 2000;

        private bool _skipWeakTypes, _skipWeakSymbols;

        private void ProcessPrefixRange(int si, SegmentView view, byte[] lowerPrefix, ref int counter)
        {
            var range = view.Segment.NamesWithLowerPrefix(lowerPrefix);
            for (int k = 0; k < range.Length; k++)
            {
                uint n = range[k];
                if (IsVisited(n)) continue;
                _visited[n >> 6] |= 1UL << (int)(n & 63);
                if (CountCapReached()) return;
                ProcessName(si, view, (int)n, counter++, caseAware: false);
            }
        }

        private bool IsVisited(uint n) => _visited != null && (_visited[n >> 6] & (1UL << (int)(n & 63))) != 0;

        /// <summary>
        /// For a segment without project files searched with IncludeNonProject=false only the non-project count is
        /// needed; stop counting at a cap (NonProjectHitCount is then a lower bound).
        /// </summary>
        private bool CountCapReached() => _countOnly && _nonProject >= NonProjectCountCap;

        private bool HasEnoughPrefixResults()
        {
            bool types = !_req.IncludeTypes || _types.PrefixAdds >= _types.Capacity;
            bool syms = !_req.IncludeSymbols || _symbols.PrefixAdds >= _symbols.Capacity;
            return types && syms;
        }

        private bool HasEnoughStrongResults()
        {
            bool types = !_req.IncludeTypes || _types.StrongAdds >= _max;
            bool syms = !_req.IncludeSymbols || _symbols.StrongAdds >= _max;
            return types && syms;
        }

        private void IntersectTrigrams(Segment seg, List<uint> result)
        {
            result.Clear();
            var keys = new HashSet<ulong>();
            NameKeys.Trigrams(_filter, keys);
            var ordered = new List<(ulong key, int len)>(keys.Count);
            foreach (var k in keys)
            {
                int len = seg.TrigramPostings(k).Length;
                if (len == 0) return;
                ordered.Add((k, len));
            }
            ordered.Sort((x, y) => x.len.CompareTo(y.len));
            var first = seg.TrigramPostings(ordered[0].key);
            int pos = 0;
            uint value = 0;
            while (pos < first.Length)
            {
                value += Varint.Read(first, ref pos);
                result.Add(value);
            }
            for (int t = 1; t < ordered.Count && result.Count > 0; t++)
            {
                // merge-intersect with the next (longer) stream, decoding it lazily
                var other = seg.TrigramPostings(ordered[t].key);
                int w = 0, p = 0;
                uint cur = 0;
                bool has = false;
                for (int r = 0; r < result.Count; r++)
                {
                    uint want = result[r];
                    while ((!has || cur < want) && p < other.Length)
                    {
                        cur = has ? cur + Varint.Read(other, ref p) : Varint.Read(other, ref p);
                        has = true;
                    }
                    if (has && cur == want) result[w++] = want;
                    else if (cur < want) break; // stream exhausted
                }
                result.RemoveRange(w, result.Count - w);
            }
        }

        /// <param name="caseAware">
        /// True outside the exact/prefix phase: every remaining match kind compares with FuzzyMatcher's CharEq, where an
        /// uppercase pattern character only matches the same uppercase character, so a case-aware subsequence test on
        /// the original name is a valid (and much tighter) filter. Exact matches are case-insensitive, which is why the
        /// prefix phase uses the lowercase test.
        /// </param>
        private void ProcessName(int si, SegmentView view, int n, int counter, bool caseAware = true)
        {
            if ((counter & CancelCheckMask) == 0) _ct.ThrowIfCancellationRequested();
            var seg = view.Segment;
            var entry = seg.Names[n];
            if (entry.SymCount == 0) return;
            if (_tolerant)
            {
                var lower = seg.NameLower(n);
                if (!Subsequence(lower, _filterUtf8) && !(_typoActive && TypoCandidate(lower, _filterUtf8, _maxTypos))) return;
            }
            else if (caseAware && _caseFilter != null)
            {
                if (!CaseAwareSubsequence(seg.Strings.GetBytes((uint)n + 1), _caseFilter)) return;
            }
            else if (!Subsequence(seg.NameLower(n), _filterUtf8)) return;

            string name = null;
            MatchResult plain = null, unreal = null;
            var syms = seg.SymbolsOfName(n);
            var recs = seg.Symbols;
            var files = seg.Files;
            for (int k = 0; k < syms.Length; k++)
            {
                ref readonly var r = ref recs[(int)syms[k]];
                var kind = r.SymbolKind;
                if (kind == SymbolKind.Namespace) continue;
                bool isType = IsTypeKind(kind);
                if (isType ? !_req.IncludeTypes : !_req.IncludeSymbols) continue;
                if (isType ? _skipWeakTypes : _skipWeakSymbols) continue;
                if (_req.RequireUe != UeFlags.None && (r.UeFlags & _req.RequireUe) == 0) continue;
                if (view.IsDead(r.FileId)) continue;

                name ??= seg.GetString(r.NameId);
                var m = isType ? (unreal ??= _matcher.MatchUnreal(name)) : (plain ??= _matcher.Match(name));
                if (!m.IsMatch) continue;
                if (_req.Exact && m.Kind != MatchKind.Exact) continue;

                int containerBonus = 0;
                if (_containerMatcher != null)
                {
                    if (r.ContainerId == 0) continue;
                    if (!_segContainer.TryGetValue(r.ContainerId, out var cm))
                    {
                        cm = _containerMatcher.MatchUnreal(LastSegment(seg.GetString(r.ContainerId)));
                        _segContainer[r.ContainerId] = cm;
                    }
                    if (!cm.IsMatch) continue;
                    containerBonus = ContainerBonus(cm);
                }

                ref readonly var f = ref files[(int)r.FileId];
                if (!_req.IncludeNonProject && !f.IsProject)
                {
                    _nonProject++;
                    continue;
                }

                int score = m.Score + OriginBonus(f.ItemOrigin) + KindBonus(kind) + containerBonus;
                if (r.Ue != 0) score += 150;
                if (_req.PreferCallable && IsCallable(kind)) score += CallableBonus;
                if (!r.IsDefinition && (kind == SymbolKind.Method || kind == SymbolKind.Function)) score += 50;
                if (_segRecent != null && _segRecent.TryGetValue(r.FileId, out int rank)) score += RecentBoost(rank, 2000, 40);

                (isType ? _types : _symbols).Add(new Candidate
                {
                    Source = si, Index = (int)syms[k], Name = name, Score = score, Match = m,
                    PathHash = StringPoolBuilder.Hash(seg.Strings.GetBytes(f.PathId)), Line = r.Line, Offset = (int)r.Offset,
                });
            }
        }

        // ------------------------------------------------------------------ delta symbols

        private void SearchDeltaSymbols()
        {
            int counter = 0;
            foreach (var df in _snap.DeltaSorted)
            {
                int rank = -1;
                if (_recent.Count > 0 && _recent.TryGetValue(df.Key, out int rr)) rank = rr;
                for (int i = 0; i < df.Decls.Length; i++)
                {
                    if ((counter++ & CancelCheckMask) == 0) _ct.ThrowIfCancellationRequested();
                    ref readonly var d = ref df.Decls[i];
                    if (d.Kind == SymbolKind.Namespace) continue;
                    bool isType = IsTypeKind(d.Kind);
                    if (isType ? !_req.IncludeTypes : !_req.IncludeSymbols) continue;
                    if (_req.RequireUe != UeFlags.None && (d.Ue & _req.RequireUe) == 0) continue;
                    // Tolerant: the delta (open / changed files) is small, the matcher decides typos directly.
                    if (!_tolerant && !Subsequence(df.NameLower[i], _filter)) continue;
                    var m = isType ? _matcher.MatchUnreal(d.Name) : _matcher.Match(d.Name);
                    if (!m.IsMatch) continue;
                    if (_req.Exact && m.Kind != MatchKind.Exact) continue;
                    int containerBonus = 0;
                    if (_containerMatcher != null)
                    {
                        if (string.IsNullOrEmpty(d.Container)) continue;
                        var cm = _containerMatcher.MatchUnreal(LastSegment(d.Container));
                        if (!cm.IsMatch) continue;
                        containerBonus = ContainerBonus(cm);
                    }
                    if (!_req.IncludeNonProject && !df.IsProject)
                    {
                        _nonProject++;
                        continue;
                    }
                    int score = m.Score + OriginBonus(df.Source.Origin) + KindBonus(d.Kind) + containerBonus;
                    if (d.Ue != UeFlags.None) score += 150;
                    if (_req.PreferCallable && IsCallable(d.Kind)) score += CallableBonus;
                    if (!d.IsDefinition && (d.Kind == SymbolKind.Method || d.Kind == SymbolKind.Function)) score += 50;
                    if (rank >= 0) score += RecentBoost(rank, 2000, 40);
                    (isType ? _types : _symbols).Add(new Candidate
                    {
                        Source = -1, Index = i, Delta = df, Name = d.Name, Score = score, Match = m,
                        PathHash = df.PathHash, Line = Math.Clamp(d.Line, 0, SymbolRecord.MaxLine), Offset = Math.Max(0, d.Offset),
                    });
                }
            }
        }

        // ------------------------------------------------------------------ files

        private void SearchSegmentFiles(int si, SegmentView view)
        {
            var seg = view.Segment;
            var files = seg.Files;
            for (int fi = 0; fi < files.Length; fi++)
            {
                if ((fi & 1023) == 0) _ct.ThrowIfCancellationRequested();
                if (view.IsDead((uint)fi)) continue;
                if (!_req.IncludeNonProject && !seg.HasProjectFiles && _nonProject >= NonProjectCountCap) return;
                if (!Subsequence(seg.FileNameLower(fi), _filterUtf8)) continue;
                ref readonly var f = ref files[fi];
                string name = seg.GetString(f.FileNameId);
                var m = _matcher.Match(name);
                if (!m.IsMatch) continue;
                if (!_req.IncludeNonProject && !f.IsProject)
                {
                    _nonProject++;
                    continue;
                }
                int score = m.Score + OriginBonus(f.ItemOrigin) + ExtensionBonus(name);
                if (_segRecent != null && _segRecent.TryGetValue((uint)fi, out int rank)) score += RecentBoost(rank, 2500, 50);
                _files.Add(new Candidate { Source = si, Index = fi, Name = name, Score = score, Match = m, PathHash = StringPoolBuilder.Hash(seg.Strings.GetBytes(f.PathId)) });
            }
        }

        private void SearchDeltaFiles()
        {
            foreach (var df in _snap.DeltaSorted)
            {
                if (!Subsequence(df.FileNameLower, _filter)) continue;
                string name = System.IO.Path.GetFileName(df.Source.Path);
                var m = _matcher.Match(name);
                if (!m.IsMatch) continue;
                if (!_req.IncludeNonProject && !df.IsProject)
                {
                    _nonProject++;
                    continue;
                }
                int score = m.Score + OriginBonus(df.Source.Origin) + ExtensionBonus(name);
                if (_recent.TryGetValue(df.Key, out int rank)) score += RecentBoost(rank, 2500, 50);
                _files.Add(new Candidate { Source = -1, Delta = df, Name = name, Score = score, Match = m, PathHash = df.PathHash });
            }
        }

        // ------------------------------------------------------------------ results

        /// <summary>
        /// The candidates as hits, best first. One entity is one row: the declaration and the definition of a function
        /// collapse (the better scored one, normally the declaration, stays), but what only shares a name does not —
        /// overloads are told apart by their parameter types, and a name defined in several files (a static helper in
        /// ten .cpp files, a macro defined per platform, a specialisation per type) gets a row per defining file.
        /// A pasted call with parameter types ("Foo(EBar") adds a bonus to the overloads whose parameter list has them.
        /// The signature and the definition flag are only known once a candidate is materialised, so the bounded
        /// candidate set (at most 3 × max) is materialised first.
        /// </summary>
        private List<SearchHit> FinishSymbols(TopN top, ResultCategory cat)
        {
            var bag = top.Items;
            bag.Sort(CompareCandidates);
            var scored = new List<(Candidate C, SymbolInfo Info, string Key, int Score, int Order)>(bag.Count);
            var definitionFiles = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            for (int i = 0; i < bag.Count; i++)
            {
                if ((i & 63) == 0) _ct.ThrowIfCancellationRequested();
                var info = Materialize(bag[i]);
                bool callable = IsCallable(info.Kind);
                int bonus = _hints != null && callable ? HintBonus(ParameterList(info.Signature), _hints) : 0;
                string key = DedupeKey(info, callable ? ParameterKey(info.Signature) : null);
                if (info.IsDefinition && info.Location?.FilePath != null)
                {
                    if (!definitionFiles.TryGetValue(key, out var files)) definitionFiles[key] = files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    files.Add(info.Location.FilePath);
                }
                scored.Add((bag[i], info, key, bag[i].Score + bonus, i));
            }
            if (_hints != null) scored.Sort((a, b) => b.Score != a.Score ? b.Score.CompareTo(a.Score) : a.Order.CompareTo(b.Order));

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var hits = new List<SearchHit>();
            foreach (var s in scored)
            {
                string key = s.Key;
                if (definitionFiles.TryGetValue(key, out var files) && files.Count > 1)
                {
                    // defined in several files: those are different things with one name — a row per defining file
                    if (!s.Info.IsDefinition || s.Info.Location?.FilePath == null) continue;
                    key += "|" + s.Info.Location.FilePath.ToLowerInvariant();
                }
                if (!seen.Add(key)) continue;
                hits.Add(new SearchHit { Category = cat, Score = s.Score, Highlights = Flatten(s.C.Match), Symbol = s.Info });
                if (hits.Count >= _max) break;
            }
            return hits;
        }

        private SymbolInfo Materialize(in Candidate c) =>
            c.Source >= 0 ? Dto.Symbol(_snap.Bases[c.Source].Segment, (uint)c.Index) : Dto.Symbol(c.Delta, c.Index);

        private static string DedupeKey(SymbolInfo info, string parameters) =>
            info.Kind + "|" + info.Container + "|" + info.Name +
            (info.Kind == SymbolKind.Class || info.Kind == SymbolKind.Struct ? "|" + info.Location.FilePath : "") +
            (parameters == null ? "" : "|" + parameters);

        private List<SearchHit> FinishFiles()
        {
            var bag = _files.Items;
            bag.Sort(CompareCandidates);
            var hits = new List<SearchHit>();
            foreach (var c in bag)
            {
                var item = c.Source >= 0 ? Dto.File(_snap.Bases[c.Source].Segment, c.Index).ToFileItem() : c.Delta.ToIndexedFile().ToFileItem();
                hits.Add(new SearchHit { Category = ResultCategory.File, Score = c.Score, Highlights = Flatten(c.Match), File = item });
                if (hits.Count >= _max) break;
            }
            return hits;
        }

        private static int CompareCandidates(Candidate a, Candidate b)
        {
            int c = b.Score.CompareTo(a.Score);
            if (c != 0) return c;
            c = a.Name.Length.CompareTo(b.Name.Length);
            if (c != 0) return c;
            c = string.CompareOrdinal(a.Name, b.Name);
            if (c != 0) return c;
            c = a.PathHash.CompareTo(b.PathHash);
            if (c != 0) return c;
            c = a.Line.CompareTo(b.Line);
            return c != 0 ? c : a.Offset.CompareTo(b.Offset);
        }

        // ------------------------------------------------------------------ helpers

        internal static bool IsTypeKind(SymbolKind k) =>
            k == SymbolKind.Class || k == SymbolKind.Struct || k == SymbolKind.Enum || k == SymbolKind.Union || k == SymbolKind.Typedef ||
            k == SymbolKind.Delegate;

        internal static int OriginBonus(ItemOrigin o) => o switch
        {
            ItemOrigin.Project => 3000,
            ItemOrigin.ProjectPlugin => 2500,
            ItemOrigin.Engine => 0,
            ItemOrigin.EnginePlugin => -300,
            _ => -1500,
        };

        private static int KindBonus(SymbolKind k) => k switch
        {
            SymbolKind.Class => 600,
            SymbolKind.Struct => 600,
            SymbolKind.Enum => 500,
            SymbolKind.Delegate => 400,
            SymbolKind.Typedef => 300,
            SymbolKind.Method => 200,
            SymbolKind.Function => 200,
            SymbolKind.Field => 100,
            _ => 0,
        };

        /// <summary>Above the field / method kind difference (100), below the project / engine difference (3000).</summary>
        private const int CallableBonus = 400;

        /// <summary>Per matched parameter hint; four hints outweigh nothing but equal-quality name matches.</summary>
        private const int HintBonusStep = 500;

        internal static bool IsCallable(SymbolKind k) =>
            k == SymbolKind.Method || k == SymbolKind.Function || k == SymbolKind.Constructor || k == SymbolKind.Macro || k == SymbolKind.Delegate;

        private static string[] NormalizeHints(string[] hints)
        {
            if (hints == null || hints.Length == 0) return null;
            var list = new List<string>(hints.Length);
            foreach (var h in hints)
            {
                string t = h?.Trim().ToLowerInvariant();
                if (!string.IsNullOrEmpty(t) && t.Length <= 128 && !list.Contains(t) && list.Count < 8) list.Add(t);
            }
            return list.Count == 0 ? null : list.ToArray();
        }

        /// <summary>The text between the parentheses of a rendered signature ("void AFoo::Bar(int32 X) const" → "int32 X"); null without one.</summary>
        internal static string ParameterList(string signature)
        {
            if (string.IsNullOrEmpty(signature)) return null;
            int open = signature.IndexOf('(');
            if (open < 0) return null;
            int depth = 0;
            for (int i = open; i < signature.Length; i++)
            {
                if (signature[i] == '(') depth++;
                else if (signature[i] == ')' && --depth == 0) return signature.Substring(open + 1, i - open - 1);
            }
            return signature.Substring(open + 1);
        }

        /// <summary>
        /// The parameter types of a rendered signature without names, default values and blanks
        /// ("int32 X, const FString&amp; Name = TEXT(\"a\")" → "int32,constFString&amp;"): the declaration and the definition
        /// of one overload give the same key even when they name a parameter differently; two overloads do not.
        /// </summary>
        internal static string ParameterKey(string signature)
        {
            string list = ParameterList(signature);
            if (list == null) return string.Empty;
            var sb = new StringBuilder(list.Length);
            int depth = 0, start = 0;
            for (int i = 0; i <= list.Length; i++)
            {
                char c = i < list.Length ? list[i] : ',';
                if (c == '(' || c == '<' || c == '[' || c == '{') depth++;
                else if ((c == ')' || c == '>' || c == ']' || c == '}') && depth > 0) depth--;
                if (i < list.Length && (depth != 0 || c != ',')) continue;
                if (sb.Length > 0) sb.Append(',');
                AppendParameterType(sb, list, start, i);
                start = i + 1;
            }
            return sb.ToString();
        }

        /// <summary>One parameter without its default value, its name (a trailing identifier after the type) and blanks.</summary>
        private static void AppendParameterType(StringBuilder sb, string list, int start, int end)
        {
            int depth = 0;
            for (int i = start; i < end; i++)
            {
                char c = list[i];
                if (c == '(' || c == '<' || c == '[' || c == '{') depth++;
                else if ((c == ')' || c == '>' || c == ']' || c == '}') && depth > 0) depth--;
                else if (c == '=' && depth == 0)
                {
                    end = i;
                    break;
                }
            }
            while (end > start && char.IsWhiteSpace(list[end - 1])) end--;
            while (start < end && char.IsWhiteSpace(list[start])) start++;
            int name = end;
            while (name > start && (char.IsLetterOrDigit(list[name - 1]) || list[name - 1] == '_')) name--;
            // "const FString& Name" / "int32 X" / "UObject* Outer": the last identifier is the name when a type precedes it
            if (name < end && name > start)
            {
                char before = list[name - 1];
                if (before == ' ' || before == '\t' || before == '&' || before == '*' || before == '>') end = name;
            }
            for (int i = start; i < end; i++)
                if (!char.IsWhiteSpace(list[i])) sb.Append(list[i]);
        }

        /// <summary>Bonus for the hints found, case-insensitive, at the start of a word of the parameter list ("ESPLEInstanceFilte" finds "ESPLEInstanceFilter Filter").</summary>
        internal static int HintBonus(string parameterList, string[] lowerHints)
        {
            if (string.IsNullOrEmpty(parameterList) || lowerHints == null) return 0;
            int found = 0;
            foreach (var h in lowerHints)
            {
                for (int i = parameterList.IndexOf(h, StringComparison.OrdinalIgnoreCase); i >= 0;
                     i = parameterList.IndexOf(h, i + 1, StringComparison.OrdinalIgnoreCase))
                {
                    if (i > 0 && (char.IsLetterOrDigit(parameterList[i - 1]) || parameterList[i - 1] == '_')) continue;
                    found++;
                    break;
                }
            }
            return Math.Min(found, 4) * HintBonusStep;
        }

        private static int ContainerBonus(MatchResult cm) => cm.Kind == MatchKind.Exact ? 1500 : cm.Kind == MatchKind.Prefix ? 800 : 0;

        private static int RecentBoost(int rank, int max, int step) => Math.Max(0, max - rank * step);

        private static int ExtensionBonus(string fileName)
        {
            return fileName.EndsWith(".h", StringComparison.OrdinalIgnoreCase) || fileName.EndsWith(".cpp", StringComparison.OrdinalIgnoreCase) ? 200 : 0;
        }

        internal static string LastSegment(string container)
        {
            if (container == null) return null;
            int i = container.LastIndexOf("::", StringComparison.Ordinal);
            return i < 0 ? container : container.Substring(i + 2);
        }

        internal static bool Subsequence(ReadOnlySpan<byte> text, ReadOnlySpan<byte> sub)
        {
            if (sub.Length == 0) return true;
            if (text.Length < sub.Length) return false;
            int j = 0;
            byte want = sub[0];
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] != want) continue;
                if (++j == sub.Length) return true;
                want = sub[j];
            }
            return false;
        }

        /// <summary>
        /// Subsequence test with <see cref="FuzzyMatcher"/>'s CharEq semantics on ASCII: a lowercase pattern letter
        /// matches either case, anything else matches only itself. Non-ASCII name bytes never match.
        /// </summary>
        internal static bool CaseAwareSubsequence(ReadOnlySpan<byte> name, ReadOnlySpan<byte> pattern)
        {
            if (pattern.Length == 0) return true;
            int j = 0;
            byte p = pattern[0];
            byte alt = p >= (byte)'a' && p <= (byte)'z' ? (byte)(p - 32) : p;
            for (int i = 0; i < name.Length; i++)
            {
                byte b = name[i];
                if (b != p && b != alt) continue;
                if (++j == pattern.Length) return true;
                p = pattern[j];
                alt = p >= (byte)'a' && p <= (byte)'z' ? (byte)(p - 32) : p;
            }
            return false;
        }

        /// <summary>
        /// Cheap typo prefilter on lowercase UTF-8: the pattern is within <paramref name="max"/> edits (insert / delete /
        /// substitute / swap adjacent) of a leading part of the name, or of the name without its first letter (UE type
        /// prefix). Over-accepting is fine: <see cref="FuzzyMatcher"/> decides.
        /// </summary>
        internal static bool TypoCandidate(ReadOnlySpan<byte> lower, ReadOnlySpan<byte> pattern, int max)
        {
            if (pattern.Length == 0 || pattern.Length > MaxTypoPattern || lower.Length == 0) return false;
            if (lower[0] == pattern[0] && TypoWithin(lower, pattern, max)) return true;
            return lower.Length > 1 && lower[1] == pattern[0] && TypoWithin(lower.Slice(1), pattern, max);
        }

        private static bool TypoWithin(ReadOnlySpan<byte> name, ReadOnlySpan<byte> p, int max)
        {
            int m = p.Length;
            int n = Math.Min(name.Length, m + max);
            if (n < m - max) return false;
            Span<int> a = stackalloc int[m + 1], b = stackalloc int[m + 1], c = stackalloc int[m + 1];
            Span<int> prev2 = a, prev = b, cur = c;
            for (int i = 0; i <= m; i++) prev[i] = i;
            for (int j = 1; j <= n; j++)
            {
                cur[0] = j;
                int rowMin = j;
                byte nc = name[j - 1];
                for (int i = 1; i <= m; i++)
                {
                    int v = Math.Min(Math.Min(prev[i] + 1, cur[i - 1] + 1), prev[i - 1] + (p[i - 1] == nc ? 0 : 1));
                    if (i > 1 && j > 1 && p[i - 1] == name[j - 2] && p[i - 2] == nc) v = Math.Min(v, prev2[i - 2] + 1);
                    cur[i] = v;
                    if (v < rowMin) rowMin = v;
                }
                if (cur[m] <= max) return true;
                if (rowMin > max) return false;
                var t = prev2;
                prev2 = prev;
                prev = cur;
                cur = t;
            }
            return false;
        }

        internal static bool Subsequence(string text, string sub)
        {
            if (sub.Length == 0) return true;
            int j = 0;
            for (int i = 0; i < text.Length; i++)
                if (text[i] == sub[j] && ++j == sub.Length) return true;
            return false;
        }

        private static Dictionary<string, int> BuildRecentMap(string[] recent)
        {
            var map = new Dictionary<string, int>(StringComparer.Ordinal);
            if (recent == null) return map;
            for (int i = 0; i < recent.Length; i++)
            {
                if (string.IsNullOrEmpty(recent[i])) continue;
                string key = PathKey.Normalize(recent[i]);
                if (!map.ContainsKey(key)) map[key] = i;
            }
            return map;
        }

        private static int[] Flatten(MatchResult m)
        {
            var arr = new int[m.Ranges.Count * 2];
            for (int i = 0; i < m.Ranges.Count; i++)
            {
                arr[i * 2] = m.Ranges[i].Start;
                arr[i * 2 + 1] = m.Ranges[i].Length;
            }
            return arr;
        }

        /// <summary>Keeps (roughly) the N best candidates; trims to N whenever it grows past 2N.</summary>
        internal sealed class TopN
        {
            private readonly int _n;
            private readonly List<Candidate> _items = new List<Candidate>();
            private int _minScore = int.MinValue;

            public TopN(int n) => _n = n;

            public int Capacity => _n;

            /// <summary>Number of exact/prefix/camel-hump candidates offered so far.</summary>
            public int StrongAdds { get; private set; }

            /// <summary>Number of exact/prefix candidates offered so far.</summary>
            public int PrefixAdds { get; private set; }

            public List<Candidate> Items
            {
                get
                {
                    Trim();
                    return _items;
                }
            }

            public void Add(in Candidate c)
            {
                if (c.Match.Kind >= MatchKind.CamelHump) StrongAdds++;
                if (c.Match.Kind >= MatchKind.Prefix) PrefixAdds++;
                if (_items.Count >= _n && c.Score <= _minScore) return;
                _items.Add(c);
                if (_items.Count > _n * 2) Trim();
            }

            /// <summary>
            /// Score a candidate has to beat to stay once the list is full (int.MinValue while it is not): the n-th best so
            /// far. Read-only, so the list keeps the arrival order that equal scores depend on.
            /// </summary>
            public int FloorScore()
            {
                if (_items.Count < _n) return int.MinValue;
                var scores = new int[_items.Count];
                for (int i = 0; i < scores.Length; i++) scores[i] = _items[i].Score;
                Array.Sort(scores);
                return scores[scores.Length - _n];
            }

            private void Trim()
            {
                if (_items.Count <= _n) return;
                _items.Sort(CompareCandidates);
                _items.RemoveRange(_n, _items.Count - _n);
                _minScore = _items[_items.Count - 1].Score;
            }
        }
    }
}
