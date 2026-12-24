using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UEToVS.Host.Logic.Localization;

namespace UEToVS.Host.Logic.Mcp
{
    /// <summary>
    /// Codex 的用户级配置（<c>config.toml</c>）里的 uetovs 那张表。
    /// 只在原文上追加或改 <c>[mcp_servers.uetovs]</c> 里属于我们的三个键，别的一个字不动：这个文件用户自己写、Codex 自己也写
    /// （信任的项目、[tui]、工具授权），整份重写会丢注释和排版。读不通、或者用了别的写法就不写，只说清楚怎么办。
    /// </summary>
    public static partial class McpConfig
    {
        /// <summary>Agent 面板给它启动的每个进程设的变量。Codex 不把自己的环境变量传给 MCP 进程，要在 env_vars 里点名。</summary>
        public const string PanelRunVariable = "AGENT_PANEL_RUN";

        private static readonly string[] CodexTablePath = { "mcp_servers", ServerName };

        /// <summary>%CODEX_HOME%\config.toml；没设这个变量时是用户目录下的 .codex\config.toml（和 Codex 自己找的一样）。</summary>
        public static string ResolveCodexConfigPath(string codexHome, string userProfile) =>
            System.IO.Path.Combine(string.IsNullOrWhiteSpace(codexHome) ? System.IO.Path.Combine(userProfile ?? string.Empty, ".codex") : codexHome.Trim(), "config.toml");

        /// <summary>
        /// 整张表。command 写启动器的绝对路径：Codex 不展开环境变量，而这个文件是用户自己的，不进版本库。
        /// 不写解决方案目录：服务启动时从当前目录往上找，这一条全局的就够所有项目用。
        /// </summary>
        public static string BuildCodexTable(string launcherPath, string newline) =>
            $"[mcp_servers.{ServerName}]{newline}" +
            $"command = {TomlString(launcherPath)}{newline}" +
            $"args = []{newline}" +
            $"env_vars = [{TomlString(PanelRunVariable)}]{newline}";

        /// <summary>把 uetovs 合并进 config.toml 的原文；结果的 <see cref="McpMergeResult.Json"/> 是合并后的全文。</summary>
        public static McpMergeResult MergeCodex(string existing, string launcherPath)
        {
            if (string.IsNullOrWhiteSpace(existing))
                return new McpMergeResult { Outcome = McpMergeOutcome.Created, Json = BuildCodexTable(launcherPath, Environment.NewLine) };

            McpMergeResult Refuse(string why) => new McpMergeResult { Outcome = McpMergeOutcome.Invalid, Error = why, Json = existing };
            TomlDocument doc;
            try
            {
                doc = TomlDocument.Parse(existing);
            }
            catch (TomlFormatException ex)
            {
                return Refuse(McpStrings.CodexNotToml(ex.Message));
            }
            if (doc.Statements.Any(IsOtherCodexForm)) return Refuse(McpStrings.CodexOtherForm);

            int first = existing.IndexOf('\n');
            string newline = first < 0 ? Environment.NewLine : first > 0 && existing[first - 1] == '\r' ? "\r\n" : "\n";
            var header = doc.Statements.FirstOrDefault(s => s.Kind == TomlDocument.StatementKind.Table && s.Key.SequenceEqual(CodexTablePath));
            string text;
            if (header == null)
            {
                string gap = existing.EndsWith("\n", StringComparison.Ordinal) ? newline : newline + newline;
                text = existing + gap + BuildCodexTable(launcherPath, newline);
            }
            else
            {
                // 远程写法（url）和 command 写在一起，Codex 整个起不来：这张表是用户另有用处，不替他改
                if (doc.At("mcp_servers", ServerName, "url") != null) return Refuse(McpStrings.CodexUrlForm);
                text = EditCodexTable(existing, doc, header, launcherPath, newline);
                if (text == null) return Refuse(McpStrings.CodexOtherForm);
            }
            var others = doc.At("mcp_servers") as Dictionary<string, object>;
            var result = new McpMergeResult
            {
                Outcome = text == existing ? McpMergeOutcome.Unchanged : McpMergeOutcome.Updated,
                Json = text,
                OtherServers = others?.Keys.Count(k => k != ServerName) ?? 0,
            };
            // 写坏了 Codex 整个起不来，所以落盘前把改好的再读一遍，除了我们那三个键必须一模一样
            return result.Outcome == McpMergeOutcome.Unchanged || OnlyOurKeysChanged(doc, text, launcherPath) ? result : Refuse(McpStrings.CodexOtherForm);
        }

        /// <summary>uetovs 写成了内联表、点号键或数组表：这些没法只改一处就保证对，不认，请用户改成单独一张表。</summary>
        private static bool IsOtherCodexForm(TomlDocument.Statement s)
        {
            if (s.Kind == TomlDocument.StatementKind.Table) return false;
            var path = s.Path.ToList();
            int common = path.Zip(CodexTablePath, (a, b) => a == b).TakeWhile(same => same).Count();
            if (common < Math.Min(path.Count, CodexTablePath.Length)) return false;
            return path.Count <= CodexTablePath.Length ||
                (s.Kind == TomlDocument.StatementKind.Pair && (s.Header == null || s.Header.Key.Count < CodexTablePath.Length));
        }

        /// <summary>
        /// 改已有的那张表：command 换成启动器，args 去掉旧写法里我们的参数，env_vars 补上变量名；用户加的键、参数、注释都留着。
        /// 这三个键的类型不对时返回 null。
        /// </summary>
        private static string EditCodexTable(string text, TomlDocument doc, TomlDocument.Statement header, string launcherPath, string newline)
        {
            TomlDocument.Statement Own(string key) =>
                doc.Statements.FirstOrDefault(s => s.Kind == TomlDocument.StatementKind.Pair && s.Header == header && s.Key.Count == 1 && s.Key[0] == key);

            var edits = new List<(int Start, int End, string Text)>();
            var missing = new StringBuilder();

            var command = Own("command");
            if (command == null) missing.Append("command = ").Append(TomlString(launcherPath)).Append(newline);
            else if (!(command.Value is string old)) return null;
            else if (old != launcherPath) edits.Add((command.ValueStart, command.ValueEnd, TomlString(launcherPath)));

            var args = Own("args");
            if (args == null) missing.Append("args = []").Append(newline);
            else
            {
                if (!(args.Value is List<object> list) || !list.All(a => a is string)) return null;
                var have = list.Cast<string>().ToList();
                var want = WithoutOurArgs(have);
                if (want.Count != have.Count) edits.Add((args.ValueStart, args.ValueEnd, "[" + string.Join(", ", want.Select(TomlString)) + "]"));
            }

            var vars = Own("env_vars");
            if (vars == null) missing.Append("env_vars = [").Append(TomlString(PanelRunVariable)).Append(']').Append(newline);
            else if (!(vars.Value is List<object> names)) return null;
            else if (!names.Any(IsPanelRunVariable))
                edits.Add((vars.ValueStart + 1, vars.ValueStart + 1, TomlString(PanelRunVariable) + (names.Count > 0 ? ", " : string.Empty)));

            if (missing.Length > 0)
            {
                // 紧跟表头写：表的末尾可能是用户的注释，或者紧接着 Codex 自己插进来的下一张表
                bool lineEnded = header.End > 0 && text[header.End - 1] == '\n';
                edits.Add((header.End, header.End, (lineEnded ? string.Empty : newline) + missing));
            }
            foreach (var (start, end, replacement) in edits.OrderByDescending(e => e.Start))
                text = text.Substring(0, start) + replacement + text.Substring(end);
            return text;
        }

        /// <summary>去掉以前的写法带的参数：开头的 <c>/c 启动器</c>，和只对一个项目有用的 <c>--solution-dir 目录</c>。</summary>
        private static List<string> WithoutOurArgs(List<string> args)
        {
            var kept = args.ToList();
            if (kept.Count >= 2 && string.Equals(kept[0], "/c", StringComparison.OrdinalIgnoreCase)) kept.RemoveRange(0, 2);
            int at = kept.IndexOf("--solution-dir");
            if (at >= 0) kept.RemoveRange(at, Math.Min(2, kept.Count - at));
            return kept;
        }

        /// <summary>env_vars 的一项可以是名字，也可以是 <c>{ name = "…" }</c>。</summary>
        private static bool IsPanelRunVariable(object item) =>
            item as string == PanelRunVariable ||
            (item is Dictionary<string, object> table && table.TryGetValue("name", out var name) && name as string == PanelRunVariable);

        private static bool OnlyOurKeysChanged(TomlDocument before, string text, string launcherPath)
        {
            TomlDocument after;
            try
            {
                after = TomlDocument.Parse(text);
            }
            catch (TomlFormatException)
            {
                return false;
            }
            bool ours = after.At("mcp_servers", ServerName, "command") as string == launcherPath &&
                after.At("mcp_servers", ServerName, "args") is List<object> args && args.All(a => a is string) &&
                after.At("mcp_servers", ServerName, "env_vars") is List<object> vars && vars.Any(IsPanelRunVariable);
            return ours && TomlDocument.SameValue(WithoutOurKeys(before), WithoutOurKeys(after));
        }

        /// <summary>去掉我们的三个键之后剩下的内容（就地改这份解析结果；因此空下来的表也去掉，新加的和本来就有的才能比）。</summary>
        private static object WithoutOurKeys(TomlDocument doc)
        {
            if (doc.At("mcp_servers") is Dictionary<string, object> servers)
            {
                if (servers.TryGetValue(ServerName, out var value) && value is Dictionary<string, object> own)
                {
                    foreach (var key in new[] { "command", "args", "env_vars" }) own.Remove(key);
                    if (own.Count == 0) servers.Remove(ServerName);
                }
                if (servers.Count == 0) doc.Root.Remove("mcp_servers");
            }
            return doc.Root;
        }

        /// <summary>TOML 的普通字符串：反斜杠和引号要转义（Windows 路径写成 "C:\\Users\\…"）。</summary>
        private static string TomlString(string value)
        {
            var sb = new StringBuilder("\"");
            foreach (char c in value ?? string.Empty)
            {
                if (c == '\\' || c == '"') sb.Append('\\').Append(c);
                else if (c < ' ' || c == '\u007f') sb.Append("\\u").Append(((int)c).ToString("X4"));
                else sb.Append(c);
            }
            return sb.Append('"').ToString();
        }

        /// <summary>读、合并、写回 Codex 的 config.toml。读写文件出错时抛异常；内容认不出时返回 Invalid，文件不动。</summary>
        public static McpMergeResult ApplyToCodexFile(string path, string launcherPath)
        {
            string existing = null;
            bool bom = false;
            if (File.Exists(path))
            {
                byte[] raw = File.ReadAllBytes(path);
                bom = HasUtf8Bom(raw);
                try
                {
                    // 严格按 UTF-8 读：宽松地读会把别的编码的字换成问号，写回去就真的丢了
                    existing = new UTF8Encoding(false, true).GetString(raw, bom ? 3 : 0, raw.Length - (bom ? 3 : 0));
                }
                catch (DecoderFallbackException)
                {
                    return new McpMergeResult { Outcome = McpMergeOutcome.Invalid, Error = McpStrings.CodexNotToml("not UTF-8") };
                }
            }
            var result = MergeCodex(existing, launcherPath);
            if (result.Outcome == McpMergeOutcome.Created || result.Outcome == McpMergeOutcome.Updated) WriteAtomic(path, result.Json, bom);
            return result;
        }
    }
}
