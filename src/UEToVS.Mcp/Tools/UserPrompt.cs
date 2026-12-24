using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace UEToVS.Mcp.Tools
{
    /// <summary>问用户的结果。</summary>
    public enum AskOutcome
    {
        /// <summary>用户明确点了同意。只有这一种可以往下执行。</summary>
        Yes,

        /// <summary>用户看到窗口后拒绝或关掉了。</summary>
        No,

        /// <summary>到点没人点，窗口已经撤掉。</summary>
        Timeout,

        /// <summary>客户端弹不出窗口（不支持、非交互运行、设成了从不询问），用户没看到。</summary>
        Cannot,
    }

    /// <summary>
    /// 这次工具调用怎么在 Agent 那边弹窗问用户（MCP 的 elicitation）。不依赖 MCP SDK：发请求的函数由 McpServerFactory 给，
    /// 单测给假的。
    /// </summary>
    public sealed class UserPrompt
    {
        /// <summary>
        /// 这么快就回来的「取消 / 拒绝」不是人点的。Claude Code 和 Codex 在 claude -p、codex exec 里也声明支持弹窗，
        /// 实际 0 秒就回 cancel（Codex 设成从不询问时回 decline），所以不能看客户端声明了什么，只能看回得多快。
        /// </summary>
        public const int FastMs = 500;

        private readonly Func<string, CancellationToken, Task<string>> _elicit;

        /// <param name="clientName">Agent 的名字，写进「弹不出来」的说明。</param>
        /// <param name="elicit">
        /// 弹一个空表单，返回 accept / decline / cancel；令牌取消时要让客户端把窗口收起来。客户端没声明支持时传 null。
        /// </param>
        public UserPrompt(string clientName, Func<string, CancellationToken, Task<string>> elicit)
        {
            ClientName = clientName;
            _elicit = elicit;
        }

        public string ClientName { get; }

        /// <summary>弹窗并等用户点，最多等 <paramref name="waitMs"/>；整个调用被取消时照常抛 <see cref="OperationCanceledException"/>。</summary>
        public async Task<AskOutcome> AskAsync(string message, int waitMs, CancellationToken ct)
        {
            if (_elicit == null) return AskOutcome.Cannot;
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(waitMs);
            var shown = Stopwatch.StartNew();
            string action;
            try
            {
                action = await _elicit(message, wait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return wait.IsCancellationRequested ? AskOutcome.Timeout : AskOutcome.Cannot; // 没到点就断的是客户端那边关了
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                return AskOutcome.Cannot; // 客户端回了错误：窗口没弹出来
            }
            if (action == "accept") return AskOutcome.Yes;
            return shown.ElapsedMilliseconds < FastMs ? AskOutcome.Cannot : AskOutcome.No;
        }
    }
}
