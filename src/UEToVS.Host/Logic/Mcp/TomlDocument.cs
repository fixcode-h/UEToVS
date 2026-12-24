using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace UEToVS.Host.Logic.Mcp
{
    /// <summary>TOML 读不通：第几行、为什么（英文，和 JSON 解析器的报错一样原样显示）。</summary>
    internal sealed class TomlFormatException : Exception
    {
        public TomlFormatException(string reason, int line) : base($"{reason} (line {line})")
        {
        }
    }

    /// <summary>
    /// 读 TOML 并记下每一条在原文里的位置，给「只改自己那张表」用（Codex 的 config.toml）。
    /// 自己写而不用 TOML 库：VSIX 装在 VS 进程里，多带一个程序集容易和别的扩展撞版本；这里也只要读懂结构，不用写回整份。
    /// 按 TOML 1.0 读，读不通就抛错，调用方不写：Codex 自己也会改这个文件（项目信任、[tui]），改坏了它整个起不来。
    /// 不按「一行一行以 [ 开头」认表头：多行字符串和跨行数组里也会有这样的行。
    /// </summary>
    internal sealed class TomlDocument
    {
        internal enum StatementKind
        {
            Pair,
            Table,
            TableArray,
        }

        /// <summary>一条：键值，或一个表头。位置都是原文里的下标。</summary>
        internal sealed class Statement
        {
            public StatementKind Kind;

            /// <summary>键值写的键（点号拆开）；表头写的表名。</summary>
            public List<string> Key;

            /// <summary>键值归哪个表头；最前面没有表头的为 null。</summary>
            public Statement Header;

            /// <summary>值：string、bool、List&lt;object&gt;、Dictionary&lt;string, object&gt;；数字和日期为 <see cref="Bare"/>。</summary>
            public object Value;

            public int ValueStart;
            public int ValueEnd;

            /// <summary>下一行的开头（含行尾注释和换行）。</summary>
            public int End;

            /// <summary>从根算起的完整路径。</summary>
            public IEnumerable<string> Path => Kind == StatementKind.Pair && Header != null ? Header.Key.Concat(Key) : Key;
        }

        /// <summary>数字、日期时间：不展开，按原文比较。</summary>
        internal sealed class Bare
        {
            public string Text;

            public override string ToString() => Text;
        }

        private readonly string _text;
        private int _i;

        /// <summary>写成内联表（或在内联表里）的表：TOML 不许再从外面往里加。</summary>
        private readonly HashSet<object> _sealed = new HashSet<object>();

        private TomlDocument(string text) => _text = text;

        public Dictionary<string, object> Root { get; } = NewTable();

        public List<Statement> Statements { get; } = new List<Statement>();

        public static TomlDocument Parse(string text)
        {
            var doc = new TomlDocument(text ?? string.Empty);
            doc.ReadAll();
            return doc;
        }

        /// <summary>某个路径现在的内容（不管写成表头、点号键还是内联表）；没有为 null。</summary>
        public object At(params string[] path)
        {
            object at = Root;
            foreach (var key in path)
            {
                if (!(at is Dictionary<string, object> table) || !table.TryGetValue(key, out at)) return null;
            }
            return at;
        }

        /// <summary>内容一样（不管写法和顺序）。</summary>
        public static bool SameValue(object a, object b)
        {
            if (a is Dictionary<string, object> ta && b is Dictionary<string, object> tb)
                return ta.Count == tb.Count && ta.All(kv => tb.TryGetValue(kv.Key, out var other) && SameValue(kv.Value, other));
            if (a is List<object> la && b is List<object> lb)
                return la.Count == lb.Count && la.Zip(lb, SameValue).All(same => same);
            if (a is Bare ba && b is Bare bb) return ba.Text == bb.Text;
            return Equals(a, b);
        }

        // ------------------------------------------------------------------ 一条一条读

        private static Dictionary<string, object> NewTable() => new Dictionary<string, object>(StringComparer.Ordinal);

        private void ReadAll()
        {
            var tables = new HashSet<object>(); // 已经有过表头的表：同一张表写两个表头是错的
            Statement header = null;
            var current = Root;
            while (true)
            {
                SkipBlank();
                if (_i >= _text.Length) return;
                if (_text[_i] == '[')
                {
                    bool many = Peek(1) == '[';
                    _i += many ? 2 : 1;
                    var name = ReadKey();
                    if (Peek(0) != ']' || (many && Peek(1) != ']')) throw Fail("unterminated table header");
                    _i += many ? 2 : 1;
                    ReadLineEnd();
                    if (many)
                    {
                        var parent = Down(Root, name.Take(name.Count - 1));
                        string last = name[name.Count - 1];
                        if (!parent.TryGetValue(last, out var existing)) parent[last] = existing = new List<object>();
                        if (!(existing is List<object> list) || _sealed.Contains(list)) throw Fail(string.Join(".", name) + " is already defined as another value");
                        current = NewTable();
                        list.Add(current);
                    }
                    else
                    {
                        current = Down(Root, name);
                        if (!tables.Add(current)) throw Fail("duplicate table [" + string.Join(".", name) + "]");
                    }
                    header = new Statement { Kind = many ? StatementKind.TableArray : StatementKind.Table, Key = name, End = _i };
                    Statements.Add(header);
                    continue;
                }
                var key = ReadKey();
                if (Peek(0) != '=') throw Fail("expected '=' after the key");
                _i++;
                SkipSpaces();
                int start = _i;
                object value = ReadValue();
                int end = _i;
                Assign(current, key, value);
                ReadLineEnd();
                Statements.Add(new Statement { Kind = StatementKind.Pair, Key = key, Header = header, Value = value, ValueStart = start, ValueEnd = end, End = _i });
            }
        }

        /// <summary>走到某一层，没有就建；走到数组表时进最后一项。</summary>
        private Dictionary<string, object> Down(Dictionary<string, object> from, IEnumerable<string> path)
        {
            var at = from;
            foreach (var key in path)
            {
                if (!at.TryGetValue(key, out var next)) at[key] = next = NewTable();
                if (next is List<object> list && !_sealed.Contains(list) && list.Count > 0) next = list[list.Count - 1];
                if (!(next is Dictionary<string, object> table) || _sealed.Contains(table)) throw Fail(key + " is already defined as another value");
                at = table;
            }
            return at;
        }

        private void Assign(Dictionary<string, object> table, List<string> key, object value)
        {
            var parent = Down(table, key.Take(key.Count - 1));
            string last = key[key.Count - 1];
            if (parent.ContainsKey(last)) throw Fail("duplicate key " + string.Join(".", key));
            parent[last] = value;
        }

        // ------------------------------------------------------------------ 空白、键、值

        private char Peek(int ahead) => _i + ahead < _text.Length ? _text[_i + ahead] : '\0';

        private bool StartsWith(string s) => string.CompareOrdinal(_text, _i, s, 0, s.Length) == 0;

        private TomlFormatException Fail(string reason) =>
            new TomlFormatException(reason, 1 + _text.Take(Math.Min(_i, _text.Length)).Count(c => c == '\n'));

        private void SkipSpaces()
        {
            while (Peek(0) == ' ' || Peek(0) == '\t') _i++;
        }

        private void SkipComment()
        {
            if (Peek(0) != '#') return;
            while (_i < _text.Length && _text[_i] != '\n') _i++;
        }

        /// <summary>空白、换行、注释都跳过（两条之间、数组里）。</summary>
        private void SkipBlank()
        {
            while (_i < _text.Length)
            {
                char c = _text[_i];
                if (c == '#') SkipComment();
                else if (c == ' ' || c == '\t' || c == '\r' || c == '\n') _i++;
                else return;
            }
        }

        /// <summary>一条写完之后这一行不能再有别的。</summary>
        private void ReadLineEnd()
        {
            SkipSpaces();
            SkipComment();
            if (_i >= _text.Length) return;
            if (StartsWith("\r\n")) _i += 2;
            else if (_text[_i] == '\n') _i++;
            else throw Fail("unexpected text at the end of the line");
        }

        private List<string> ReadKey()
        {
            var parts = new List<string>();
            while (true)
            {
                SkipSpaces();
                char c = Peek(0);
                if (c == '"' || c == '\'')
                {
                    if (Peek(1) == c && Peek(2) == c) throw Fail("a key cannot be a multi-line string");
                    parts.Add(ReadString());
                }
                else
                {
                    int start = _i;
                    while (IsBareKeyChar(Peek(0))) _i++;
                    if (_i == start) throw Fail("expected a key");
                    parts.Add(_text.Substring(start, _i - start));
                }
                SkipSpaces();
                if (Peek(0) != '.') return parts;
                _i++;
            }
        }

        private static bool IsBareKeyChar(char c) =>
            (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-';

        private object ReadValue()
        {
            char c = Peek(0);
            if (c == '"' || c == '\'') return ReadString();
            if (c == '[') return ReadArray();
            if (c == '{') return ReadInlineTable();
            int start = _i;
            while (_i < _text.Length && "+-.:_".IndexOf(_text[_i]) >= 0 || IsBareKeyChar(Peek(0))) _i++;
            // 日期和时间之间可以是一个空格：1979-05-27 07:32:00
            if (_i - start == 10 && _text[start + 4] == '-' && Peek(0) == ' ' && char.IsDigit(Peek(1)) && char.IsDigit(Peek(2)) && Peek(3) == ':')
            {
                _i++;
                while (_i < _text.Length && "+-.:".IndexOf(_text[_i]) >= 0 || IsBareKeyChar(Peek(0))) _i++;
            }
            string raw = _text.Substring(start, _i - start);
            if (raw == "true") return true;
            if (raw == "false") return false;
            string digits = raw.TrimStart('+', '-');
            if (digits.Length == 0 || !(char.IsDigit(digits[0]) || digits == "inf" || digits == "nan")) throw Fail("invalid value");
            return new Bare { Text = raw };
        }

        private List<object> ReadArray()
        {
            var items = new List<object>();
            _i++;
            while (true)
            {
                SkipBlank();
                if (Peek(0) == ']') break;
                if (_i >= _text.Length) throw Fail("unterminated array");
                items.Add(ReadValue());
                SkipBlank();
                if (Peek(0) == ',') _i++;
                else if (Peek(0) != ']') throw Fail("expected ',' or ']' in the array");
            }
            _i++;
            _sealed.Add(items);
            return items;
        }

        private Dictionary<string, object> ReadInlineTable()
        {
            var table = NewTable();
            _i++;
            while (true)
            {
                SkipBlank(); // TOML 1.1 起内联表也能换行
                if (Peek(0) == '}') break;
                if (_i >= _text.Length) throw Fail("unterminated inline table");
                var key = ReadKey();
                if (Peek(0) != '=') throw Fail("expected '=' after the key");
                _i++;
                SkipSpaces();
                Assign(table, key, ReadValue());
                SkipBlank();
                if (Peek(0) == ',') _i++;
                else if (Peek(0) != '}') throw Fail("expected ',' or '}' in the inline table");
            }
            _i++;
            Seal(table);
            return table;
        }

        private void Seal(Dictionary<string, object> table)
        {
            _sealed.Add(table);
            foreach (var child in table.Values.OfType<Dictionary<string, object>>()) Seal(child);
        }

        // ------------------------------------------------------------------ 字符串

        private string ReadString()
        {
            char q = _text[_i];
            bool multi = Peek(1) == q && Peek(2) == q;
            _i += multi ? 3 : 1;
            if (multi) // 三引号后面紧跟的换行不算内容
            {
                if (StartsWith("\r\n")) _i += 2;
                else if (Peek(0) == '\n') _i++;
            }
            var sb = new StringBuilder();
            while (true)
            {
                if (_i >= _text.Length || (!multi && _text[_i] == '\n')) throw Fail("unterminated string");
                char c = _text[_i];
                if (c == q && !multi)
                {
                    _i++;
                    return sb.ToString();
                }
                if (c == q && Peek(1) == q && Peek(2) == q)
                {
                    while (Peek(3) == q) // 结尾的三个引号前面还能再贴一两个，算内容
                    {
                        sb.Append(q);
                        _i++;
                    }
                    _i += 3;
                    return sb.ToString();
                }
                if (c == '\\' && q == '"') ReadEscape(sb, multi);
                else
                {
                    sb.Append(c);
                    _i++;
                }
            }
        }

        private void ReadEscape(StringBuilder sb, bool multi)
        {
            char c = Peek(1);
            int at = "btnfre\"\\".IndexOf(c);
            if (c != '\0' && at >= 0)
            {
                sb.Append("\b\t\n\f\r\u001b\"\\"[at]);
                _i += 2;
                return;
            }
            int hex = c == 'x' ? 2 : c == 'u' ? 4 : c == 'U' ? 8 : 0;
            if (hex > 0 && _i + 2 + hex <= _text.Length &&
                int.TryParse(_text.Substring(_i + 2, hex), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int code) &&
                code >= 0 && code <= 0x10FFFF && !(code >= 0xD800 && code <= 0xDFFF))
            {
                sb.Append(char.ConvertFromUtf32(code));
                _i += 2 + hex;
                return;
            }
            // 多行字符串里行尾的反斜杠：接上下一行，跳过中间的空白
            int next = _i + 1;
            while (multi && next < _text.Length && (_text[next] == ' ' || _text[next] == '\t' || _text[next] == '\r')) next++;
            if (!multi || next >= _text.Length || _text[next] != '\n') throw Fail("invalid escape in the string");
            while (next < _text.Length && (_text[next] == ' ' || _text[next] == '\t' || _text[next] == '\r' || _text[next] == '\n')) next++;
            _i = next;
        }
    }
}
