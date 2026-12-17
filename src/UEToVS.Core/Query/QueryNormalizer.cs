using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace UEToVS.Core.Query
{
    /// <summary>What <see cref="QueryNormalizer"/> made of one Search Everywhere input.</summary>
    public sealed class NormalizedQuery
    {
        /// <summary>Text for the classic parser ("UFoo::Bar", "Foo/Bar.h", "Foo.cpp"); the input itself when no shape applied.</summary>
        public string Text { get; set; }

        /// <summary>Name of the shape that applied ("plain" = none); logged, never shown.</summary>
        public string Shape { get; set; } = QueryNormalizer.PlainShape;

        /// <summary>1-based line / column taken from the input, or null.</summary>
        public int? Line { get; set; }

        public int? Column { get; set; }

        /// <summary>Type names (or parts of them) from a pasted parameter list; they rank overloads, they never filter.</summary>
        public List<string> ParameterHints { get; } = new List<string>();

        /// <summary>The input had a call / parameter list: functions first.</summary>
        public bool CallLike { get; set; }

        /// <summary>"Name" in quotes: whole-name matches only.</summary>
        public bool IsExact { get; set; }

        /// <summary>":120": go to that line of the current file.</summary>
        public bool CurrentFileLine { get; set; }

        /// <summary>"/Game/UI/WBP_Main" (no object suffix) when the input was an asset path.</summary>
        public string AssetPath { get; set; }

        /// <summary>The input named a file (#include, compiler output): search files even without a known extension.</summary>
        public bool IsFile { get; set; }

        /// <summary>Other readings of the same input, tried in order when the main one finds nothing.</summary>
        public List<string> Alternatives { get; } = new List<string>();
    }

    /// <summary>One kind of pasted input (a signature, a compiler message, a stack frame …).</summary>
    public interface IQueryShape
    {
        string Name { get; }

        /// <summary>Fills <paramref name="result"/> and returns true when <paramref name="text"/> has this shape.</summary>
        bool TryNormalize(string text, NormalizedQuery result);
    }

    /// <summary>
    /// Turns what people paste into Search Everywhere — a call or signature ("Foo(EBar", "void UFoo::Bar(int32 A);"),
    /// compiler output ("Foo.cpp(120,8): error …"), a crash stack frame, "#include", an asset path — into the name to
    /// match plus the extra information (line, parameter types). IntelliJ does the same before matching
    /// (ChooseByNamePopup.getTransformedPattern). Pure string work on a few dozen characters; every regex is compiled once.
    /// Shapes are tried in order; the first that applies wins. Adding a shape = one class in <see cref="Shapes"/>.
    /// </summary>
    public static class QueryNormalizer
    {
        public const string PlainShape = "plain";

        /// <summary>Longer inputs are left alone (a pasted paragraph is not a query).</summary>
        public const int MaxLength = 1024;

        public const int MaxParameterHints = 6;

        private static readonly List<IQueryShape> ShapeList = new List<IQueryShape>
        {
            new CurrentLineShape(),
            new QuotedShape(),
            new IncludeShape(),
            new UeFileLineShape(),
            new StackFrameShape(),
            new LocationShape(),
            new AssetPathShape(),
            new CodeShape(),
        };

        public static IReadOnlyList<IQueryShape> Shapes => ShapeList;

        public static NormalizedQuery Normalize(string text)
        {
            string s = (text ?? string.Empty).Trim();
            var r = new NormalizedQuery { Text = s };
            if (s.Length == 0 || s.Length > MaxLength) return r;
            foreach (var shape in ShapeList)
            {
                var attempt = new NormalizedQuery { Text = s };
                if (!shape.TryNormalize(s, attempt)) continue;
                attempt.Shape = shape.Name;
                attempt.Text = (attempt.Text ?? string.Empty).Trim();
                return attempt;
            }
            return r;
        }

        /// <summary>"D:\x\Foo.cpp", "D:/x/Foo.cpp", "\\server\share\Foo.cpp".</summary>
        public static bool IsAbsolutePath(string s) =>
            !string.IsNullOrEmpty(s) && s.Length >= 3 &&
            ((char.IsLetter(s[0]) && s[1] == ':' && (s[2] == '\\' || s[2] == '/')) || (s[0] == '\\' && s[1] == '\\'));

        /// <summary>True for "/Game/UI/WBP_Main", "/Script/Engine.Actor", "Blueprint'/Game/X/Y.Y'" (and not for "/types foo").</summary>
        public static bool LooksLikeAssetPath(string s) => AssetPathShape.Matches(s);

        // ------------------------------------------------------------------ shapes

        private sealed class CurrentLineShape : IQueryShape
        {
            private static readonly Regex Rx = new Regex(@"^:(\d{1,7})(?::(\d{1,5}))?$", RegexOptions.Compiled);

            public string Name => "line";

            public bool TryNormalize(string text, NormalizedQuery r)
            {
                var m = Rx.Match(text);
                if (!m.Success) return false;
                r.Text = string.Empty;
                r.Line = int.Parse(m.Groups[1].Value);
                if (m.Groups[2].Success) r.Column = int.Parse(m.Groups[2].Value);
                r.CurrentFileLine = true;
                return true;
            }
        }

        private sealed class QuotedShape : IQueryShape
        {
            public string Name => "exact";

            public bool TryNormalize(string text, NormalizedQuery r)
            {
                if (text.Length < 3 || text[0] != '"' || text[text.Length - 1] != '"') return false;
                string inner = text.Substring(1, text.Length - 2).Trim();
                if (inner.Length == 0 || inner.IndexOf('"') >= 0) return false;
                r.Text = inner;
                r.IsExact = true;
                return true;
            }
        }

        private sealed class IncludeShape : IQueryShape
        {
            private static readonly Regex Rx = new Regex(@"^#\s*include\s*[<""]\s*([^"">]+?)\s*[>""]?\s*(?://.*)?$", RegexOptions.Compiled);

            public string Name => "include";

            public bool TryNormalize(string text, NormalizedQuery r)
            {
                var m = Rx.Match(text);
                if (!m.Success) return false;
                r.Text = m.Groups[1].Value.Replace('\\', '/');
                r.IsFile = true;
                return true;
            }
        }

        /// <summary>UE ensure / check output: "[File:D:\x\Foo.cpp] [Line: 123]".</summary>
        private sealed class UeFileLineShape : IQueryShape
        {
            private static readonly Regex Rx = new Regex(@"\[File:\s*([^\]]+?)\s*\]\s*\[Line:\s*(\d{1,7})\s*\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);

            public string Name => "ueFileLine";

            public bool TryNormalize(string text, NormalizedQuery r)
            {
                var m = Rx.Match(text);
                if (!m.Success) return false;
                r.Text = m.Groups[1].Value;
                r.Line = int.Parse(m.Groups[2].Value);
                r.IsFile = true;
                return true;
            }
        }

        /// <summary>
        /// "UnrealEditor-MyGame.dll!UFoo::Bar(int) [D:\x\Foo.cpp:123]" (UE crash report: the file and line win, the
        /// function is the alternative) and "MyGame.dll!UFoo::Bar(int a) Line 123" (VS Call Stack: the function; its
        /// line belongs to the .cpp, which the symbol row may not point at, so it is dropped).
        /// </summary>
        private sealed class StackFrameShape : IQueryShape
        {
            private static readonly Regex Frame = new Regex(@"^(?:0x[0-9A-Fa-f]+\s+)?[\w.\-]+\.(?:dll|exe|so|dylib)!(.+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
            private static readonly Regex BracketPath = new Regex(@"\s*\[([^\[\]]+?):(\d{1,7})\]\s*$", RegexOptions.Compiled);
            private static readonly Regex LineSuffix = new Regex(@"\s+Line\s+\d+.*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

            public string Name => "stackFrame";

            public bool TryNormalize(string text, NormalizedQuery r)
            {
                var m = Frame.Match(text);
                if (!m.Success) return false;
                string rest = m.Groups[1].Value;
                var path = BracketPath.Match(rest);
                string function = LineSuffix.Replace(path.Success ? rest.Substring(0, path.Index) : rest, string.Empty).Trim();
                var code = new NormalizedQuery { Text = function };
                bool isCode = CodeShape.Instance.TryNormalize(function, code);
                string symbol = isCode ? code.Text : function;
                if (path.Success && IsAbsolutePath(path.Groups[1].Value))
                {
                    r.Text = path.Groups[1].Value;
                    r.Line = int.Parse(path.Groups[2].Value);
                    r.IsFile = true;
                    if (symbol.Length > 0) r.Alternatives.Add(symbol);
                    return true;
                }
                if (symbol.Length == 0) return false;
                r.Text = symbol;
                if (isCode)
                {
                    r.ParameterHints.AddRange(code.ParameterHints);
                    r.CallLike = code.CallLike;
                    r.Alternatives.AddRange(code.Alternatives);
                }
                return true;
            }
        }

        /// <summary>
        /// A file with a line that is not the classic "File:12:3": MSVC "Foo.cpp(120,8): error …", clang "Foo.cpp:12:3: error …",
        /// GitHub "Foo.cpp#L12", "Foo.cpp line 12".
        /// </summary>
        private sealed class LocationShape : IQueryShape
        {
            private const string FileName = @"(?<f>.+?\.[A-Za-z][\w.]*)";

            private static readonly Regex[] Forms =
            {
                new Regex("^" + FileName + @"\s*\(\s*(?<l>\d{1,7})(?:\s*,\s*(?<c>\d{1,5}))?(?:\s*[-,]\s*\d+)*\s*\)(?:\s*:.*)?$", RegexOptions.Compiled),
                new Regex("^" + FileName + @":(?<l>\d{1,7})(?::(?<c>\d{1,5}))?:\s.*$", RegexOptions.Compiled),
                new Regex("^" + FileName + @"#L(?<l>\d{1,7})(?:C(?<c>\d{1,5}))?(?:-L?\d+(?:C\d+)?)?$", RegexOptions.Compiled),
                new Regex("^" + FileName + @"[,:]?\s+(?:on\s+|at\s+)?line\s+(?<l>\d{1,7})$", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            };

            public string Name => "location";

            public bool TryNormalize(string text, NormalizedQuery r)
            {
                foreach (var rx in Forms)
                {
                    var m = rx.Match(text);
                    if (!m.Success) continue;
                    string file = m.Groups["f"].Value.Trim().Trim('"');
                    // "Obj.Func(3)" is a call, not a file: the part after the last dot must be a source extension.
                    if (!SearchQuery.IsKnownExtension(file.Substring(file.LastIndexOf('.') + 1))) continue;
                    r.Text = file;
                    r.Line = int.Parse(m.Groups["l"].Value);
                    if (m.Groups["c"].Success) r.Column = int.Parse(m.Groups["c"].Value);
                    r.IsFile = true;
                    return true;
                }
                return false;
            }
        }

        /// <summary>"/Game/UI/WBP_Main.WBP_Main_C", "Blueprint'/Game/UI/WBP_Main.WBP_Main'", "/Script/MyGame.MyClass".</summary>
        private sealed class AssetPathShape : IQueryShape
        {
            private static readonly Regex Quoted = new Regex(@"^[\w/.]*'(/[^']+)'$", RegexOptions.Compiled);
            private static readonly Regex Path = new Regex(@"^/[A-Za-z0-9_]+/[A-Za-z0-9_\-+./:]+$", RegexOptions.Compiled);
            private static readonly Regex Script = new Regex(@"^/Script/[A-Za-z0-9_]+\.([A-Za-z_]\w*)(?::\w+)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

            public string Name => "assetPath";

            public static bool Matches(string s)
            {
                if (string.IsNullOrEmpty(s)) return false;
                return Quoted.IsMatch(s) || Path.IsMatch(s);
            }

            public bool TryNormalize(string text, NormalizedQuery r)
            {
                var q = Quoted.Match(text);
                string p = q.Success ? q.Groups[1].Value : text;
                if (!Path.IsMatch(p)) return false;
                var script = Script.Match(p);
                if (script.Success)
                {
                    // a native class: "/Script/Engine.Actor" is AActor (the matcher tries the name without its UE prefix)
                    r.Text = script.Groups[1].Value;
                    return true;
                }
                int slash = p.LastIndexOf('/');
                string last = p.Substring(slash + 1);
                int dot = last.IndexOf('.');
                string name = dot < 0 ? last : last.Substring(0, dot);
                if (name.Length == 0) return false;
                r.AssetPath = p.Substring(0, slash + 1) + name;
                r.Text = name;
                return true;
            }
        }

        /// <summary>
        /// Code copied from a declaration or a call: "Foo(EBar", "void UFoo::Bar(int32 A, const FString&amp; B) const;",
        /// "Obj->Func(Arg)", "&amp;UFoo::Bar", "TArray&lt;FName&gt;", "class MYGAME_API UFoo : public UObject".
        /// Only applies when the input has punctuation a name cannot have, so "play cam" and "AActor.Tick" stay as typed.
        /// </summary>
        private sealed class CodeShape : IQueryShape
        {
            public static readonly CodeShape Instance = new CodeShape();

            private static readonly Regex TypeDecl = new Regex(
                @"^(?:template\s*<.*>\s*)?(?:enum\s+class|enum\s+struct|class|struct|enum|union)\s+(?:[A-Z][A-Z0-9_]*_API\s+)?([A-Za-z_]\w*)\s*(?:final\s*)?(?::.*)?$",
                RegexOptions.Compiled);

            /// <summary>Qualifiers ("UFoo::", "Obj->", "Obj.") and the last name at the end of the text before the parameter list.</summary>
            private static readonly Regex Tail = new Regex(
                @"((?:[A-Za-z_]\w*\s*(?:::|\.|->)\s*)*)(~?[A-Za-z_]\w*)\s*$", RegexOptions.Compiled);

            private static readonly Regex Qualifier = new Regex(@"([A-Za-z_]\w*)\s*(::|\.|->)", RegexOptions.Compiled);
            private static readonly Regex Identifier = new Regex(@"[A-Za-z_]\w*", RegexOptions.Compiled);

            private static readonly HashSet<string> NotATypeName = new HashSet<string>(StringComparer.Ordinal)
            {
                "const", "class", "struct", "enum", "union", "typename", "volatile", "unsigned", "signed", "mutable", "register",
                "constexpr", "static", "this", "nullptr", "true", "false", "new", "return",
            };

            public string Name => "code";

            public bool TryNormalize(string text, NormalizedQuery r)
            {
                if (!HasCodePunctuation(text)) return false;
                string s = Clean(text);
                if (s.Length == 0) return false;

                var decl = TypeDecl.Match(s);
                if (decl.Success && s.IndexOf('(') < 0)
                {
                    r.Text = decl.Groups[1].Value;
                    return true;
                }

                // The call the user means: in "GetWorld()->SpawnActor<AFoo>(Class, " that is the last one.
                string head = s, args = null;
                for (int guard = 0; guard < 8; guard++)
                {
                    int open = FirstCallParen(head);
                    if (open < 0) break;
                    int close = MatchingParen(head, open);
                    string after = close < 0 ? string.Empty : head.Substring(close + 1).TrimStart();
                    int skip = after.StartsWith("->", StringComparison.Ordinal) || after.StartsWith("::", StringComparison.Ordinal) ? 2
                             : after.StartsWith(".", StringComparison.Ordinal) ? 1 : 0;
                    if (skip > 0 && after.Length > skip && IsIdentifierStart(after.Substring(skip).TrimStart()))
                    {
                        head = after.Substring(skip).TrimStart();
                        continue;
                    }
                    args = close < 0 ? head.Substring(open + 1) : head.Substring(open + 1, close - open - 1);
                    head = head.Substring(0, open);
                    break;
                }

                string firstTemplateArgument;
                head = StripTemplateArguments(head, out firstTemplateArgument);
                var tail = Tail.Match(head);
                if (!tail.Success) return false;
                string name = tail.Groups[2].Value;
                var qualifiers = new List<KeyValuePair<string, string>>();
                foreach (Match q in Qualifier.Matches(tail.Groups[1].Value))
                    qualifiers.Add(new KeyValuePair<string, string>(q.Groups[1].Value, q.Groups[2].Value));

                // "UFoo::Bar": the class. "Obj->Bar": Obj is a variable. "Obj.Bar(": most likely a variable too, but a
                // class is possible ("AActor.Tick"), so that reading stays as the alternative.
                var container = new List<string>();
                for (int i = qualifiers.Count - 1; i >= 0 && qualifiers[i].Value == "::"; i--) container.Insert(0, qualifiers[i].Key);
                bool dotted = qualifiers.Count > 0 && qualifiers[qualifiers.Count - 1].Value == ".";
                r.Text = container.Count == 0 ? name : string.Join("::", container) + "::" + name;
                if (dotted) r.Alternatives.Add(qualifiers[qualifiers.Count - 1].Key + "::" + name);
                if (args == null && firstTemplateArgument != null && !string.Equals(firstTemplateArgument, name, StringComparison.Ordinal))
                    r.Alternatives.Add(firstTemplateArgument);

                if (args != null)
                {
                    r.CallLike = true;
                    AddParameterHints(args, r.ParameterHints);
                }
                return true;
            }

            private static bool HasCodePunctuation(string s)
            {
                bool space = false, scope = false;
                for (int i = 0; i < s.Length; i++)
                {
                    char c = s[i];
                    if (c == '(' || c == ')' || c == '<' || c == '>' || c == '&' || c == ';' || c == '{' || c == '}' || c == '!' || c == ',') return true;
                    if (c == '-' && i + 1 < s.Length && s[i + 1] == '>') return true;
                    if (c == ':' && i + 1 < s.Length && s[i + 1] == ':') scope = true;
                    else if (c == ':' && i + 1 < s.Length && s[i + 1] == ' ') return true; // "class UFoo : public UBar"
                    if (char.IsWhiteSpace(c)) space = true;
                }
                return space && scope; // "void UFoo::Bar"
            }

            /// <summary>Drops what surrounds a pasted name: "&amp;", "!", an unbalanced bracket, ";", "{", ",".</summary>
            private static string Clean(string s)
            {
                s = s.Trim();
                while (s.Length > 0 && (s[0] == '&' || s[0] == '!')) s = s.Substring(1).TrimStart();
                for (bool again = true; again;)
                {
                    again = false;
                    s = s.TrimEnd();
                    while (s.Length > 0 && (s[s.Length - 1] == ';' || s[s.Length - 1] == '{' || s[s.Length - 1] == ',' || s[s.Length - 1] == '}'))
                    {
                        s = s.Substring(0, s.Length - 1).TrimEnd();
                        again = true;
                    }
                    int balance = 0;
                    foreach (char c in s) balance += c == '(' ? 1 : c == ')' ? -1 : 0;
                    if (balance < 0 && s.Length > 0 && s[s.Length - 1] == ')')
                    {
                        s = s.Substring(0, s.Length - 1);
                        again = true;
                    }
                    else if (balance > 0 && s.Length > 0 && s[0] == '(' && MatchingParen(s, 0) < 0 && s.IndexOf('(', 1) < 0)
                    {
                        s = s.Substring(1).TrimStart(); // "(UFoo::Bar"
                        again = true;
                    }
                }
                if (s.Length > 1 && s[0] == '(' && MatchingParen(s, 0) == s.Length - 1) s = s.Substring(1, s.Length - 2).Trim(); // "(UFoo::Bar)"
                return s;
            }

            /// <summary>The first "(" that opens a parameter list ("operator()" is a name).</summary>
            private static int FirstCallParen(string s)
            {
                for (int i = s.IndexOf('('); i >= 0; i = s.IndexOf('(', i + 1))
                {
                    string before = s.Substring(0, i).TrimEnd();
                    if (before.EndsWith("operator", StringComparison.Ordinal)) { i = Math.Max(i, s.IndexOf(')', i)); if (i < 0) return -1; continue; }
                    return i;
                }
                return -1;
            }

            private static int MatchingParen(string s, int open)
            {
                int depth = 0;
                for (int i = open; i < s.Length; i++)
                {
                    if (s[i] == '(') depth++;
                    else if (s[i] == ')' && --depth == 0) return i;
                }
                return -1;
            }

            private static bool IsIdentifierStart(string s) => s.Length > 0 && (char.IsLetter(s[0]) || s[0] == '_' || s[0] == '~');

            /// <summary>"TArray&lt;FName&gt;" → "TArray" (first argument "FName"); an unclosed "&lt;" cuts the rest.</summary>
            private static string StripTemplateArguments(string s, out string firstArgument)
            {
                firstArgument = null;
                if (s.IndexOf('<') < 0) return s;
                var sb = new StringBuilder(s.Length);
                int depth = 0;
                for (int i = 0; i < s.Length; i++)
                {
                    char c = s[i];
                    if (c == '<')
                    {
                        if (depth++ == 0 && firstArgument == null)
                        {
                            var id = Identifier.Match(s, i + 1);
                            while (id.Success && NotATypeName.Contains(id.Value)) id = id.NextMatch();
                            if (id.Success) firstArgument = id.Value;
                        }
                        continue;
                    }
                    if (c == '>' && depth > 0 && !(i > 0 && s[i - 1] == '-'))
                    {
                        depth--;
                        continue;
                    }
                    if (depth == 0) sb.Append(c);
                }
                return sb.ToString();
            }

            /// <summary>The first type-looking identifier of every parameter ("const TArray&lt;FName&gt;&amp; Names" → TArray).</summary>
            private static void AddParameterHints(string args, List<string> hints)
            {
                int depth = 0, start = 0;
                for (int i = 0; i <= args.Length; i++)
                {
                    char c = i < args.Length ? args[i] : ',';
                    if (c == '(' || c == '<' || c == '[' || c == '{') depth++;
                    else if ((c == ')' || c == '>' || c == ']' || c == '}') && depth > 0) depth--;
                    if (c != ',' || (depth > 0 && i < args.Length)) continue;
                    string part = args.Substring(start, i - start);
                    start = i + 1;
                    foreach (Match id in Identifier.Matches(part))
                    {
                        if (NotATypeName.Contains(id.Value)) continue;
                        if (hints.Count < MaxParameterHints && !hints.Contains(id.Value)) hints.Add(id.Value);
                        break;
                    }
                }
            }
        }
    }
}
