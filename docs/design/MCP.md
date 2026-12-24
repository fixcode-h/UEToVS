# UEToVS MCP 服务设计

> 状态：已实现（v0.3.0 起；v0.4.2 加了 UE 专用工具、跨机器可用的 `.mcp.json`、关闭时索引增量落盘）。代码：`src/UEToVS.Mcp`（服务）、`src/UEToVS.Host/Mcp` + `src/UEToVS.Host/Logic/Mcp`（注册）、`tests/UEToVS.Mcp.Tests`。
> 目的：让 AI Agent（VS Copilot Agent 模式、Claude Code、Codex、Cursor、VS Code）直接查询 UEToVS 已有的符号索引、文件列表和蓝图资产，不再靠 grep 全文扫描。

## 1. 调研结论：Visual Studio 的 MCP 是怎么做的

资料来源（2026-11 查阅）：

- Visual Studio 文档《Use MCP servers》：<https://learn.microsoft.com/en-us/visualstudio/ide/mcp-servers>
- Visual Studio 2026 发行说明（18.7 起的 MCP 服务器信任校验、18.10 的 Git MCP）：<https://learn.microsoft.com/en-us/visualstudio/releases/2026/release-notes>
- VS Code MCP 配置参考：<https://code.visualstudio.com/docs/agents/reference/mcp-configuration>
- Claude Code MCP 文档：<https://code.claude.com/docs/en/mcp>
- MCP 规范与 C# 官方 SDK：<https://modelcontextprotocol.io/specification>、<https://github.com/modelcontextprotocol/csharp-sdk>

要点：

| 项目 | 结论 |
|---|---|
| 支持的版本 | VS 2022 17.14 起正式支持（Copilot Agent 模式），VS 2026（18.x）一样支持 |
| 配置文件位置（VS 按顺序全部读取） | `%USERPROFILE%\.mcp.json`（全局）、`<解决方案目录>\.vs\mcp.json`（当前用户 + 当前解决方案，不进版本库）、`<解决方案目录>\.mcp.json`（可提交共享）、`<解决方案目录>\.vscode\mcp.json`、`<解决方案目录>\.cursor\mcp.json` |
| 文件格式 | 根键 `servers`；每项 `type`（`stdio` / `http` / `sse`）、`command`、`args`、`env`、`url`、`headers` 等 |
| 传输方式 | stdio（本地进程）、Streamable HTTP、SSE |
| 工具默认状态 | 新加的服务器工具在 Copilot 工具列表中默认未勾选，需要用户启用 |
| 信任 | 18.7 起首次启动配置文件里的 MCP 服务器会弹出信任确认；文档写明“随扩展一起内置发布的服务器”不弹 |
| 扩展注册 MCP 的 API | **没有公开文档的 API**。VS SDK / VisualStudio.Extensibility 都没有“扩展贡献 MCP 服务器”的入口（VS Code 有 `contributes.mcpServerDefinitionProviders`，VS 没有）。现有第三方 VS 扩展（如 CodingWithCalvin 的 VS MCP Server、LadislavSopko 的 MCP for VS）都是在扩展里起一个 HTTP/SSE 服务，然后让用户手动把地址写进 `.mcp.json` |
| 其他客户端 | VS Code：`.vscode/mcp.json` 用 `servers`，支持 `${workspaceFolder}`；Cursor：`.cursor/mcp.json` 用 `mcpServers`；Claude Code：项目根 `.mcp.json` 用 `mcpServers`，支持 `${VAR}` / `${VAR:-默认值}`，也可 `claude mcp add` |

### 1.1 我们怎么按 VS 的标准来

既然没有注册 API，“按 VS 的标准”就是**写 VS 会读的配置文件**：

1. **自动注册（默认开）**：打开 UE 解决方案时，扩展在 `<解决方案目录>\.vs\mcp.json` 的 `servers` 里维护一个 `uetovs` 条目，指向 VSIX 里自带的 `Engine\Mcp\UEToVS.Mcp.exe`。这个文件只属于当前用户、不进版本库，正好对应“这台机器装了扩展才有”。扩展升级后安装目录会变，所以每次打开解决方案都会刷新路径。设置 **UEToVS 设置 > Agent / API > MCP > 启用 MCP 服务（给 AI Agent 用）**（`HostSettings.EnableMcpServer`，默认开）关掉时删掉这个条目。
2. **命令写共享配置**：**扩展 > UEToVS > 写入 .mcp.json 到项目根目录**（命令 ID `0x0500`，动作 `uetovs.mcp.writeConfig`）写 Claude Code 的项目级 `.mcp.json`，只写 `mcpServers`。位置：从解决方案目录往上找版本库根目录（`.git` 目录或文件、`.svn`（取最外层）、`.hg`、`.plastic`、P4CONFIG 文件——环境变量 `P4CONFIG` 指定的名字或 `.p4config` / `p4config.txt`；都没有时运行 `p4 -ztag -F %clientRoot% info`，客户端根目录包含解决方案时采用），找到就写在版本库根目录，否则写在解决方案目录（UE 项目根目录）。Claude Code 通常在版本库根目录启动。这个文件会进版本库，所以条目里**不写本机绝对路径**：`command` 是 `cmd`，`args` 是 `/c %LOCALAPPDATA%\UEToVS\Mcp\uetovs-mcp.cmd --solution-dir <相对路径>`（环境变量由 cmd 展开；`--solution-dir` 相对配置文件所在目录，Agent 一般就在那里启动；解决方案不在该目录之下时才写绝对路径）。启动器 `uetovs-mcp.cmd` 每次打开解决方案时由扩展写到本机（内容没变不重写），记录当前 VSIX 里 `UEToVS.Mcp.exe` 的路径；这个路径失效（扩展升级后还没打开过 VS）时在 `%LOCALAPPDATA%\Microsoft\VisualStudio\*\Extensions` 下找。打开解决方案时，已有共享 `.mcp.json` 里旧格式（绝对路径）的 uetovs 条目会自动改成这种形式。MCP 侧：相对的 `--solution-dir` 按工作目录解析，解析出的目录不像解决方案（没有 `.vs\UEToVS`、`.uproject`、`.sln`）时，改为从工作目录往上找（`solutionDirMethod: argument-relative-discovered`）。不写 `servers`：VS 也会读 `<解决方案目录>\.mcp.json` 的 `servers`，而 `.vs\mcp.json` 已经注册了 uetovs，两处都写会让 VS 看到两份同名服务器；Cursor 读 `.cursor\mcp.json`、VS Code 读 `.vscode\mcp.json`，都不读根目录的 `.mcp.json`，写 `servers` 对它们没用。旧版本写进 `.mcp.json` 的 `servers.uetovs` 会被删掉；写到版本库根目录后，旧版本留在 `<解决方案目录>\.mcp.json` 的 uetovs 条目也会删掉（文件删空则删除文件）。
3. **命令写 Codex 的用户级配置**（v0.14.0）：**把 MCP 写进 Codex 配置**（命令 ID `0x0501`，动作 `uetovs.mcp.writeCodexConfig`，不要求打开解决方案）在 `%CODEX_HOME%\config.toml`（没设时 `%USERPROFILE%\.codex\config.toml`）里追加或更新 `[mcp_servers.uetovs]` 这一张表。
   - 写的内容：`command` 是启动器 `uetovs-mcp.cmd` 的**绝对路径**（Codex 不展开环境变量；文件是用户自己的，不进版本库），`args = []`，`env_vars = ["AGENT_PANEL_RUN"]`（Codex 不把自己的环境变量传给 MCP 进程，要点名；见 [VS-调试控制.md §7](VS-调试控制.md#7-停止和重启先问用户v0140)）。不写解决方案目录：服务从当前目录往上找，一条全局的就够所有项目用。
   - 按原文改（`McpConfig.Codex.cs`，读结构用 `TomlDocument.cs`）：没有这张表就追加在文件末尾；已有就只换 `command`，去掉旧写法的 `/c <启动器>` 和 `--solution-dir <目录>`，补上变量名，缺的键紧跟表头写。用户自己加的键、参数、注释、子表（`[mcp_servers.uetovs.env]`、Codex 记的工具授权）都留着，换行跟原文件。
   - **不写的情况**：不是合法 TOML、不是 UTF-8；uetovs 写成内联表、点号键或数组表；表里有 `url`（远程写法和 `env_vars` 放在一起，Codex 0.180 整个起不来）。文件不动，信息栏说明原因和怎么改。改完在内存里重新读一遍，除我们的三个键以外必须和原来一致才落盘：这个文件坏了 Codex 起不来。
4. **合并而不是覆盖**：写 JSON 时都只动 `uetovs` 这一项里的 `type`、`command`、开头的启动器参数（`/c <启动器>`）和 `--solution-dir` 的值。别的服务器、未知字段、用户自己加的 `args` / `env` 原样保留。文件不是合法 JSON 时不写，提示用户。写入用临时文件 + `File.Replace`，是原子的。
5. **选 stdio 而不是 HTTP**：VS、Claude Code、Codex、Cursor、VS Code 都支持 stdio。stdio 不占端口，没有鉴权和跨用户访问问题，生命周期由 Agent 管理，VS 不开着也能用（直接读磁盘索引）。

未验证的风险：没有版本库时 `.mcp.json` 写在解决方案目录，VS 也会读到它；如果某个 VS 版本把 `mcpServers` 也当作服务器列表，会和 `.vs\mcp.json` 重复出现一次 uetovs。按 VS 文档它只读 `servers`。

## 2. 架构

```
AI Agent（VS Copilot / Claude Code / Codex / Cursor / VS Code）
   │  stdio，MCP JSON-RPC
   ▼
UEToVS.Mcp.exe（每个 Agent 会话一个进程，.NET 8，ModelContextProtocol.Core 2.4.0）
   ├─ 首选：正在运行的 UEToVS.Engine
   │     通过 <解决方案目录>\.vs\UEToVS\engine.json 找到命名管道（pid 校验存活），
   │     StreamJsonRpc + MessagePack，与 VS 宿主同一套契约；握手时不传工程文件，Engine 不会因此重新建索引
   └─ 回退：磁盘上的持久化索引（只读 mmap）
         <解决方案目录>\.vs\UEToVS\Symbols\ 的段文件（ReadOnlyIndex：不校验知识库版本、不写任何文件），
         manifest.json 变化后自动重新打开；资产列表用 WorkspaceDiscovery + AssetLister 枚举 Content\
```

- **数据源选择**：`--source auto`（默认，先 Engine，失败回退索引）、`engine`（只用 Engine）、`index`（只用索引）。每个结果都带 `source` 字段：`engine` / `index` / `index-heuristic`（按名字推断的结果，见 §5）。
- **解决方案目录**：`--solution-dir`；不传则读环境变量 `UETOVS_SOLUTION_DIR`；还没有就从工作目录往上找 `.vs\UEToVS`、`.sln`、`.uproject`。所以 Claude Code / Codex / Cursor 在工程根目录启动时可以不带参数。
- **发现文件**：Engine 监听管道后写 `engine.json`（`pipe`、`pid`、`protocolVersion`、`engineVersion`、`solutionDir`、`startedUtc`），退出时只删除自己写的那份。MCP 进程连接失败后 3 秒内不重试，除非 `engine.json` 变了。
- **不接 `server/discover`**（v0.14.0，`McpServerFactory.RejectDiscover`）：SDK 2.4.0 默认也认 2026-07-28 版协议，Claude Code 2.1.358、Codex 0.180 都先用它探一次。那一版里问用户是「工具先返回需要输入，客户端带着答案再调一次」，服务端没法在到点时收起窗口，也分不清是弹不出来还是用户没点。所以对这个探测回「没有这个方法」（-32601），客户端随即改用 `initialize`，窗口走 `elicitation/create`，到点发 `notifications/cancelled` 收起。以后有客户端只会新协议时要重新看这里。
- **资源限制**：托管堆上限 512 MB；索引数据是内存映射，不进托管堆；源码行缓存 LRU 64 个文件。
- **日志**：每次调用记一行到 `<解决方案目录>\.vs\UEToVS\Logs\mcp-*.log`：`mcp.tool.<工具名>`（Info，含参数摘要、结果数、数据源、耗时），超过 1 s 记 `.slow`（Warn），参数错误 `.rejected`，异常 `.failed`，取消 `.cancelled`。stdout 只走协议，不打印任何日志。
- **打包**：VSIX 内 `Engine\Mcp\`（单独目录，避免 SDK 依赖的 System.IO.Pipelines / Microsoft.Extensions.* 版本覆盖 Engine 的）。`/p:SkipMcpPublish=true` 跳过。

## 3. 工具、资源和提示

所有工具都是只读的（`readOnlyHint: true`），参数严格校验（未知参数直接报错，告诉 Agent 正确的名字）。行列号从 1 开始。列表类结果统一分页：

```json
{ "source": "index", "indexReady": true, "count": 30, "offset": 0, "hasMore": true, "nextOffset": 30,
  "nonProjectHidden": 12, "note": "...", "items": [ ... ] }
```

默认值字段省略，减少 token。`limit` 默认 30，最大 200。

| 工具 | 用途 | 主要参数 |
|---|---|---|
| `search_symbols` | 按名字找类/函数/变量/宏等，支持 UE 说明符过滤 | `query`、`match`（fuzzy：前缀、CamelHumps 缩写；exact）、`kinds`、`ue`（UCLASS/UFUNCTION/UPROPERTY/…）、`container`、`scope`（project/all） |
| `search_files` | 按文件名找源码文件 | `query`、`extensions`、`scope` |
| `search_assets` | 找蓝图等 `.uasset` / `.umap` 资产 | `query`、`class`（Blueprint/WidgetBlueprint/Material/…，按命名前缀推断）、`scope` |
| `get_file_outline` | 文件大纲（类、成员、带 UE 宏标记） | `path`、`kinds` |
| `go_to_definition` | 跳到定义 | `symbol`，或 `path` + `line` + `column`；`kind` |
| `find_references` | 查引用/调用者，按文件分组并带行文本 | `symbol` 或位置、`include_declarations`、`scope` |
| `get_type_hierarchy` | 基类链 / 派生类 | `type_name`、`direction`（bases/derived/both）、`max_depth`、`max_nodes`、`scope` |
| `get_members` | 类型成员 | `type_name`、`include_inherited`、`kinds`、`ue` |
| `index_status` | 索引是否就绪、数据源、文件数、Engine 状态 | 无 |
| `get_reflection_info` | 一个 UCLASS/USTRUCT 的所有 UPROPERTY/UFUNCTION：说明符拆成 flags / key=value / meta，复制（Replicated、ReplicatedUsing）、RPC（Server/Client/NetMulticast、Reliable、WithValidation）、Config | `type_name`、`kind`（all/property/function）、`specifiers`、`replicated_only`、`include_inherited`、`limit`、`offset` |
| `get_module_info` | 文件属于哪个模块、模块类型（Runtime/Editor/Developer…）、所在插件、Build.cs 的 Public/Private 依赖；带 `header` 时回答“这个头文件在哪个模块、我的模块依赖了没有” | `path` 或 `module`，可选 `header` |
| `suggest_include` | 类型的 `#include` 写法（UE 风格，相对模块 Public/Classes）和要加进 Build.cs 的模块；带 `from` 时检查是否已依赖、该放 Public 还是 Private | `type`、`from` |
| `search_config` | 搜配置：ini 键值（项目和项目插件的 Config；`scope: all` 加引擎 Config）、UPROPERTY(config) 对应的 ini 文件/节/键、项目代码里的 CVar、GameplayTag | `query`、`kinds`（ini/config_property/cvar/tag）、`scope` |
| `find_blueprint_usages` | 蓝图用法（v0.7.3）：读引擎写的离线蓝图索引（`.vs/UEToVS/Blueprints/`，只含项目和项目插件的资产），列出继承某个类的蓝图，或用到某个函数 / 属性的蓝图和关卡；按名字匹配，结果是 .uasset 路径和对象路径。v0.9.3 起每次查询流式扫一遍索引文件（只解析含这个名字的行），不再整份读进内存，大工程也不超 512 MB 堆上限 | `class`（必填，也可写 `Class::Member`）、`member`、分页参数 |
| `find_delegate_bindings` | 一个函数被绑到哪些委托 / 输入 / 定时器（`AddDynamic`、`BindUObject`、`CreateUObject`、`BindUFunction`、`BindAction`、`SetTimer`…） | `function`（`UMyClass::OnClicked` 只保留指明该类的绑定）、`scope` |

错误返回 `isError: true` 和 `{"error": "<code>", "message": "..."}`，`code` 有 `invalid_argument`、`unknown_tool`、`file_not_found`、`no_index`、`engine_unavailable`、`out_of_memory`（MCP 进程的 512 MB 托管堆用完，`message` 写怎么缩小查询）；`debug_session` 停止 / 重启没有执行时是 `user_declined`（用户没同意）、`confirm_timeout`（到点没点）、`confirm_unavailable`（弹不出确认窗口），见 [VS-调试控制.md §7](VS-调试控制.md#7-停止和重启先问用户v0140)。

资源：`uetovs://index/status`（同 `index_status`）、`uetovs://guide`（给 Agent 的使用说明：什么时候用哪个工具，索引没就绪时怎么退回 grep / 文件搜索）。
提示：`explain_ue_class`（讲解一个 UE 类：层次、成员、反射标记）。原来的 `find_blueprint_usage` 已删除：没有蓝图引用数据，只能按名字猜。

### 3.1 Lua（v0.9.0 起不在 UEToVS 里）

Lua 全部归 IntelliJ IDEA 的 IntelliJ-EmmyLua 插件：查找用插件自己的 MCP 服务里的 `lua_code` 工具，调试用 `lua_debug_*`。旧工具名 `search_lua` / `search_lua_files` / `get_lua_outline` v0.9.0 停用（只回 `tool_removed`），v0.13.3 从工具列表删掉，再调就是 `unknown_tool`。UEToVS 不再建 Lua 索引，`find_references` / `get_reflection_info` 不再附同名 Lua 函数，`index_status` 不再有 `lua` 字段，设置窗口里的 Lua 脚本路径也删了（存着的旧值按退役设置删掉）。旧版写在 `<解决方案目录>\.vs\UEToVS\Lua\` 下的 `lua-index.json` 由 Engine 启动时删除（日志 `lua.legacyIndex.deleted`），只删这个目录，不碰用户的脚本。

## 4. 各客户端配置示例

假设扩展装在 `C:\Users\me\AppData\Local\Microsoft\VisualStudio\17.0_xxx\Extensions\abc\`，解决方案在 `D:\MyGame`。一般不用手写：VS 自动注册，其他客户端用命令生成的 `.mcp.json`。

**Visual Studio**（`D:\MyGame\.vs\mcp.json`，扩展自动维护）：

```json
{
  "servers": {
    "uetovs": {
      "type": "stdio",
      "command": "C:\\Users\\me\\...\\Extensions\\abc\\Engine\\Mcp\\UEToVS.Mcp.exe",
      "args": ["--solution-dir", "D:\\MyGame"]
    }
  }
}
```

然后在 Copilot Chat 切到 Agent 模式，工具列表里勾选 `uetovs` 的工具。

**Claude Code**（版本库根目录或 `D:\MyGame` 下的 `.mcp.json`，命令生成，只含 `mcpServers`，可以提交进版本库）：

```json
{
  "mcpServers": {
    "uetovs": {
      "type": "stdio",
      "command": "cmd",
      "args": ["/c", "%LOCALAPPDATA%\\UEToVS\\Mcp\\uetovs-mcp.cmd", "--solution-dir", "."]
    }
  }
}
```

版本库根目录是 `D:\MyGame` 的上一级时 `--solution-dir` 写 `MyGame`。旧版本写的绝对路径形式（`command` 直接是 exe）仍然能用，打开解决方案时会自动改写。

只给自己用时也可以命令行：`claude mcp add uetovs --scope project -- "C:\Users\me\...\Engine\Mcp\UEToVS.Mcp.exe" --solution-dir D:\MyGame`

**Codex**（`%USERPROFILE%\.codex\config.toml`，命令生成，所有项目共用一条）：

```toml
[mcp_servers.uetovs]
command = "C:\\Users\\me\\AppData\\Local\\UEToVS\\Mcp\\uetovs-mcp.cmd"
args = []
env_vars = ["AGENT_PANEL_RUN"]
```

**Cursor**（`D:\MyGame\.cursor\mcp.json`，键名 `mcpServers`，内容同上）。

**VS Code**（`D:\MyGame\.vscode\mcp.json`）：

```json
{
  "servers": {
    "uetovs": {
      "type": "stdio",
      "command": "C:\\Users\\me\\...\\Engine\\Mcp\\UEToVS.Mcp.exe",
      "args": ["--solution-dir", "${workspaceFolder}"]
    }
  }
}
```

命令行参数：`--solution-dir <目录>`、`--source auto|engine|index`、`--log-level Error|Warn|Info|Debug|Trace`、`--help`。

## 5. 比 grep 快多少

测试：`tests/UEToVS.Mcp.Tests/BenchmarkTests.cs`，默认跳过，设置 `UETOVS_BENCH_FILES=<Actor 数>` 运行，`UETOVS_BENCH_OUT=<文件>` 输出 Markdown。MCP 一列是 Agent 实际付出的代价：通过真实 `UEToVS.Mcp` 进程的 stdio JSON-RPC 往返。

合成工程：4,000 个 Actor（8,000 个源文件，7.0 MB）、2,000 个蓝图资产；4 核 Linux，ripgrep 14.1.0；每项 7 次取中位数，文件已在页缓存中（对 grep 最有利）。

| 问题 | Agent 惯用做法 | 耗时 | MCP 工具 | 耗时（stdio 往返） | 加速 |
|---|---|---:|---|---:|---:|
| 类定义在哪（精确名） | `rg -n 'class\s+\w+\s+AGenActor3007\b'` | 18.1 ms | `go_to_definition` | 0.7 ms | 25× |
| 模糊找类 | `rg -n 'class\s+\w+\s+\w*GenActor300\w*'` | 19.3 ms | `search_symbols` | 2.8 ms | 7× |
| UFUNCTION 声明 | `rg -n -B1 '\bDoWork3007\('` | 19.4 ms | `search_symbols` | 0.8 ms | 24× |
| 谁调用了某函数 | `rg -n -w DoWork1344` | 19.3 ms | `find_references` | 1.1 ms | 18× |
| 类的成员列表 | `cat GenActor3007.h` | 1.7 ms | `get_members` | 1.5 ms | 1× |
| 按文件名找文件 | `rg --files -g '*GenActor3007*'` | 7.9 ms | `search_files` | 2.3 ms | 4× |
| 找蓝图资产 | `rg --files -g '*BP_Gen1344*' Content` | 5.2 ms | `search_assets` | 3.1 ms | 2× |
| 子类有哪些 | `rg -n ':\s*public\s+AGenActor134\b'` | 20.2 ms | `get_type_hierarchy` | 1.5 ms | 13× |

MCP 进程首次启动 + initialize + 打开索引共约 0.5 s，每个 Agent 会话只付一次。建索引（VS 打开解决方案时后台进行）7.9 s。

怎么理解这些数字：

- **耗时随工程规模分开**：grep 是 O(源码总量)，上面 7 MB 已经 18–20 ms；真实 UE 工程算上引擎源码有几 GB，冷缓存下 rg 一次要几秒到几十秒，而索引查询基本不随规模变化（500 个 Actor 时 MCP 也是亚毫秒）。
- **更大的收益在准确度和 token**：grep 的结果是文本行，`DoWork` 会匹配到注释、字符串、同名函数，`: public X` 抓不到多行继承或间接派生，Agent 要多轮读文件确认。MCP 直接给出结构化结果（种类、UE 标记、所在类、定义位置、派生链），一次调用就能回答，省掉后续的读文件轮次。
- **grep 仍然适合**的场景：搜字符串字面量、注释、配置文件内容。这些内容不进索引，MCP 服务的说明（initialize 返回的 instructions）也是这么告诉 Agent 的。

## 6. 已知限制

- VS 没开（Engine 不在运行）时，定义、引用、类型层次、成员回退到磁盘索引里的按名字查找（`source: "index-heuristic"`）：同名重载/不同命名空间的同名类型可能多出结果；引用来自函数体内的标识符出现位置，不含基类子句。Engine 在运行时这些工具走 Engine 的导航 RPC（`source: "engine"`）。
- 资产类型是按命名前缀猜的（`BP_`、`WBP_`、`M_`、`T_`…），没有读 `.uasset` 头；不符合命名规范的资产只能按名字搜。
- 离线索引是磁盘上的最近一次持久化结果。Engine 正常关闭时会把内存里的增量（编辑过的文件）写成一个额外的段，最多花 5 秒（日志 `index.shutdown.flush` / `index.delta.persisted`）；超时、进程被杀或崩溃时，这部分增量要等下次打开后重新索引。
- `search_config` 的 CVar 只搜项目代码（最多读 600 个候选文件），不搜引擎源码（`scope: all` 也不含引擎 CVar）；ini 最多读 400 个文件。UPROPERTY(config) 的 ini 节按类自己的 `config=` 说明符推断，不沿基类继承。
- `find_delegate_bindings` 先用索引里函数名的出现位置找候选文件，再逐行匹配绑定写法；宏包装的绑定、经变量间接传入的函数指针、蓝图里的绑定都找不到。
- 只提供 stdio 传输，没有 HTTP；每个 Agent 会话一个进程。
- Linux 上无法验证：VS 是否实际读取并显示 `.vs\mcp.json` 里的条目、18.7 信任弹窗行为、VSIX 打包路径、Windows 命名管道连接（测试在 Linux 上用 Unix 域套接字跑通同一套代码）。
