using System;
using System.Collections.Generic;

namespace UEToVS.Engine.Index.Text
{
    public struct TextMatch
    {
        /// <summary>0-based.</summary>
        public int Line;
        /// <summary>0-based, in the line.</summary>
        public int Column;
        public int Length;
        /// <summary>The line, cut around the match when it is long; <see cref="PreviewColumn"/> is the match in it.</summary>
        public string Preview;
        public int PreviewColumn;
    }

    /// <summary>Finds a literal text in a file's contents, line by line.</summary>
    public static class TextScanner
    {
        public const int MaxPreview = 200;

        /// <summary>
        /// The lines of <paramref name="text"/> that contain <paramref name="query"/>, one match per line, at most
        /// <paramref name="max"/>; <paramref name="more"/> says whether there were further lines.
        /// </summary>
        public static List<TextMatch> Find(string text, string query, bool matchCase, bool wholeWord, int max, out bool more)
        {
            more = false;
            var hits = new List<TextMatch>();
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(query) || max <= 0) return hits;
            var cmp = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            int pos = 0, line = 0, lineStart = 0, counted = 0;
            while (pos <= text.Length - query.Length)
            {
                int at = text.IndexOf(query, pos, cmp);
                if (at < 0) break;
                if (wholeWord && !IsWholeWord(text, at, query.Length))
                {
                    pos = at + 1;
                    continue;
                }
                // lines between the last counted position and the match
                for (int i = counted; i < at; i++)
                {
                    if (text[i] != '\n') continue;
                    line++;
                    lineStart = i + 1;
                }
                counted = at;
                int lineEnd = text.IndexOf('\n', at);
                if (lineEnd < 0) lineEnd = text.Length;
                if (hits.Count >= max)
                {
                    more = true;
                    break;
                }
                hits.Add(Make(text, lineStart, lineEnd, at, query.Length, line));
                pos = lineEnd + 1; // one row per line
                if (pos > text.Length) break;
            }
            return hits;
        }

        private static TextMatch Make(string text, int lineStart, int lineEnd, int at, int length, int line)
        {
            int end = lineEnd;
            if (end > lineStart && text[end - 1] == '\r') end--;
            int start = lineStart;
            while (start < at && (text[start] == ' ' || text[start] == '\t')) start++;
            // a long line: keep the match in view
            if (at - start > MaxPreview / 2) start = at - MaxPreview / 4;
            if (end - start > MaxPreview) end = Math.Max(start + MaxPreview, Math.Min(end, at + length));
            if (end - start > MaxPreview * 2) end = start + MaxPreview * 2;
            string preview = text.Substring(start, end - start).Replace('\t', ' ');
            return new TextMatch
            {
                Line = line, Column = at - lineStart, Length = Math.Min(length, Math.Max(0, end - at)),
                Preview = preview, PreviewColumn = at - start,
            };
        }

        private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

        private static bool IsWholeWord(string text, int at, int length)
        {
            if (at > 0 && IsWordChar(text[at - 1]) && IsWordChar(text[at])) return false;
            int end = at + length;
            return !(end < text.Length && IsWordChar(text[end]) && IsWordChar(text[end - 1]));
        }
    }
}
