using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using UEToVS.Core.Diagnostics;
using UEToVS.Mcp.Data;

namespace UEToVS.Mcp.Tools
{
    /// <summary>
    /// debug_session 的 stop（没带 detach）和 restart 先问用户：会关掉从 VS 启动的 UE，编辑器里没保存的内容就丢了。
    /// 只有用户明确点了同意才执行，其余（拒绝、没点、弹不出来）都不执行。docs/design/VS-调试控制.md §7。
    /// </summary>
    public sealed partial class ToolCatalog
    {
        private static readonly Logger ConfirmLog = Log.For("Mcp.Tools");

        private readonly SemaphoreSlim _endGate = new SemaphoreSlim(1, 1);

        /// <summary>窗口等多久；单测改短。</summary>
        internal int ConfirmWaitMs { get; set; } = 100_000;

        /// <summary>读环境变量；单测换掉。</summary>
        internal Func<string, string> Env { get; set; } = Environment.GetEnvironmentVariable;

        /// <summary>不用问或用户同意了就返回，否则抛 <see cref="ToolException"/>，说明原样给 Agent。</summary>
        private async Task ConfirmEndAsync(bool stop, UserPrompt prompt, CancellationToken ct)
        {
            // Agent 面板启动的对话：要不要问由面板的授权管，这里再问就是两遍
            if (!string.IsNullOrEmpty(Env("AGENT_PANEL_RUN"))) return;

            var status = await DebugStatusAsync(ct).ConfigureAwait(false);
            if (status != null)
            {
                if ((string)status["mode"] == "design") return; // 没在调试，没有 UE 会被关掉
                if (status["stopWithoutAsking"] is JsonValue off && off.TryGetValue(out bool b) && b) return; // 用户在 UEToVS 设置里关了
            }

            int seconds = ConfirmWaitMs / 1000;
            string what = stop ? "停止 VS 调试" : "重启 VS 调试";
            string message = $"UEToVS：{what}{ProcessesText(status)}。从 VS 启动的 UE 会被关掉，没保存的内容会丢。\n" +
                             $"项目：{Path.GetFileName(_index.SolutionDir.TrimEnd('\\', '/'))}\n" +
                             $"{seconds} 秒内没点就不执行。不想每次都问：VS 的 UEToVS 设置 > Agent / API > MCP，关掉「Agent 停止调试前先问我」。";
            var sw = Stopwatch.StartNew();
            var outcome = prompt == null ? AskOutcome.Cannot : await prompt.AskAsync(message, ConfirmWaitMs, ct).ConfigureAwait(false);
            ConfirmLog.Info("mcp.debug.confirm", null, ("op", stop ? "stop" : "restart"), ("outcome", outcome.ToString()),
                ("client", prompt?.ClientName), ("ms", sw.ElapsedMilliseconds));
            switch (outcome)
            {
                case AskOutcome.Yes:
                    return;
                case AskOutcome.No:
                    throw new ToolException("user_declined", $"用户没有同意：{what}。不要换别的办法做同一件事，先问用户想怎么办。");
                case AskOutcome.Timeout:
                    throw new ToolException("confirm_timeout", $"没有执行：等了 {seconds} 秒用户没有确认，窗口已经收起，之后再点也不算。要做就再调一次。");
                default:
                    throw new ToolException("confirm_unavailable",
                        $"没有执行：{what}要先问用户，但 {prompt?.ClientName ?? "这个 Agent"} 现在弹不出确认窗口（非交互运行，或设成了从不询问）。" +
                        $"请用户在 VS 里自己点{(stop ? "停止" : "重新启动")}，或在 UEToVS 设置里关掉「Agent 停止调试前先问我」再调一次。不要换别的办法关掉 UE。");
            }
        }

        /// <summary>
        /// 现在的调试状态。VS 同一时间只答一个状态查询，面板的调试卡片也在查，撞上时回「VS 正忙」，隔一会儿再试两次；
        /// 还不行就返回 null（不知道在不在调试），调用方当成在调试照问，宁可多问一次。
        /// </summary>
        private async Task<JsonObject> DebugStatusAsync(CancellationToken ct)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return await Debug.CallAsync("status", new JsonObject { ["frames"] = 0 }, 15000, ct).ConfigureAwait(false);
                }
                catch (ToolException ex) when (ex.Code == "vs_timeout" || (ex.Code == "vs_error" && attempt == 3))
                {
                    return null;
                }
                catch (ToolException ex) when (ex.Code == "vs_error")
                {
                    await Task.Delay(500, ct).ConfigureAwait(false);
                }
            }
        }

        /// <summary>「（UnrealEditor.exe，PID 1234）」；不知道是哪个进程时为空。</summary>
        private static string ProcessesText(JsonObject status)
        {
            if (!(status?["processes"] is JsonArray processes) || processes.Count == 0) return "";
            var names = processes.OfType<JsonObject>().Take(3).Select(p => $"{p["name"]}，PID {p["pid"]}");
            return "（" + string.Join("；", names) + "）";
        }
    }
}
