using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace UEToVS.Core.Query
{
    public enum SearchTab
    {
        All,
        Types,
        Files,
        Symbols,
        Actions,
        Text,
        Assets,
    }

    /// <summary>
    /// Parsed Search Everywhere input. Handles "File.cpp:120:8", "AActor::Tick", "AActor.Tick",
    /// path fragments ("Engine/Ren/SceneRen") and "/types foo" style prefix commands. Pasted code, compiler output,
    /// stack frames, "#include" lines and asset paths go through <see cref="QueryNormalizer"/> first.
    /// </summary>
    public sealed class SearchQuery
    {
        private static readonly Regex LineSuffix = new Regex(@"(?<!:):(\d+)(?::(\d+))?$", RegexOptions.Compiled);

        public static readonly IReadOnlyDictionary<string, SearchTab> PrefixCommands = new Dictionary<string, SearchTab>(StringComparer.OrdinalIgnoreCase)
        {
            ["/all"] = SearchTab.All,
            ["/types"] = SearchTab.Types,
            ["/classes"] = SearchTab.Types,
            ["/files"] = SearchTab.Files,
            ["/symbols"] = SearchTab.Symbols,
            ["/actions"] = SearchTab.Actions,
            ["/text"] = SearchTab.Text,
            ["/assets"] = SearchTab.Assets,
        };

        private static readonly HashSet<string> FileExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "h", "hpp", "hh", "hxx", "inl", "c", "cc", "cpp", "cxx", "cs", "ini", "usf", "ush", "uproject", "uplugin",
            "json", "txt", "md", "xml", "py", "lua", "hlsl", "uasset", "umap", "generated", "natvis", "vsct", "xaml",
        };

        public string Raw { get; private set; }

        /// <summary>The tab requested by a "/xxx" prefix, if any.</summary>
        public SearchTab? TabOverride { get; private set; }

        /// <summary>True while the user has typed only "/" or a partial prefix command.</summary>
        public bool IsPrefixCommandListing { get; private set; }

        /// <summary>The name pattern to match (last segment).</summary>
        public string Pattern { get; private set; } = string.Empty;

        /// <summary>Qualifier before "::" or "." (e.g. "AActor" in "AActor::Tick"), or null.</summary>
        public string Container { get; private set; }

        /// <summary>Directory fragments when the input looks like a path.</summary>
        public IReadOnlyList<string> PathFragments { get; private set; } = Array.Empty<string>();

        public bool LooksLikeFile { get; private set; }

        /// <summary>1-based line, or null.</summary>
        public int? Line { get; private set; }

        /// <summary>1-based column, or null.</summary>
        public int? Column { get; private set; }

        /// <summary>The <see cref="QueryNormalizer"/> shape that applied ("plain" = typed as a name); for the log.</summary>
        public string Shape { get; private set; } = QueryNormalizer.PlainShape;

        /// <summary>Type names from a pasted parameter list: they rank overloads, they never filter.</summary>
        public IReadOnlyList<string> ParameterHints { get; private set; } = Array.Empty<string>();

        /// <summary>The input had a call / parameter list ("Foo("): functions first.</summary>
        public bool CallLike { get; private set; }

        /// <summary>"Name" in quotes: whole-name matches only.</summary>
        public bool IsExact { get; private set; }

        /// <summary>":120": go to that line of the current file (<see cref="Line"/> / <see cref="Column"/>).</summary>
        public bool CurrentFileLine { get; private set; }

        /// <summary>The full path when the input was an absolute path ("D:\Proj\Source\Foo.cpp"), with '\' separators.</summary>
        public string AbsolutePath { get; private set; }

        /// <summary>"/Game/UI/WBP_Main" when the input was an asset path.</summary>
        public string AssetPath { get; private set; }

        /// <summary>
        /// Other readings of the same input, tried in order when this one finds nothing: the normalizer's alternatives
        /// ("Obj.Func(" with Obj as the class, the template argument of "TArray&lt;FName&gt;", the function of a stack
        /// frame) and, for a qualified name, the name without its container.
        /// </summary>
        public IReadOnlyList<SearchQuery> Alternatives { get; private set; } = Array.Empty<SearchQuery>();

        /// <summary>What this reading searches for, for the "showing results for …" note.</summary>
        public string Display => AbsolutePath ?? (Container == null ? Pattern : Container + "::" + Pattern);

        public bool IsEmpty => Pattern.Length == 0 && Container == null && PathFragments.Count == 0;

        internal static bool IsKnownExtension(string ext) => !string.IsNullOrEmpty(ext) && FileExtensions.Contains(ext.TrimStart('.'));

        public static SearchQuery Parse(string text)
        {
            var q = new SearchQuery { Raw = text ?? string.Empty };
            string s = q.Raw.Trim();

            if (s.StartsWith("/", StringComparison.Ordinal) && !QueryNormalizer.LooksLikeAssetPath(s))
            {
                int space = s.IndexOf(' ');
                string cmd = space < 0 ? s : s.Substring(0, space);
                if (PrefixCommands.TryGetValue(cmd, out var tab))
                {
                    q.TabOverride = tab;
                    s = space < 0 ? string.Empty : s.Substring(space + 1).Trim();
                }
                else if (space < 0)
                {
                    q.IsPrefixCommandListing = true;
                    return q;
                }
            }

            var n = QueryNormalizer.Normalize(s);
            q.Shape = n.Shape;
            q.ParameterHints = n.ParameterHints.ToArray();
            q.CallLike = n.CallLike;
            q.IsExact = n.IsExact;
            q.CurrentFileLine = n.CurrentFileLine;
            q.AssetPath = n.AssetPath;
            q.Line = n.Line;
            q.Column = n.Column;
            ParseName(q, n.Text, n.IsFile);

            var alternatives = new List<SearchQuery>();
            foreach (string alt in n.Alternatives)
            {
                var a = new SearchQuery { Raw = q.Raw, TabOverride = q.TabOverride, Shape = q.Shape, ParameterHints = q.ParameterHints, CallLike = q.CallLike };
                ParseName(a, alt, false);
                if (!a.IsEmpty && !SameName(a, q)) alternatives.Add(a);
            }
            if (q.Container != null && q.Pattern.Length > 0)
            {
                // "UFoo::Bar" with nothing found: the member may be inherited or the class mistyped.
                var bare = new SearchQuery
                {
                    Raw = q.Raw, TabOverride = q.TabOverride, Shape = q.Shape, ParameterHints = q.ParameterHints, CallLike = q.CallLike,
                    Pattern = q.Pattern,
                };
                if (!alternatives.Exists(a => SameName(a, bare))) alternatives.Add(bare);
            }
            q.Alternatives = alternatives;
            return q;
        }

        private static bool SameName(SearchQuery a, SearchQuery b) =>
            string.Equals(a.Pattern, b.Pattern, StringComparison.Ordinal) && string.Equals(a.Container, b.Container, StringComparison.Ordinal) &&
            string.Equals(a.AbsolutePath, b.AbsolutePath, StringComparison.OrdinalIgnoreCase);

        /// <summary>The classic name syntax: "File.cpp:120:8", path fragments, "Outer::Name", "Outer.Name".</summary>
        private static void ParseName(SearchQuery q, string s, bool isFile)
        {
            s = (s ?? string.Empty).Trim();
            var m = LineSuffix.Match(s);
            if (m.Success && m.Index > 0)
            {
                if (!q.Line.HasValue)
                {
                    q.Line = int.Parse(m.Groups[1].Value);
                    if (m.Groups[2].Success) q.Column = int.Parse(m.Groups[2].Value);
                }
                s = s.Substring(0, m.Index);
            }

            if (QueryNormalizer.IsAbsolutePath(s))
            {
                // The whole path identifies the file; fragments would be compared with project-relative paths.
                string full = s.Replace('/', '\\');
                q.AbsolutePath = full;
                q.Pattern = full.Substring(full.LastIndexOf('\\') + 1);
                q.LooksLikeFile = true;
                return;
            }

            if (s.IndexOf('/') >= 0 || s.IndexOf('\\') >= 0)
            {
                var parts = s.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 0)
                {
                    q.Pattern = parts[parts.Length - 1];
                    var dirs = new string[parts.Length - 1];
                    Array.Copy(parts, dirs, dirs.Length);
                    q.PathFragments = dirs;
                    q.LooksLikeFile = true;
                }
                return;
            }

            int colons = s.LastIndexOf("::", StringComparison.Ordinal);
            if (colons > 0)
            {
                q.Container = LastWord(s.Substring(0, colons));
                q.Pattern = s.Substring(colons + 2).Trim();
                return;
            }

            int dot = s.LastIndexOf('.');
            if (dot > 0 && dot < s.Length - 1)
            {
                string ext = s.Substring(dot + 1);
                if (isFile || FileExtensions.Contains(ext) || IsPartialExtension(ext, s))
                {
                    q.Pattern = s;
                    q.LooksLikeFile = true;
                }
                else
                {
                    q.Container = s.Substring(0, dot);
                    q.Pattern = s.Substring(dot + 1);
                }
                return;
            }

            q.Pattern = s;
            q.LooksLikeFile |= isFile && s.Length > 0;
        }

        /// <summary>"void UFoo" → "UFoo": a pasted declaration carries its return type in front of the class.</summary>
        private static string LastWord(string container)
        {
            container = container.Trim();
            int i = container.LastIndexOfAny(new[] { ' ', '\t', '*', '&' });
            string last = i < 0 ? container : container.Substring(i + 1);
            return last.Length == 0 ? null : last;
        }

        // "MyActor.c" while typing "MyActor.cpp": treat a lowercase 1-3 char suffix that prefixes a known extension as a file.
        private static bool IsPartialExtension(string ext, string whole)
        {
            if (ext.Length > 3 || !char.IsLower(ext[0])) return false;
            foreach (var e in FileExtensions)
                if (e.StartsWith(ext, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
    }
}
