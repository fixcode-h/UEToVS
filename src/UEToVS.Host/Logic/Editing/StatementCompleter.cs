using System;
using System.Collections.Generic;
using UEToVS.Host.Logic.Generate;

namespace UEToVS.Host.Logic.Editing
{
    /// <summary>What Complete Current Statement does to the caret line.</summary>
    public sealed class StatementCompletion
    {
        /// <summary>New text of the line (may span several lines); the line break after it stays.</summary>
        public string Text { get; set; }

        /// <summary>Caret offset inside <see cref="Text"/>.</summary>
        public int Caret { get; set; }

        /// <summary>Stable id for logs: "semicolon", "block", "parens", "newline".</summary>
        public string Kind { get; set; }
    }

    /// <summary>
    /// Complete Current Statement (IDEA Ctrl+Shift+Enter) for one C++ line: closes the brackets the line left open and
    /// ends it with ";" (UPROPERTY / GENERATED_BODY and the like get none); a block header (if / for / while / switch / else / do / try / catch / namespace / class / struct /
    /// enum) gets its braces on their own lines (UE style) with the caret inside, and its "()" first when they are
    /// missing. A line that is already complete just opens a new line below. Looks at the caret line and the next one
    /// only; comments and strings are skipped. Pure.
    /// </summary>
    public static class StatementCompleter
    {
        private static readonly HashSet<string> WithCondition = new HashSet<string>(StringComparer.Ordinal) { "if", "for", "while", "switch", "catch" };
        private static readonly HashSet<string> BlockHeaders = new HashSet<string>(StringComparer.Ordinal)
        {
            "if", "for", "while", "switch", "catch", "else", "do", "try", "namespace", "class", "struct", "enum", "union",
        };

        /// <summary>UE macros that stand on their own line without a ";".</summary>
        private static readonly HashSet<string> NoSemicolonMacros = new HashSet<string>(StringComparer.Ordinal)
        {
            "UCLASS", "USTRUCT", "UENUM", "UINTERFACE", "UPROPERTY", "UFUNCTION", "UDELEGATE", "UMETA", "UPARAM",
            "GENERATED_BODY", "GENERATED_UCLASS_BODY", "GENERATED_USTRUCT_BODY", "GENERATED_UINTERFACE_BODY", "GENERATED_IINTERFACE_BODY",
        };

        /// <param name="line">The caret line without its line break.</param>
        /// <param name="nextLine">The line below (null at the end of the document): a "{" there means the block already exists.</param>
        /// <param name="indentUnit">One indentation level (a tab, or spaces).</param>
        public static StatementCompletion Complete(string line, string nextLine, string indentUnit, string newline)
        {
            line = line ?? string.Empty;
            indentUnit = string.IsNullOrEmpty(indentUnit) ? "\t" : indentUnit;
            newline = string.IsNullOrEmpty(newline) ? "\r\n" : newline;
            string blank = UeCodeGenerator.Blank(line);
            int indentLength = 0;
            while (indentLength < line.Length && (line[indentLength] == ' ' || line[indentLength] == '\t')) indentLength++;
            string indent = line.Substring(0, indentLength);
            int codeEnd = blank.TrimEnd().Length; // a trailing comment stays behind what is added
            string tail = line.Substring(codeEnd).TrimEnd();
            if (codeEnd <= indentLength) return NewLine(line.TrimEnd(), indent, newline);
            string code = line.Substring(0, codeEnd);
            string codeBlank = blank.Substring(0, codeEnd);
            if (codeBlank[indentLength] == '#') return NewLine(line.TrimEnd(), indent, newline);

            string closers = MissingClosers(codeBlank);
            char last = codeBlank[codeEnd - 1];
            string word = FirstWord(codeBlank, indentLength);
            bool nextOpensBlock = nextLine != null && nextLine.TrimStart().StartsWith("{", StringComparison.Ordinal);

            if (BlockHeaders.Contains(word) && last != ';' && last != '{' && last != '}')
            {
                if (WithCondition.Contains(word) && codeBlank.IndexOf('(') < 0)
                {
                    // "if" → "if ()" with the caret between the brackets; the next press adds the braces
                    string withParens = code + " ()";
                    return new StatementCompletion { Text = withParens + tail, Caret = withParens.Length - 1, Kind = "parens" };
                }
                if (nextOpensBlock) return new StatementCompletion { Text = code + closers + tail, Caret = (code + closers).Length, Kind = "parens" };
                bool type = word == "class" || word == "struct" || word == "enum" || word == "union";
                string head = code + closers + tail + newline + indent + "{" + newline + indent + indentUnit;
                return new StatementCompletion { Text = head + newline + indent + (type ? "};" : "}"), Caret = head.Length, Kind = "block" };
            }

            bool complete = last == ';' || last == '{' || last == '}' || last == ',' || last == ':' || word == "template" || NoSemicolonMacros.Contains(word);
            if (closers.Length == 0 && (complete || nextOpensBlock || ContinuesOnNextLine(codeBlank)))
            {
                // nothing to add: a new line below, one level deeper after an opening brace
                if (nextOpensBlock) return new StatementCompletion { Text = line.TrimEnd(), Caret = line.TrimEnd().Length, Kind = "newline" };
                return NewLine(line.TrimEnd(), last == '{' ? indent + indentUnit : indent, newline);
            }
            string done = code + closers + ";";
            return new StatementCompletion { Text = done + tail, Caret = done.Length, Kind = "semicolon" };
        }

        private static StatementCompletion NewLine(string line, string indent, string newline)
        {
            string text = line + newline + indent;
            return new StatementCompletion { Text = text, Caret = text.Length, Kind = "newline" };
        }

        /// <summary>")" and "]" for the brackets the line opened and did not close, innermost first; empty when the line closes more than it opens.</summary>
        private static string MissingClosers(string code)
        {
            var open = new Stack<char>();
            foreach (char c in code)
            {
                if (c == '(') open.Push(')');
                else if (c == '[') open.Push(']');
                else if (c == ')' || c == ']')
                {
                    if (open.Count == 0 || open.Peek() != c) return string.Empty; // belongs to a line above: leave it alone
                    open.Pop();
                }
            }
            return new string(open.ToArray());
        }

        /// <summary>The statement goes on in the next line (a binary operator or an opening bracket at the end): no ";" here.</summary>
        private static bool ContinuesOnNextLine(string code)
        {
            if (code.EndsWith("++", StringComparison.Ordinal) || code.EndsWith("--", StringComparison.Ordinal)) return false; // "Count++" is complete
            return "+-*/%&|^=<?(".IndexOf(code[code.Length - 1]) >= 0;
        }

        private static string FirstWord(string code, int start)
        {
            int end = start;
            while (end < code.Length && (char.IsLetterOrDigit(code[end]) || code[end] == '_')) end++;
            return code.Substring(start, end - start);
        }
    }
}
