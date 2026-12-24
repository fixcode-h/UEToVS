using UEToVS.Core.Localization;

namespace UEToVS.Host.Logic.Localization
{
    /// <summary>User-visible strings of the MCP integration (kept apart from <see cref="Strings"/> to keep merges simple).</summary>
    public static class McpStrings
    {
        public static string CmdWriteMcpConfig => Loc.T("为 Agent 写入 .mcp.json", "Write .mcp.json for Agents");

        public static string CmdWriteCodexConfig => Loc.T("把 MCP 写进 Codex 配置", "Add MCP to the Codex Configuration");

        public static readonly string[] KwMcp = { "mcp", "agent", "ai", "copilot", "claude", "cursor", ".mcp.json", "智能体", "代理", "配置" };

        public static string SettingEnableMcp => Loc.T("启用 MCP 服务（给 AI Agent 用）", "Enable MCP server (for AI agents)");

        public static string SettingEnableMcpDescription => Loc.T(
            "打开 UE 解决方案时在 .vs\\mcp.json 注册 uetovs MCP 服务器，VS Copilot Agent 模式自动发现；Agent 通过它直接查询 UEToVS 索引（符号、文件、蓝图资产、引用、继承）。关闭则移除该注册。",
            "Registers the uetovs MCP server in .vs\\mcp.json when a UE solution opens, so Visual Studio's Copilot agent mode discovers it; agents then query the UEToVS index (symbols, files, Blueprint assets, references, hierarchy) directly. Turning it off removes the registration.");

        public static string NoSolution => Loc.T("请先打开 Unreal Engine 解决方案。", "Open an Unreal Engine solution first.");

        public static string NotInstalled(string path) => Loc.F("未找到 MCP 服务程序：{0}（请重新安装扩展）。", "MCP server not found: {0} (reinstall the extension).", path);

        public static string Written(string path, int otherServers, bool merged = false) => merged
            ? Loc.F("已在 {0} 里加入 / 更新 uetovs，文件里原有的内容（{1} 个其他服务器、注释）都保留。在该目录启动 Claude Code 即可使用。",
                "Added / updated uetovs in {0}; everything else in the file ({1} other server(s), comments) was kept. Start Claude Code in that folder to use it.", path, otherServers)
            : otherServers > 0
            ? Loc.F("已写入 {0}（保留了其他 {1} 个服务器）。在该目录启动 Claude Code 即可使用。", "Wrote {0} (kept {1} other server(s)). Start Claude Code in that folder to use it.", path, otherServers)
            : Loc.F("已写入 {0}。在该目录启动 Claude Code 即可使用。", "Wrote {0}. Start Claude Code in that folder to use it.", path);

        public static string AlreadyUpToDate(string path) => Loc.F("{0} 已是最新。", "{0} is already up to date.", path);

        public static string InvalidFile(string path, string error) =>
            Loc.F("{0} 不是有效的 JSON，未修改：{1}", "{0} is not valid JSON and was left unchanged: {1}", path, error);

        // ---- Codex 的 config.toml

        public static readonly string[] KwCodex = { "mcp", "agent", "ai", "codex", "config.toml", "toml", "智能体", "代理", "配置" };

        public static string CodexWritten(string path) => Loc.F(
            "已把 uetovs 写进 {0}，文件里别的内容没动。新开一个 Codex 会话就能用，已经开着的要重开。",
            "Added uetovs to {0}; nothing else in the file changed. New Codex sessions can use it; restart the ones already open.", path);

        public static string CodexUnchanged(string path, string error) =>
            Loc.F("{0} 没有改动：{1}", "{0} was left unchanged: {1}", path, error);

        public static string CodexNotToml(string error) =>
            Loc.F("读不懂这份 TOML（{0}），请先改好再写。", "it is not valid TOML ({0}); fix it first.", error);

        public static string CodexOtherForm => Loc.T(
            "里面的 uetovs 不是单独一张 [mcp_servers.uetovs] 表（或者表里 command、args、env_vars 的类型不对）。请把它删掉再执行一次。",
            "its uetovs entry is not a separate [mcp_servers.uetovs] table (or command, args or env_vars has the wrong type). Remove it and run this again.");

        public static string CodexUrlForm => Loc.T(
            "[mcp_servers.uetovs] 里写了 url，指向别的服务。不再需要的话，请把这张表删掉再执行一次。",
            "[mcp_servers.uetovs] has a url and points to another server. If you no longer need it, remove that table and run this again.");

        public static string CodexWriteFailed(string path, string error) =>
            Loc.F("写不了 {0}：{1}", "Could not write {0}: {1}", path, error);

        public static string LauncherMissing(string path) => Loc.F(
            "没能写出 MCP 启动脚本 {0}，Codex 配置没有改。原因见日志。",
            "Could not create the MCP launcher {0}, so the Codex configuration was not changed. See the log.", path);
    }
}
