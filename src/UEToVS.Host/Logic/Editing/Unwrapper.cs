using System;
using System.Collections.Generic;
using UEToVS.Host.Logic.Generate;

namespace UEToVS.Host.Logic.Editing
{
    /// <summary>The edit of an Unwrap: replace [Start, Start + Length) with <see cref="Text"/>.</summary>
    public sealed class UnwrapEdit
    {
        public int Start { get; set; }
        public int Length { get; set; }
        public string Text { get; set; }

        /// <summary>"if", "for", "while", "switch", "#if" or "{}" (a bare block): what was removed.</summary>
        public string Keyword { get; set; }
    }

    /// <summary>Why the block around the caret cannot be unwrapped.</summary>
    public enum UnwrapRefusal : byte
    {
        None = 0,
        /// <summary>The caret is not inside braces.</summary>
        NoBlock = 1,
        /// <summary>The braces are a function, class, namespace, lambda or initializer: removing them changes the meaning.</summary>
        NotAStatementBlock = 2,
        /// <summary>if with an else, else, do-while, try / catch, #if with an #else: several blocks belong together.</summary>
        HasCompanion = 3,
    }

    /// <summary>
    /// Unwrap (IDEA Ctrl+Shift+Delete, the opposite of Surround With): removes the if / for / while / switch or the bare
    /// braces around the caret and keeps the statements inside, re-indented to where the block started; for an
    /// "#if … #endif" it removes the two directive lines. Only the innermost block is considered and only when nothing
    /// else hangs on it. Pure.
    /// </summary>
    public static class Unwrapper
    {
        private static readonly HashSet<string> Control = new HashSet<string>(StringComparer.Ordinal) { "if", "for", "while", "switch" };

        public static UnwrapEdit Find(string text, int caret, out UnwrapRefusal refusal)
        {
            refusal = UnwrapRefusal.NoBlock;
            if (string.IsNullOrEmpty(text)) return null;
            caret = Math.Max(0, Math.Min(caret, text.Length));
            string b = UeCodeGenerator.Blank(text);

            int open = -1, depth = 0;
            for (int i = caret - 1; i >= 0 && open < 0; i--)
            {
                if (b[i] == '}') depth++;
                else if (b[i] == '{' && depth-- == 0) open = i;
            }
            // an #if … #endif around the caret that starts after that brace is the innermost block
            var conditional = Conditional(text, b, caret, open, out bool hasElse);
            if (conditional != null)
            {
                if (hasElse) return Refuse(UnwrapRefusal.HasCompanion, out refusal);
                refusal = UnwrapRefusal.None;
                return conditional;
            }
            if (open < 0) return null;
            int close = -1;
            depth = 0;
            for (int i = open + 1; i < b.Length && close < 0; i++)
            {
                if (b[i] == '{') depth++;
                else if (b[i] == '}' && depth-- == 0) close = i;
            }
            if (close < 0) return null;

            int start = open;
            string keyword = "{}";
            int e = SkipSpaceBack(b, open - 1);
            if (e >= 0 && b[e] != ';' && b[e] != '{' && b[e] != '}')
            {
                refusal = UnwrapRefusal.NotAStatementBlock;
                if (b[e] == ')')
                {
                    int p = MatchBack(b, e);
                    if (p < 0) return null;
                    int wordEnd = SkipSpaceBack(b, p - 1);
                    string word = WordEndingAt(b, wordEnd, out int wordStart);
                    if (!Control.Contains(word)) return Refuse(word == "catch" ? UnwrapRefusal.HasCompanion : UnwrapRefusal.NotAStatementBlock, out refusal);
                    if (WordEndingAt(b, SkipSpaceBack(b, wordStart - 1), out _) == "else") return Refuse(UnwrapRefusal.HasCompanion, out refusal);
                    start = wordStart;
                    keyword = word;
                }
                else
                {
                    string word = WordEndingAt(b, e, out _);
                    return Refuse(word == "else" || word == "do" || word == "try" ? UnwrapRefusal.HasCompanion : UnwrapRefusal.NotAStatementBlock, out refusal);
                }
            }
            // what follows the block: "else" (after an if) or "while (…);" of a do-while would be left dangling
            int after = close + 1;
            while (after < b.Length && char.IsWhiteSpace(b[after])) after++;
            if (keyword == "if" && StartsWithWord(b, after, "else")) return Refuse(UnwrapRefusal.HasCompanion, out refusal);

            refusal = UnwrapRefusal.None;
            return new UnwrapEdit { Start = start, Length = close + 1 - start, Text = Body(text, open, close, start), Keyword = keyword };
        }

        /// <summary>
        /// The innermost "#if / #ifdef / #ifndef … #endif" that contains the caret and starts after <paramref name="after"/>:
        /// the edit removes its two directive lines. Null when there is none; an include guard ("#ifndef X" + "#define X")
        /// is never offered.
        /// </summary>
        private static UnwrapEdit Conditional(string text, string b, int caret, int after, out bool hasElse)
        {
            hasElse = false;
            var stack = new Stack<(int Start, int End, bool HasElse, bool Guard)>();
            int pos = 0;
            while (pos < b.Length)
            {
                int eol = b.IndexOf('\n', pos);
                int next = eol < 0 ? b.Length : eol + 1;
                int i = pos;
                while (i < next && (b[i] == ' ' || b[i] == '\t')) i++;
                if (i < next && b[i] == '#')
                {
                    i++;
                    while (i < next && (b[i] == ' ' || b[i] == '\t')) i++;
                    int w = i;
                    while (i < next && char.IsLetter(b[i])) i++;
                    string word = b.Substring(w, i - w);
                    if (word == "if" || word == "ifdef" || word == "ifndef")
                        stack.Push((pos, next, false, word == "ifndef" && IsGuard(b, i, next)));
                    else if ((word == "else" || word == "elif") && stack.Count > 0)
                    {
                        var top = stack.Pop();
                        stack.Push((top.Start, top.End, true, top.Guard));
                    }
                    else if (word == "endif" && stack.Count > 0)
                    {
                        var top = stack.Pop();
                        // pairs close innermost first: the first one around the caret is the one
                        if (top.Start <= caret && caret <= (eol < 0 ? b.Length : eol) && top.Start > after && !top.Guard)
                        {
                            hasElse = top.HasElse;
                            return new UnwrapEdit { Start = top.Start, Length = next - top.Start, Text = text.Substring(top.End, pos - top.End), Keyword = "#if" };
                        }
                    }
                }
                if (pos > caret && stack.Count == 0) break; // past the caret and nothing open: no pair can contain it
                pos = next;
            }
            return null;
        }

        /// <summary>"#ifndef NAME" directly followed by "#define NAME": an include guard.</summary>
        private static bool IsGuard(string b, int afterWord, int lineEnd)
        {
            string name = b.Substring(afterWord, lineEnd - afterWord).Trim();
            if (name.Length == 0) return false;
            int pos = lineEnd;
            while (pos < b.Length)
            {
                int eol = b.IndexOf('\n', pos);
                int next = eol < 0 ? b.Length : eol + 1;
                string line = b.Substring(pos, next - pos).Trim();
                if (line.Length > 0)
                    return line.StartsWith("#", StringComparison.Ordinal) && line.Substring(1).TrimStart().StartsWith("define", StringComparison.Ordinal) &&
                           line.Substring(1).TrimStart().Substring(6).Trim().Split(' ', '\t')[0] == name;
                pos = next;
            }
            return false;
        }

        private static UnwrapEdit Refuse(UnwrapRefusal why, out UnwrapRefusal refusal)
        {
            refusal = why;
            return null;
        }

        /// <summary>The lines between the braces, moved to the indentation of the removed header (the first line starts where the header started).</summary>
        private static string Body(string text, int open, int close, int headerStart)
        {
            string newline = text.IndexOf("\r\n", StringComparison.Ordinal) >= 0 ? "\r\n" : "\n";
            var lines = new List<string>(text.Substring(open + 1, close - open - 1).Replace("\r\n", "\n").Split('\n'));
            if (lines.Count > 0 && lines[0].Trim().Length == 0) lines.RemoveAt(0);
            if (lines.Count > 0 && lines[lines.Count - 1].Trim().Length == 0) lines.RemoveAt(lines.Count - 1);
            if (lines.Count == 0) return string.Empty;

            int lineStart = headerStart;
            while (lineStart > 0 && text[lineStart - 1] != '\n') lineStart--;
            string indent = text.Substring(lineStart, headerStart - lineStart);
            if (indent.Trim().Length != 0) indent = LeadingSpace(indent); // the block started mid-line: use that line's indentation

            int common = int.MaxValue;
            foreach (var l in lines)
                if (l.Trim().Length > 0) common = Math.Min(common, LeadingSpace(l).Length);
            if (common == int.MaxValue) common = 0;
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < lines.Count; i++)
            {
                if (i > 0) sb.Append(newline);
                string l = lines[i].TrimEnd();
                if (l.Length == 0) continue;
                if (i > 0) sb.Append(indent);
                sb.Append(l.Length >= common ? l.Substring(common) : l.TrimStart());
            }
            return sb.ToString();
        }

        private static string LeadingSpace(string s)
        {
            int n = 0;
            while (n < s.Length && (s[n] == ' ' || s[n] == '\t')) n++;
            return s.Substring(0, n);
        }

        private static int SkipSpaceBack(string b, int i)
        {
            while (i >= 0 && char.IsWhiteSpace(b[i])) i--;
            return i;
        }

        /// <summary>Index of the "(" that the ")" at <paramref name="close"/> closes, or -1.</summary>
        private static int MatchBack(string b, int close)
        {
            int depth = 0;
            for (int i = close; i >= 0; i--)
            {
                if (b[i] == ')') depth++;
                else if (b[i] == '(' && --depth == 0) return i;
            }
            return -1;
        }

        private static string WordEndingAt(string b, int end, out int start)
        {
            start = end + 1;
            if (end < 0) return string.Empty;
            int s = end;
            while (s >= 0 && (char.IsLetterOrDigit(b[s]) || b[s] == '_')) s--;
            start = s + 1;
            return b.Substring(start, end - s);
        }

        private static bool StartsWithWord(string b, int at, string word)
        {
            if (at + word.Length > b.Length || string.CompareOrdinal(b, at, word, 0, word.Length) != 0) return false;
            int next = at + word.Length;
            return next >= b.Length || !(char.IsLetterOrDigit(b[next]) || b[next] == '_');
        }
    }
}
