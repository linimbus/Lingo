# LinGo Agent

独立于 `lingo-cli` 与 `lingo-mcp` 源码的 Windows 桌面 GUI Agent，界面使用 **WPF + WPF UI（Fluent）** 实现，支持 PerMonitorV2 DPI 自适应。

## 功能

- 多个 LLM 模型配置（OpenAI Compatible / 本地 9B 模型）与多 MCP 服务器管理；模型名称支持通过服务 `/models` 接口加载后下拉选择，不需要手动输入
- 上下文长度下拉选项：4K / 8K / 16K / 32K / 64K / 128K / 256K / 512K / 1M
- 多会话管理，每个会话独立选择 LLM 模型和 MCP 服务器
- 通过 `lingo-mcp` 的 `lingo_run_chain` 进行窗口/OCR/元素采集和鼠标键盘、窗口操作
- 文本与系统语音（Windows 内置 STT）交互
- 任务状态、上下文压缩、JSON/安全校验、动作后校验、重试与模型换策略、循环保护、人工接管
- SQLite 长期记忆：保存已验证动作链（名称、概要、JSON），可跨会话 / MCP 服务器共享并由模型通过 `decision="memory"` 直接调用 MCP 执行；按任务/界面关键词相关度排序注入
- 会话内动作链记忆确认：模型可通过 `decision="remember"` 提出新建/修改动作链记忆建议，系统会询问用户，确认后才写入 SQLite；界面提供“确认保存”“不保存”按钮，也可在输入框回复“确认”“取消”或输入修改要求
- 动作链记忆管理界面：支持搜索、查看、新增、修改、删除、JSON 校验与通过 MCP 测试执行
- 安全：API Key 与 MCP Token 使用 Windows DPAPI 加密存储；敏感动作（删除/提交/支付/关闭窗口等）执行前默认询问确认
- 可靠性：基于 token 估算的上下文预算与裁剪；MCP 客户端连接池与自动重连；动作请求超时后的幂等保护；语义化动作后校验（预期文本/弹窗/状态变化）；任务检查点与“恢复任务”
- 锁屏检测：结合 WTS 会话状态、输入桌面与前台进程判断安全桌面
- 数据生命周期：删除会话时清理截图目录；启动时按保留天数自动清理旧截图
- 会话日志、步骤截图与历史回放

## 运行

```powershell
# 开发构建
dotnet build agent\Lingo.Agent.csproj -c Debug

# 运行
agent\bin\Debug\net10.0-windows10.0.19041.0\lingo-agent.exe
```

首次运行会读取 `%APPDATA%\LingoControl\mcp.json` 自动导入本机 `lingo-mcp` 配置（如存在），也可以在「模型 / MCP / 语音设置」中手动配置。

数据目录：`%APPDATA%\LingoAgent`

- `agent.db`：SQLite 数据库（WAL、`busy_timeout`、外键与 schema migration），统一保存：
  - 模型配置 `llm_profiles`、MCP 配置 `mcp_servers`、通用配置 `app_config`（API Key / MCP Token 通过 Windows DPAPI 加密后存储）
  - 会话、消息与任务检查点 `sessions` / `session_messages`
  - 已验证动作链长期记忆 `action_chains`（首次创建时内置「读取当前环境信息」「等待界面稳定」「查看可见窗口列表」等只读示例）
- `artifacts\<sessionId>\`：任务步骤截图（数据库只保存路径）
- 设置 → 通用与语音 提供「备份数据库」「导出 JSON」「导入 JSON」：数据库备份保留本机 DPAPI 加密密钥；JSON 不含 API Key / Token，导入时自动保留本机同名配置密钥

## 交互方式

1. 在「模型 / MCP / 语音设置」中配置 LLM（Base URL、API Key 等），点击「加载模型列表」从 `/models` 获取模型并下拉选择，同时配置上下文长度；再配置 MCP 服务器（URL、认证方式、Token）。
2. 新建会话，在顶部选择该会话使用的 LLM 模型与 MCP 服务器。
3. 在输入框输入自然语言任务，或点击「语音输入」使用 Windows 系统语音识别。
4. 任务执行期间可查看思考、动作、观察、校验、错误和截图路径；需要人工接管时点击「继续执行」或输入补充说明后发送。
5. 点击「动作链记忆」打开 SQLite 长期记忆管理界面，可以查看、新增、修改、删除已验证动作链，或选择 MCP 服务器直接测试执行。
6. 任务崩溃或关闭后可点击顶部「恢复任务」从最近检查点继续；任务执行时底部显示进度条。
7. 点击「回放当前会话」查看历史消息与截图。

## 打包

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish-cli.ps1 -SkipCli -SkipMcp -SkipModels
# 或使用完整发布脚本，生成独立的 lingo-agent-<version>.zip
```
