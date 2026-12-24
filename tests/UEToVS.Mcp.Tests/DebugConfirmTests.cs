using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using UEToVS.Core.Storage;
using UEToVS.Mcp.Data;
using UEToVS.Mcp.Server;
using UEToVS.Mcp.Tools;
using Xunit;

namespace UEToVS.Mcp.Tests
{
    /// <summary>debug_session 的 stop / restart 先问用户：假的 VS 管道 + 真的 MCP 会话（内存里的流）。</summary>
    public sealed class DebugConfirmTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "uetovs-confirm-" + Guid.NewGuid().ToString("N"), "MyGame");
        private readonly CodeIndex _index;
        private readonly ToolCatalog _catalog;
        private readonly ToolInvoker _invoker;
        private readonly CancellationTokenSource _vsStop = new CancellationTokenSource();
        private readonly ConcurrentQueue<string> _ops = new ConcurrentQueue<string>();
        private volatile string _mode = "run";
        private volatile bool _settingOff;
        private volatile int _busy;

        public DebugConfirmTests()
        {
            Directory.CreateDirectory(_dir);
            _index = new CodeIndex(_dir, DataSourceMode.Auto);
            _catalog = new ToolCatalog(_index) { Env = _ => null };
            _invoker = new ToolInvoker(_catalog);
            string pipe = "uetovs-test-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            string file = StoragePaths.ForSolution(_dir).DebugEndpoint;
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.WriteAllText(file, new JsonObject { ["protocol"] = 1, ["pipe"] = pipe, ["token"] = "tok" }.ToJsonString());
            _ = Task.Run(() => FakeVsAsync(pipe));
        }

        public void Dispose()
        {
            _vsStop.Cancel();
            _index.Dispose();
            try { Directory.Delete(Path.GetDirectoryName(_dir), true); } catch (IOException) { }
        }

        /// <summary>一直应答的假 VS：status 按 _mode 回，stop 之后就不在调试了。</summary>
        private async Task FakeVsAsync(string pipe)
        {
            NamedPipeServerStream Listen() => new NamedPipeServerStream(pipe, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
            var next = Listen();
            while (!_vsStop.IsCancellationRequested)
            {
                using var server = next;
                await server.WaitForConnectionAsync(_vsStop.Token);
                next = Listen(); // 先开好下一个再应答，管道不断档（和真 VS 一样）
                var utf8 = new UTF8Encoding(false);
                using var reader = new StreamReader(server, utf8, false, 4096, true);
                using var writer = new StreamWriter(server, utf8, 4096, true) { NewLine = "\n", AutoFlush = true };
                var req = (JsonObject)JsonNode.Parse(await reader.ReadLineAsync());
                string op = (string)req["op"];
                if (op == "status" && _busy > 0)
                {
                    _busy--;
                    await writer.WriteLineAsync(new JsonObject { ["id"] = "1", ["ok"] = false, ["error"] = "VS 正忙" }.ToJsonString());
                    continue;
                }
                if (op != "status")
                {
                    _ops.Enqueue(op);
                    _mode = op == "stop" ? "design" : "run";
                }
                var result = new JsonObject { ["mode"] = _mode };
                if (op == "status")
                {
                    if (_mode != "design") result["processes"] = new JsonArray(new JsonObject { ["pid"] = 4321, ["name"] = "UnrealEditor.exe" });
                    if (_settingOff) result["stopWithoutAsking"] = true;
                }
                await writer.WriteLineAsync(new JsonObject { ["id"] = "1", ["ok"] = true, ["result"] = result }.ToJsonString());
            }
        }

        /// <summary>真的 MCP 会话；answer = null 时客户端不声明支持弹窗。</summary>
        private sealed class Session : IAsyncDisposable
        {
            private readonly CancellationTokenSource _cts = new CancellationTokenSource();
            private Task _run;
            private McpServer _server;
            public McpClient Client { get; private set; }
            public readonly ConcurrentQueue<ElicitRequestParams> Asked = new ConcurrentQueue<ElicitRequestParams>();

            public static async Task<Session> StartAsync(ToolInvoker invoker, Func<CancellationToken, Task<string>> answer)
            {
                var s = new Session();
                var toServer = new Pipe();
                var toClient = new Pipe();
                s._server = McpServer.Create(new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream(), "uetovs-test"), McpServerFactory.CreateOptions(invoker));
                s._run = s._server.RunAsync(s._cts.Token);
                var options = new McpClientOptions { ClientInfo = new Implementation { Name = "codex-mcp-client", Title = "Codex", Version = "1" } };
                if (answer != null)
                {
                    options.Handlers = new McpClientHandlers
                    {
                        ElicitationHandler = async (p, ct) =>
                        {
                            s.Asked.Enqueue(p);
                            return new ElicitResult { Action = await answer(ct) };
                        },
                    };
                }
                s.Client = await McpClient.CreateAsync(new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()), options);
                return s;
            }

            public async ValueTask DisposeAsync()
            {
                await Client.DisposeAsync();
                _cts.Cancel();
                try { await _run; } catch (OperationCanceledException) { }
                await _server.DisposeAsync();
            }
        }

        private static async Task<(bool IsError, JsonElement Json)> Call(Session s, object args)
        {
            var map = Tree.Args(args).ToDictionary(kv => kv.Key, kv => (object)kv.Value);
            var r = await s.Client.CallToolAsync("debug_session", map);
            using var doc = JsonDocument.Parse(Assert.IsType<TextContentBlock>(r.Content.Single()).Text);
            return (r.IsError == true, doc.RootElement.Clone());
        }

        private static Func<CancellationToken, Task<string>> After(int ms, string action) => async ct =>
        {
            await Task.Delay(ms, ct);
            return action;
        };

        private static string ErrorOf((bool IsError, JsonElement Json) r)
        {
            Assert.True(r.IsError, r.Json.ToString());
            return r.Json.GetProperty("error").GetString();
        }

        [Theory]
        [InlineData("stop", "停止 VS 调试")]
        [InlineData("restart", "重启 VS 调试")]
        public async Task Accepted_Runs_AndTheWindowSaysWhatWillHappen(string action, string what)
        {
            await using var s = await Session.StartAsync(_invoker, After(0, "accept")); // 点得再快也算同意
            var r = await Call(s, new { action });
            Assert.False(r.IsError, r.Json.ToString());
            Assert.Equal(new[] { action }, _ops);
            var asked = Assert.Single(s.Asked);
            Assert.Contains(what, asked.Message);
            Assert.Contains("UnrealEditor.exe，PID 4321", asked.Message);
            Assert.Contains("项目：MyGame", asked.Message);
            Assert.Contains("100 秒", asked.Message);
            Assert.Contains("「Agent 停止调试前先问我」", asked.Message);
            Assert.Empty(asked.RequestedSchema.Properties); // 空表单：两家都直接给允许 / 拒绝
        }

        [Theory]
        [InlineData("decline")]
        [InlineData("cancel")]
        public async Task Refused_DoesNotRun(string answer)
        {
            await using var s = await Session.StartAsync(_invoker, After(UserPrompt.FastMs + 200, answer));
            var r = await Call(s, new { action = "stop" });
            Assert.Equal("user_declined", ErrorOf(r));
            Assert.Contains("不要换别的办法", r.Json.GetProperty("message").GetString());
            Assert.Empty(_ops);
        }

        [Theory]
        [InlineData("cancel")] // claude -p、codex exec
        [InlineData("decline")] // Codex 设成从不询问
        public async Task AnsweredTooFastToBeAPerson_MeansTheWindowCannotShow(string answer)
        {
            await using var s = await Session.StartAsync(_invoker, After(0, answer));
            var r = await Call(s, new { action = "restart" });
            Assert.Equal("confirm_unavailable", ErrorOf(r));
            string text = r.Json.GetProperty("message").GetString();
            Assert.Contains("Codex 现在弹不出确认窗口", text);
            Assert.Contains("在 VS 里自己点重新启动", text);
            Assert.Contains("「Agent 停止调试前先问我」", text);
            Assert.Empty(_ops);
        }

        [Fact]
        public async Task ClientWithoutElicitation_OrFailing_IsNotRun()
        {
            await using (var s = await Session.StartAsync(_invoker, null))
                Assert.Equal("confirm_unavailable", ErrorOf(await Call(s, new { action = "stop" })));
            await using (var s = await Session.StartAsync(_invoker, _ => throw new InvalidOperationException("no ui")))
                Assert.Equal("confirm_unavailable", ErrorOf(await Call(s, new { action = "stop" })));
            Assert.Empty(_ops);
        }

        [Fact]
        public async Task NobodyClicks_TheWindowIsClosed_AndALateYesDoesNothing()
        {
            _catalog.ConfirmWaitMs = 1000;
            var closed = new TaskCompletionSource<bool>();
            await using var s = await Session.StartAsync(_invoker, async ct =>
            {
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { closed.TrySetResult(true); } // 收到 notifications/cancelled，窗口收起
                return "accept"; // 迟到的同意
            });
            var r = await Call(s, new { action = "stop" });
            Assert.Equal("confirm_timeout", ErrorOf(r));
            Assert.Contains("之后再点也不算", r.Json.GetProperty("message").GetString());
            Assert.True(await closed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            await Task.Delay(200);
            Assert.Empty(_ops);
        }

        [Fact]
        public async Task CancellingTheToolCall_ClosesTheWindow_AndDoesNotRun()
        {
            var shown = new TaskCompletionSource<bool>();
            var closed = new TaskCompletionSource<bool>();
            await using var s = await Session.StartAsync(_invoker, async ct =>
            {
                shown.TrySetResult(true);
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { closed.TrySetResult(true); }
                return "accept";
            });
            using var cts = new CancellationTokenSource();
            var call = s.Client.CallToolAsync("debug_session", new Dictionary<string, object> { ["action"] = "stop" }, cancellationToken: cts.Token).AsTask();
            await shown.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
            Assert.True(await closed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Empty(_ops);
        }

        [Fact]
        public async Task NotAsked_WhenNothingWouldBeLost_OrTheUserSaidSo()
        {
            await using var s = await Session.StartAsync(_invoker, After(0, "cancel"));

            Assert.False((await Call(s, new { action = "stop", detach = true })).IsError); // 只断开，UE 接着跑
            Assert.False((await Call(s, new { action = "restart" })).IsError); // 假 VS 收到 stop 就不在调试了：等于 start
            _settingOff = true;
            Assert.False((await Call(s, new { action = "restart" })).IsError); // 设置里关了
            _settingOff = false;
            _catalog.Env = name => name == "AGENT_PANEL_RUN" ? "1" : null;
            Assert.False((await Call(s, new { action = "stop" })).IsError); // 面板启动的对话由面板管
            _catalog.Env = _ => null;
            Assert.False((await Call(s, new { action = "stop" })).IsError); // 没在调试
            Assert.False((await Call(s, new { action = "pause", wait_ms = 0 })).IsError); // 别的动作不问

            Assert.Empty(s.Asked);
            Assert.Equal(new[] { "stop", "restart", "restart", "stop", "stop", "pause" }, _ops);
        }

        [Fact]
        public async Task BusyVs_IsAskedAgain_AndUnknownStateIsTreatedAsDebugging()
        {
            _mode = "design";
            await using var s = await Session.StartAsync(_invoker, After(0, "cancel"));
            _busy = 2; // 撞上面板卡片的查询，隔一会儿就好
            Assert.False((await Call(s, new { action = "stop" })).IsError);
            Assert.Empty(s.Asked);
            _busy = 3; // 一直忙：不知道在不在调试，照问
            Assert.Equal("confirm_unavailable", ErrorOf(await Call(s, new { action = "stop" })));
            Assert.Single(s.Asked);
            Assert.Equal(new[] { "stop" }, _ops);
        }

        [Fact]
        public async Task TwoStopsAtOnce_AskOnce()
        {
            await using var s = await Session.StartAsync(_invoker, After(300, "accept"));
            var both = await Task.WhenAll(Call(s, new { action = "stop" }), Call(s, new { action = "stop" }));
            Assert.All(both, r => Assert.False(r.IsError));
            Assert.Single(s.Asked); // 第二个等第一个停完，看到已经不在调试
        }

        /// <summary>
        /// 线路上的原文，照 Claude Code 2.1.358 / codex-cli 0.180.0 的顺序：server/discover 要回 -32601（不然走没有「撤窗口」的新版协议），
        /// 再 initialize；弹窗是服务端发的 elicitation/create，到点发 notifications/cancelled 带同一个编号。
        /// </summary>
        [Fact]
        public async Task OnTheWire_DiscoverIsRefused_AndTheTimeoutCancelsTheRequest()
        {
            _catalog.ConfirmWaitMs = 1000;
            var toServer = new Pipe();
            var toClient = new Pipe();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using var server = McpServer.Create(new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream(), "uetovs-test"), McpServerFactory.CreateOptions(_invoker));
            var run = server.RunAsync(cts.Token);
            using var writer = new StreamWriter(toServer.Writer.AsStream(), new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true };
            using var reader = new StreamReader(toClient.Reader.AsStream(), new UTF8Encoding(false));
            async Task<JsonNode> Read() => JsonNode.Parse(await reader.ReadLineAsync(cts.Token));

            await writer.WriteLineAsync(@"{""jsonrpc"":""2.0"",""id"":""d-1"",""method"":""server/discover"",""params"":{""_meta"":{""io.modelcontextprotocol/protocolVersion"":""2026-07-28"",""io.modelcontextprotocol/clientInfo"":{""name"":""claude-code"",""version"":""2.1.358""},""io.modelcontextprotocol/clientCapabilities"":{""elicitation"":{""form"":{},""url"":{}}}}}}");
            var refused = await Read();
            Assert.Equal("d-1", (string)refused["id"]);
            Assert.Equal(-32601, (int)refused["error"]["code"]);

            await writer.WriteLineAsync(@"{""jsonrpc"":""2.0"",""id"":0,""method"":""initialize"",""params"":{""protocolVersion"":""2025-11-25"",""capabilities"":{""elicitation"":{}},""clientInfo"":{""name"":""claude-code"",""version"":""2.1.358""}}}");
            Assert.Equal("2025-11-25", (string)(await Read())["result"]["protocolVersion"]);
            await writer.WriteLineAsync(@"{""jsonrpc"":""2.0"",""method"":""notifications/initialized""}");

            await writer.WriteLineAsync(@"{""jsonrpc"":""2.0"",""id"":1,""method"":""tools/call"",""params"":{""name"":""debug_session"",""arguments"":{""action"":""stop""}}}");
            var ask = await Read();
            Assert.Equal("elicitation/create", (string)ask["method"]);
            Assert.Equal(@"{""type"":""object"",""properties"":{}}", ask["params"]["requestedSchema"].ToJsonString());

            var later = new[] { await Read(), await Read() }; // 撤窗口的通知和工具结果，先后不定
            var cancelled = Assert.Single(later, m => (string)m["method"] == "notifications/cancelled");
            Assert.Equal(ask["id"].ToJsonString(), cancelled["params"]["requestId"].ToJsonString());
            var result = Assert.Single(later, m => m["result"] != null);
            Assert.True((bool)result["result"]["isError"]);
            Assert.Contains("confirm_timeout", result["result"].ToJsonString());
            Assert.Empty(_ops);
            cts.Cancel();
            try { await run; } catch (OperationCanceledException) { }
        }
    }
}
