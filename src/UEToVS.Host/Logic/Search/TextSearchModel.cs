using System;
using System.Collections.Generic;
using System.IO;
using UEToVS.Contracts;
using UEToVS.Core.Query;
using UEToVS.Host.Logic.Localization;
using UiGlyph = UEToVS.UI.Logic.SymbolKind;

namespace UEToVS.Host.Logic.Search
{
    /// <summary>
    /// v0.13.0 "Text" tab of Search Everywhere (IDEA's Text tab): the input is looked for literally in the indexed
    /// sources, one row per line that contains it. Pure: the host does the RPC.
    /// </summary>
    public static class TextSearchModel
    {
        public const int MinLength = 2;
        public const string Prefix = "/text";

        /// <summary>
        /// Does this input run as a text search? On the Text tab everything does, except another tab's "/xxx" prefix
        /// and the prefix list ("/"); on any other tab only "/text …".
        /// </summary>
        public static bool IsTextQuery(string raw, SearchQuery q, SearchTab selected)
        {
            if (q != null && q.TabOverride == SearchTab.Text) return true;
            if (selected != SearchTab.Text || q == null) return false;
            return !q.TabOverride.HasValue && !q.IsPrefixCommandListing;
        }

        /// <summary>The text to find: the input as typed (it is not a name pattern, nothing is normalized), without "/text".</summary>
        public static string TextOf(string raw)
        {
            string s = raw ?? string.Empty;
            string t = s.TrimStart();
            if (t.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && (t.Length == Prefix.Length || char.IsWhiteSpace(t[Prefix.Length])))
                s = t.Length == Prefix.Length ? string.Empty : t.Substring(Prefix.Length + 1);
            return s.Trim('\r', '\n');
        }

        public static TextSearchRequest BuildRequest(string text, SearchOptions o, bool matchCase, bool wholeWord) => new TextSearchRequest
        {
            Text = text,
            MatchCase = matchCase,
            WholeWord = wholeWord,
            IncludeNonProject = o != null && o.IncludeNonProject,
            MaxResults = Math.Max(10, o?.MaxResultsPerCategory ?? 200),
        };

        /// <summary>Rider's rule for the other tabs, here on candidates: nothing in the project, maybe something outside.</summary>
        public static bool ShouldFallBackToNonProject(SearchOptions o, TextSearchResponse r) =>
            o != null && !o.IncludeNonProject && r != null && r.Hits.Count == 0 && r.NonProjectCandidates > 0;

        public static SearchRowSet BuildRows(TextSearchResponse resp, SearchOptions o)
        {
            var set = new SearchRowSet();
            if (resp == null) return set;
            foreach (var h in resp.Hits)
            {
                string preview = h.Preview ?? string.Empty;
                int start = Math.Max(0, Math.Min(h.PreviewColumn, preview.Length));
                int length = Math.Max(0, Math.Min(h.Length, preview.Length - start));
                set.Rows.Add(new SearchRow
                {
                    Kind = SearchRowKind.Text,
                    Title = preview,
                    Highlights = length > 0 ? new[] { start, length } : Array.Empty<int>(),
                    Detail = SearchEverywhereModel.ShortDir(h.FilePath, o?.ProjectRoot),
                    Right = Path.GetFileName(h.FilePath) + ":" + (h.Line + 1),
                    Glyph = UiGlyph.File,
                    FilePath = h.FilePath,
                    Line = h.Line,
                    Column = h.Column,
                    MatchLength = h.Length,
                    IsNonProject = !SearchEverywhereModel.IsProject(h.Origin),
                });
            }
            set.TabCounts[SearchEverywhereModel.TabId(SearchTab.Text)] = resp.Hits.Count;
            return set;
        }

        /// <summary>The footer: index state first (results may be incomplete), then how much was found and what was left out.</summary>
        public static string StatusFor(TextSearchResponse resp, SearchOptions o, bool fellBack)
        {
            if (resp == null) return null;
            if (resp.State == TextIndexState.Disabled) return FeatureStrings.TextIndexDisabled;
            var parts = new List<string>();
            if (resp.State == TextIndexState.Building) parts.Add(FeatureStrings.TextIndexBuilding(resp.FilesDone, resp.FilesTotal));
            if (resp.TooShort)
            {
                parts.Add(FeatureStrings.TextTooShort);
                return string.Join(" · ", parts);
            }
            if (resp.Truncated) parts.Add(FeatureStrings.TextTruncated(resp.Hits.Count));
            else if (resp.Hits.Count > 0) parts.Add(FeatureStrings.TextSummary(resp.Hits.Count, resp.FilesWithHits));
            if (fellBack) parts.Add(FeatureStrings.ShowingNonProject);
            else if (o != null && !o.IncludeNonProject && resp.NonProjectCandidates > 0) parts.Add(FeatureStrings.TextMoreNonProject(resp.NonProjectCandidates));
            return parts.Count == 0 ? null : string.Join(" · ", parts);
        }
    }
}
