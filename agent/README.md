# LinGo Agent

独立于 `lingo-mcp` 源码的 Windows 桌面 GUI Agent，界面使用**纯 WPF**（原生控件 + 自建浅色主题，不依赖第三方 UI 库）实现，支持 PerMonitorV2 DPI 自适应；发布包为单文件自包含 exe（`lingo-agent-<版本>.zip` 内只有 `lingo-agent.exe`），内置 .NET 10 运行时与全部依赖，无需目标机器预装 .NET 10 Runtime。

## 功能

- 多个 LLM 模型配置（OpenAI Compatible / 本地 9B 模型）与多 MCP 服务器管理；模型名称支持通过服务 `/models` 接口加载后下拉选择，不需要手动输入
- 上下文长度下拉选项：4K / 8K / 16K / 32K / 64K / 128K / 256K / 512K / 1M
- 多会话管理，每个会话独立选择 LLM 模型和 MCP 服务器
- 通过 `lingo-mcp` 的 `lingo_run_chain` 进行窗口/OCR/元素采集和鼠标键盘、窗口操作
- 文本与系统语音（Windows 内置 STT）交互：若 UWP 语音隐私策略未接受，自动回退到 Windows 桌面 SAPI 语音识别（System.Speech）
- 任务状态、上下文压缩、JSON/安全校验、动作后校验、重试与模型换策略、循环保护、人工接管
- 调试开关：会话上方提供「调试」开关（默认关闭）与「展开调试/折叠调试」按钮，默认折叠 OCR、元素识别、思考、动作与校验等非会话调试信息，打开开关或手动点击按钮后展开
- 上下文管理：会话上方显示「上下文 xx%」（按当前模型上下文窗口计算），点击弹出上下文管理窗口，确认后调用当前模型压缩较早会话为摘要并保留最近消息
- SQLite 长期记忆：保存已验证动作链（名称、概要、JSON），可跨会话 / MCP 服务器共享并由模型通过 `decision="memory"` 直接调用 MCP 执行；按任务/界面关键词相关度排序注入
- 会话内动作链记忆确认：模型可通过 `decision="remember"` 提出新建/修改动作链记忆建议，系统会询问用户，确认后才写入 SQLite；界面提供“确认保存”“不保存”按钮，也可在输入框回复“确认”“取消”或输入修改要求
- 任务轨迹学习：任务执行过程中会保存成功步骤轨迹与纠错要点，任务完成后不再自动弹窗提醒；用户可点击会话上方「创建动作链」按钮主动触发，系统剔除失败/重试分支并合并连续等待步骤，可在弹窗中修改名称、概要和 JSON 后保存为长期记忆
- 动作链记忆管理界面：支持搜索、查看、新增、修改、删除、JSON 校验与通过 MCP 测试执行
- 安全：API Key 与 MCP Token 使用 Windows DPAPI 加密存储；敏感动作（删除/提交/支付/关闭窗口等）执行前默认询问确认
- 可靠性：基于 token 估算的上下文预算与裁剪；MCP 客户端连接池与自动重连；动作请求超时后的幂等保护；语义化动作后校验（预期文本/弹窗/状态变化）；任务检查点与“恢复任务”
- 推理模型兼容：当模型只返回 `reasoning` / `reasoning_content` 且 `content` 为空（或被 `max_tokens` 截断）时，自动尝试 `reasoning_effort=none` 或扩大输出预算重试，并缓存该模型设置（已在 `qwen3.5:9b-mlx` 上验证）
- 锁屏检测：以 MCP `info` 返回的 `secureDesktop` 为准；仅当 MCP 位于本机回环/本机名时才叠加 WTS 会话状态、输入桌面与前台进程检测，避免本机锁屏状态误覆盖远程 MCP 已解锁的桌面
- 数据生命周期：删除会话时清理截图目录；启动时按保留天数自动清理旧截图
- 会话日志、步骤截图与历史回放
- 会话列表下方按钮整合为一排「新建会话 / 重命名 / 删除」，并提供「系统设置」按钮；「模型 / MCP / 语音设置」也放入程序右击菜单

## 运行

```powershell
# 开发构建
dotnet build agent\Lingo.Agent.csproj -c Debug

# 运行
agent\bin\Debug\net10.0-windows10.0.19041.0\lingo-agent.exe
```

首次运行会读取 `%APPDATA%\LingoControl\lingo.db`（`mcp_config` 表）或旧版 `%APPDATA%\LingoControl\mcp.json` 自动导入本机 `lingo-mcp` 配置（如存在），也可以在「模型 / MCP / 语音设置」中手动配置。

数据目录：`%APPDATA%\LingoAgent`

- `agent.db`：SQLite 数据库（WAL、`busy_timeout`、外键与 schema migration），统一保存：
  - 模型配置 `llm_profiles`、MCP 配置 `mcp_servers`、通用配置 `app_config`（API Key / MCP Token 通过 Windows DPAPI 加密后存储）
  - 会话、消息与任务检查点 `sessions` / `session_messages`
  - 已验证动作链长期记忆 `action_chains`（首次创建时内置「读取当前环境信息」「等待界面稳定」「查看可见窗口列表」等只读示例）
- `artifacts\<sessionId>\`：任务步骤截图（数据库只保存路径）
- 设置 → 通用与语音 提供「备份数据库」「导出 JSON」「导入 JSON」：数据库备份保留本机 DPAPI 加密密钥；JSON 不含 API Key / Token，导入时自动保留本机同名配置密钥
- 设置 → 通用与语音 提供「更新代理」（http / https / socks5，默认为空即直连，支持 `主机:端口` 或完整 URL 及 `用户名:密码@`）：保存后会同步到本机 MCP 配置，软件更新（检查 Release、下载程序包与模型包）将使用该代理；MCP 设置界面的「启动与更新」页也可独立配置

## 交互方式

1. 在「模型 / MCP / 语音设置」中配置 LLM（Base URL、API Key 等），点击「加载模型列表」从 `/models` 获取模型并下拉选择，同时配置上下文长度；再配置 MCP 服务器（URL、认证方式、Token）。
2. 新建会话，在顶部选择该会话使用的 LLM 模型与 MCP 服务器。
3. 在输入框输入自然语言任务（Enter 直接发送，Shift+Enter 换行），或点击「语音输入」使用 Windows 系统语音识别；Windows 语音隐私策略未接受时自动改用桌面语音识别引擎。
4. 任务执行期间可查看思考、动作、观察、校验、错误和截图路径；需要人工接管时点击「继续执行」或输入补充说明后发送。
5. 点击「动作链记忆」打开 SQLite 长期记忆管理界面，可以查看、新增、修改、删除已验证动作链，或选择 MCP 服务器直接测试执行。
6. 任务结束后如需复用本次操作，点击会话上方「创建动作链」，检查/编辑从成功轨迹整理出的动作链并保存到长期记忆；系统默认不再主动弹窗提醒。
7. 点击「上下文 xx%」查看上下文占用并确认压缩；打开「调试」开关或点击「展开调试」查看 OCR、元素识别、思考、动作和校验等调试信息。
8. 任务崩溃或关闭后可点击顶部「恢复任务」从最近检查点继续；任务执行时底部显示进度条。
9. 点击「回放当前会话」查看历史消息与截图；「系统设置」或右击程序菜单可打开模型/MCP/语音设置。

## 打包

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish.ps1 -SkipMcp -SkipModels
# 或使用完整发布脚本，生成独立的 lingo-agent-<version>.zip
```
