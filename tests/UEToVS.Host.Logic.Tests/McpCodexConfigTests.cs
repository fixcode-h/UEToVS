using System;
using System.IO;
using System.Linq;
using System.Text;
using UEToVS.Host.Logic.Mcp;
using Xunit;

namespace UEToVS.Host.Logic.Tests
{
    /// <summary>把 uetovs 写进 Codex 的 config.toml：只动我们那张表，认不出的写法不写。</summary>
    public class McpCodexConfigTests
    {
        private const string Launcher = @"C:\Users\张 三\AppData\Local\UEToVS\Mcp\uetovs-mcp.cmd";
        private const string LauncherToml = "\"C:\\\\Users\\\\张 三\\\\AppData\\\\Local\\\\UEToVS\\\\Mcp\\\\uetovs-mcp.cmd\"";
        private const string OurTable =
            "[mcp_servers.uetovs]\n" +
            "command = " + LauncherToml + "\n" +
            "args = []\n" +
            "env_vars = [\"AGENT_PANEL_RUN\"]\n";

        private static string Updated(string existing)
        {
            var r = McpConfig.MergeCodex(existing, Launcher);
            Assert.True(r.Outcome == McpMergeOutcome.Updated, r.Outcome + ": " + r.Error);
            // 再写一次不该再有变化，否则每次执行都会改文件
            var again = McpConfig.MergeCodex(r.Json, Launcher);
            Assert.Equal(McpMergeOutcome.Unchanged, again.Outcome);
            Assert.Equal(r.Json, again.Json);
            return r.Json;
        }

        private static void Refused(string existing, string because = null)
        {
            var r = McpConfig.MergeCodex(existing, Launcher);
            Assert.True(r.Outcome == McpMergeOutcome.Invalid, r.Outcome + ":\n" + r.Json);
            Assert.Equal(existing, r.Json);
            Assert.False(string.IsNullOrEmpty(r.Error));
            if (because != null) Assert.Contains(because, r.Error);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("\r\n  \r\n")]
        public void NoFile_WritesJustOurTable(string existing)
        {
            var r = McpConfig.MergeCodex(existing, Launcher);
            Assert.Equal(McpMergeOutcome.Created, r.Outcome);
            Assert.Equal(OurTable, r.Json.Replace("\r\n", "\n"));
            var doc = TomlDocument.Parse(r.Json);
            Assert.Equal(Launcher, doc.At("mcp_servers", "uetovs", "command"));
            Assert.Null(doc.At("mcp_servers", "uetovs", "cwd"));
        }

        [Fact]
        public void OtherTables_AreKeptByteForByte_OursGoesLast()
        {
            string existing =
                "# 我的配置\n" +
                "model = \"gpt-5.5\"   # 注释\n" +
                "notify = [\n  \"a\", # [mcp_servers.uetovs]\n  \"b\",\n]\n" +
                "\n" +
                "[mcp_servers.github]\nurl = 'https://example.com/mcp'\n" +
                "[projects.'D:\\Proj']\ntrust_level = \"trusted\"\n" +
                "[tui]\nnotice = \"\"\"\n[mcp_servers.uetovs]\ncommand = \"不是表\"\n\"\"\"\n";
            string text = Updated(existing);
            Assert.Equal(existing + "\n" + OurTable, text);
            Assert.Equal(1, McpConfig.MergeCodex(existing, Launcher).OtherServers);
        }

        [Fact]
        public void LastLineWithoutNewline_IsNotGluedToOurHeader()
        {
            Assert.Equal("[tui]\ntheme = \"dark\"\n\n" + OurTable, Updated("[tui]\ntheme = \"dark\""));
            // 整个文件一个换行都没有时跟系统走（Windows 上是 CRLF），这里只核对分行分对了
            Assert.Equal("[tui] # 结尾\n\n" + OurTable, Updated("[tui] # 结尾").Replace("\r\n", "\n"));
        }

        [Fact]
        public void OurCurrentForm_IsLeftAlone()
        {
            var r = McpConfig.MergeCodex("model = \"x\"\n\n" + OurTable, Launcher);
            Assert.Equal(McpMergeOutcome.Unchanged, r.Outcome);
        }

        [Fact]
        public void OldForms_AreBroughtUpToDateInPlace()
        {
            // cmd /c 启动器 + 只对一个项目有用的目录
            Assert.Equal(OurTable, Updated(
                "[mcp_servers.uetovs]\ncommand = \"cmd\"\n" +
                "args = [\"/c\", '%LOCALAPPDATA%\\UEToVS\\Mcp\\uetovs-mcp.cmd', \"--solution-dir\", 'D:\\Proj']\n" +
                "env_vars = [\"AGENT_PANEL_RUN\"]\n"));
            // 直接指向某一版扩展里的 exe（扩展一升级路径就没了），跨行的数组，缺 env_vars
            Assert.Equal(
                "[mcp_servers.uetovs]\nenv_vars = [\"AGENT_PANEL_RUN\"]\ncommand = " + LauncherToml + " # 注释\nargs = []\n",
                Updated("[mcp_servers.uetovs]\ncommand = 'C:\\Ext\\UEToVS.Mcp.exe' # 注释\nargs = [\n  \"--solution-dir\",\n  'D:\\Proj', # 项目\n]\n"));
        }

        [Fact]
        public void OnlyTheHeader_GetsAllKeys_AlsoWithoutATrailingNewline()
        {
            Assert.Equal(OurTable, Updated("[mcp_servers.uetovs]\n"));
            Assert.Equal(OurTable, Updated("[mcp_servers.uetovs]").Replace("\r\n", "\n"));
        }

        [Fact]
        public void UsersOwnKeysArgumentsAndComments_AreKept()
        {
            string text = Updated(
                "[mcp_servers.uetovs] # 我加的\n" +
                "startup_timeout_sec = 30\n" +
                "command = \"old\"\n" +
                "args = [\"--solution-dir\", \"D:/Proj\", \"--verbose\"]\n" +
                "env_vars = [\"MY_VAR\", { name = \"OTHER\", source = \"local\" }]\n" +
                "# 末尾的注释\n" +
                "[mcp_servers.uetovs.env]\nA = \"1\"\n" +
                "[mcp_servers.uetovs.tools.debug_session]\napproval_mode = \"approve\"\n");
            Assert.Equal(
                "[mcp_servers.uetovs] # 我加的\n" +
                "startup_timeout_sec = 30\n" +
                "command = " + LauncherToml + "\n" +
                "args = [\"--verbose\"]\n" +
                "env_vars = [\"AGENT_PANEL_RUN\", \"MY_VAR\", { name = \"OTHER\", source = \"local\" }]\n" +
                "# 末尾的注释\n" +
                "[mcp_servers.uetovs.env]\nA = \"1\"\n" +
                "[mcp_servers.uetovs.tools.debug_session]\napproval_mode = \"approve\"\n", text);
        }

        [Fact]
        public void VariableNamedAsATable_CountsAsPresent()
        {
            string existing = OurTable.Replace("[\"AGENT_PANEL_RUN\"]", "[{ name = \"AGENT_PANEL_RUN\" }]");
            Assert.Equal(McpMergeOutcome.Unchanged, McpConfig.MergeCodex(existing, Launcher).Outcome);
        }

        [Fact]
        public void CodexPutsItsOwnTableRightAfterOurs()
        {
            // Codex 自己加 [tui] 时不留空行：只能靠读懂结构，不能靠空行认表的结尾
            string tail = "[tui.model_availability_nux]\n\"gpt-5.5\" = 4\n\n[projects.\"D:\\\\Proj\"]\ntrust_level = \"trusted\"\n";
            string existing = "[mcp_servers.uetovs]\ncommand = \"old\"\n" + tail;
            Assert.Equal(
                "[mcp_servers.uetovs]\nargs = []\nenv_vars = [\"AGENT_PANEL_RUN\"]\ncommand = " + LauncherToml + "\n" + tail, Updated(existing));
        }

        [Fact]
        public void Crlf_StaysCrlf()
        {
            string existing = "model = \"x\"\r\n\r\n[tui]\r\ntheme = \"dark\"\r\n";
            Assert.Equal(existing + "\r\n" + OurTable.Replace("\n", "\r\n"), Updated(existing));
            string old = "[mcp_servers.uetovs]\r\ncommand = \"old\"\r\n[tui]\r\ntheme = \"dark\"\r\n";
            string text = Updated(old);
            Assert.Equal(
                "[mcp_servers.uetovs]\r\nargs = []\r\nenv_vars = [\"AGENT_PANEL_RUN\"]\r\ncommand = " + LauncherToml + "\r\n[tui]\r\ntheme = \"dark\"\r\n", text);
        }

        [Theory]
        [InlineData("[ mcp_servers . \"uetovs\" ]")]
        [InlineData("['mcp_servers'.uetovs]")]
        public void HeaderWrittenDifferently_IsStillOurs(string header) =>
            Assert.StartsWith(header + "\n", Updated(header + "\ncommand = \"old\"\n"));

        [Fact]
        public void OnlySubTables_GetTheirHeaderAppended()
        {
            string existing = "[mcp_servers.uetovs.env]\nA = \"1\"\n";
            Assert.Equal(existing + "\n" + OurTable, Updated(existing));
        }

        [Theory]
        [InlineData("mcp_servers = { uetovs = { command = \"x\" } }\n")]
        [InlineData("mcp_servers = { other = { command = \"x\" } }\n")]
        [InlineData("[mcp_servers]\nuetovs = { command = \"x\", args = [] }\n")]
        [InlineData("[mcp_servers]\nuetovs.command = \"x\"\n")]
        [InlineData("mcp_servers.uetovs.command = \"x\"\n")]
        [InlineData("mcp_servers.uetovs = { command = \"x\" }\n")]
        [InlineData("[[mcp_servers.uetovs]]\ncommand = \"x\"\n")]
        [InlineData("[[mcp_servers]]\nuetovs = 1\n")]
        [InlineData("[mcp_servers.uetovs]\ncommand = [\"x\"]\n")]
        [InlineData("[mcp_servers.uetovs]\ncommand = \"x\"\nargs = \"--a\"\n")]
        [InlineData("[mcp_servers.uetovs]\ncommand = \"x\"\nargs = [1]\n")]
        [InlineData("[mcp_servers.uetovs]\ncommand = \"x\"\nenv_vars = \"A\"\n")]
        [InlineData("[mcp_servers.uetovs]\ncommand.x = \"x\"\n")]
        public void OtherForms_AreNotWritten(string existing) => Refused(existing, "[mcp_servers.uetovs]");

        [Fact]
        public void InlineFormOfAnotherServer_DoesNotMatter()
        {
            string existing = "[mcp_servers]\nother = { command = \"x\" }\n";
            Assert.Equal(existing + "\n" + OurTable, Updated(existing));
        }

        [Fact]
        public void RemoteEntry_IsNotWritten() => Refused("[mcp_servers.uetovs]\nurl = \"http://127.0.0.1:1/mcp\"\n", "url");

        [Theory]
        [InlineData("model = \n", "line 1")]
        [InlineData("a = 1\nb = \"没结尾\n", "line 2")]
        [InlineData("a = 1\n[tui\n", "line 2")]
        [InlineData("a = [1, 2\n", "line")]
        [InlineData("a = 1\na = 2\n", "line 2")]
        [InlineData("[tui]\n[tui]\n", "line")]
        [InlineData("a = 1 b = 2\n", "line 1")]
        [InlineData("a = \"\\q\"\n", "line 1")]
        [InlineData("<<<<<<< HEAD\na = 1\n", "line 1")]
        [InlineData("{ \"mcpServers\": {} }", "line 1")]
        public void BrokenFile_IsNotWritten(string existing, string where) => Refused(existing, where);

        [Fact]
        public void Reader_UnderstandsTheWholeLanguage()
        {
            var doc = TomlDocument.Parse(
                "int = 1_000\nneg = -17\nhex = 0xDEAD_beef\nflt = 6.626e-34\ninf = -inf\nyes = true\n" +
                "date = 1979-05-27 07:32:00Z # 空格分开的日期时间\nday = 1979-05-27\n" +
                "lit = 'C:\\x'\nesc = \"\\u5F20\\t\\\"\"\nml = \"\"\"\r\na\\\r\n   b\"\"\"\"\n" +
                "mll = '''\nx''y'''\nnested = [[1, 2], [\"a\", { b = 'c' }],]\nempty = {}\n" +
                "a.\"b.c\".d = 1\n[[list]]\nn = 1\n[list.sub]\nk = 2\n[[list]]\nn = 3\n");
            Assert.Equal("1_000", doc.At("int").ToString());
            Assert.Equal("1979-05-27 07:32:00Z", doc.At("date").ToString());
            Assert.Equal(true, doc.At("yes"));
            Assert.Equal(@"C:\x", doc.At("lit"));
            Assert.Equal("张\t\"", doc.At("esc"));
            Assert.Equal("ab\"", doc.At("ml"));
            Assert.Equal("x''y", doc.At("mll"));
            Assert.Equal("1", doc.At("a", "b.c", "d").ToString());
            Assert.Equal(2, ((System.Collections.Generic.List<object>)doc.At("list")).Count);
            Assert.Equal(2, doc.Statements.Count(s => s.Kind == TomlDocument.StatementKind.TableArray));
        }

        [Fact]
        public void ConfigPath_FollowsCodexHome()
        {
            Assert.Equal(Path.Combine("U", ".codex", "config.toml"), McpConfig.ResolveCodexConfigPath(null, "U"));
            Assert.Equal(Path.Combine("U", ".codex", "config.toml"), McpConfig.ResolveCodexConfigPath(" ", "U"));
            Assert.Equal(Path.Combine("H", "config.toml"), McpConfig.ResolveCodexConfigPath("H", "U"));
        }

        [Fact]
        public void File_IsCreatedMergedAndLeftAlone()
        {
            string dir = Path.Combine(Path.GetTempPath(), "uetovs-codex-" + Guid.NewGuid().ToString("N"));
            string path = Path.Combine(dir, ".codex", "config.toml");
            try
            {
                Assert.Equal(McpMergeOutcome.Created, McpConfig.ApplyToCodexFile(path, Launcher).Outcome);
                var written = File.GetLastWriteTimeUtc(path);
                Assert.Equal(McpMergeOutcome.Unchanged, McpConfig.ApplyToCodexFile(path, Launcher).Outcome);
                Assert.Equal(written, File.GetLastWriteTimeUtc(path));

                // 带 BOM 的还带着，不带的不加
                File.WriteAllText(path, "model = \"模型\"\n", new UTF8Encoding(true));
                Assert.Equal(McpMergeOutcome.Updated, McpConfig.ApplyToCodexFile(path, Launcher).Outcome);
                Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF, (byte)'m' }, File.ReadAllBytes(path).Take(4).ToArray());

                // 不是 UTF-8（例如存成了 GBK）：硬读会把字换成问号再写回去，所以不动
                byte[] gbk = { (byte)'#', 0xC4, 0xE3, (byte)'\n' };
                File.WriteAllBytes(path, gbk);
                Assert.Equal(McpMergeOutcome.Invalid, McpConfig.ApplyToCodexFile(path, Launcher).Outcome);
                Assert.Equal(gbk, File.ReadAllBytes(path));
                Assert.Equal(new[] { path }, Directory.GetFiles(Path.GetDirectoryName(path)));
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }
    }
}
