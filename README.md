# Lingo

Lingo 是面向 **LLM 驱动 GUI 自动操作** 的 Windows 本地视觉感知与自动化工具集。核心是常驻 MCP 服务 `lingo-mcp.exe`：通过单一 MCP 工具 `lingo_run_chain` 接收一条 JSON 动作链，一次调用即可连续执行界面观察、OCR、元素识别、窗口控制、鼠标键盘、剪贴板、文件操作与条件等待；可通过 `lingo_chain_save` / `lingo_chain_list` 维护本地动作链库（动作链 JSON 自带描述，存入 SQLite 并返回唯一 ID）；另提供 `lingo_record_list` / `lingo_record_get` 查询本机生成的桌面操作记录。

核心能力：

1. **统一 MCP 工具**：`lingo_run_chain` 的 `arguments` 就是动作链 JSON 根对象，所有配置与参数都在 JSON 中。
2. **OCR 文字识别**：基于 PP-OCRv5 / PP-OCRv6 多档位 ONNX 模型（默认 `small` = PP-OCRv6 small，可选 `mobile` = PP-OCRv5 mobile 快速档、`server` = PP-OCRv5 server 高精度档），通过 `Microsoft.ML.OnnxRuntime` 执行，返回全文、行/词文本、边界框和中心坐标。
3. **UI 元素识别**：基于 ONNX Runtime 与 OmniParser `icon_detect_v3`，检测图标、按钮等可交互元素，并融合 OCR 文字生成可读标签。OCR 与元素识别共用同一推理运行时、DirectML（GPU 优先、自动回退 CPU）后端与模型空闲回收缓存。
4. **视觉定位**：支持主屏、全部显示器虚拟桌面、区域、窗口（含 PrintWindow）实时画面的 OCR 与元素定位，以及本地图片分析；不提供独立截图动作或截图文件保存。
5. **GUI 动作链控制**：窗口、鼠标、键盘、剪贴板、等待条件与视觉识别可在同一条链中连续执行，支持随机延迟和逐步结果。
6. **操作记录**：在设置界面开始录制后，监控全局鼠标与键盘输入（点击、双击、右键、拖拽、滚轮、键入文本、组合键、光标坐标与所在窗口），并定时与按动作触发截屏；停止后在后台分析关键区域的 OCR 与元素，生成按时间轴排列的结构化操作记录。录制由本机设置界面触发，MCP 只提供 `lingo_record_list` / `lingo_record_get` 查询接口，不向外部 Agent 暴露录制控制。
7. **动作链管理**：设置界面「动作链管理」卡片可查看、编辑、删除已上传的动作链，支持编辑名称、描述与完整 JSON 内容；JSON 一键格式化，保存时自动校验并提示解析错误（含行/列位置）。`lingo_chain_save` 提供已存在的 `chainId` 参数时会覆盖原动作链（同 ID），被定时任务引用的动作链不可删除。
8. **定时任务**：在设置界面「定时任务」卡片为已上传的动作链（`lingo_chain_save` 存入动作链库）配置每天 / 每周某天 / 每月第几天与当天具体时间（精确到分钟）的自动执行计划，可启用/停用、立即执行；调度器在后台循环触发，错过的时间点只触发最近一次，不重复补跑。
9. **历史日志**：动作链执行成功/失败、动作链保存/覆盖/删除、定时任务触发与结果、操作记录开始/停止/分析完成/失败、服务启停等事件按时间戳写入数据库；设置界面「历史日志」卡片可按分类、级别、时间范围与关键字过滤查看，默认保留 1 个月，超期自动清理。
10. **本地运行**：完全在本地运行，不依赖网络或云端视觉 API；识别缓存、配置与操作记录统一保存在 SQLite 数据库 `lingo.db`，操作记录截屏保存在数据目录 `recordings\`。

> 同时提供独立开发的 Windows 桌面应用 **LinGo Agent**（纯 WPF）：通过 `lingo-mcp` 执行自然语言桌面任务，支持多 LLM / 多 MCP / 多会话、Windows 系统语音输入、SQLite 动作链长期记忆与安全确认。详见下文[「LinGo Agent（独立桌面 Agent）」](#lingo-agent独立桌面-agent)章节，独立发布包为 `lingo-agent-<版本>.zip`。

## 动作链 JSON

所有能力均通过动作链 JSON 执行：`analyze`、`ocr`、`find-text`、`elements`、`find-element`、`info` 等均作为 `action` 使用。

最小示例：

```json
{
  "compact": true,
  "steps": [
    { "action": "info" }
  ]
}
```

### 顶层配置

```json
{
  "dataDir": "D:\\LingoData",
  "dryRun": false,
  "compact": false,
  "stopOnError": true,
  "delayBetweenMs": { "min": 100, "max": 300 },
  "timeoutMs": 60000,
  "allowActions": ["ocr", "click"],
  "denyActions": ["close"],
  "blockDangerousKeys": true,
  "language": "zh-Hans-CN",
  "model": "D:\\LingoMCP\\Models\\icon_detect_v3.onnx",
  "cacheDir": "D:\\LingoCache",
  "noCache": false,
  "backend": "cpu",
  "inputSize": 960,
  "confidence": 0.25,
  "iou": 0.45,
  "maxDetections": 100,
  "steps": [
    { "action": "focus", "process": "Weixin", "timeout": 5000 },
    { "action": "click", "x": 920, "y": 1307, "delayBeforeMs": { "min": 100, "max": 300 } },
    { "action": "wait-for", "process": "Weixin", "title": "选择文件", "timeout": 5000 },
    { "action": "type", "text": "hello" },
    { "action": "key", "keys": "Enter" }
  ]
}
```

顶层字段：

| 字段 | 说明 |
| --- | --- |
| `dataDir` | 覆盖数据目录（SQLite 数据库 `lingo.db`：设置与缓存、`Models`） |
| `dryRun` | `true` 时只校验并返回各步骤计划，不执行画面采集/OCR/元素检测/输入/等待 |
| `compact` | 输出紧凑 JSON |
| `stopOnError` | 默认 `true`；`false` 时某步失败后继续执行后续步骤 |
| `delayBetweenMs` / `defaultDelayMs` | 步骤间默认延迟：毫秒整数或 `{"min":x,"max":y}` 随机范围 |
| `timeoutMs` | 整条动作链超时（1-3600000 毫秒） |
| `allowActions` / `denyActions` | 动作白名单/黑名单（字符串数组或逗号分隔字符串） |
| `blockDangerousKeys` | 禁止 Win 键、Alt+F4 等危险组合键 |
| `name` / `description` | 可选元数据字段（动作链名称与描述），运行时忽略；`lingo_chain_save` 用它作为动作链库的名称与描述 |
| `language` / `languageTag` | 所有 OCR 步骤的默认语言 |
| `model` | 所有元素检测步骤的默认模型路径 |
| `cacheDir` / `noCache` | 缓存 SQLite 数据库所在目录（该目录下 `lingo.db`） / 禁用元素与 OCR 缓存 |
| `backend` / `inputSize` / `confidence` / `iou` / `maxDetections` | 元素检测默认参数，步骤内字段可覆盖 |

步骤可选控制字段：`delayBeforeMs`、`delayAfterMs`（别名 `delayMs`）、`dryRun`、`expectProcess` / `expectTitle` / `expectClass` / `expectHwnd`（执行前校验前台窗口）。

输出 JSON 包含 `ok`、`action:"chain"`、`dryRun`、`stepCount`、`completed`、`failed`、`stoppedEarly`、`cancelled`、`timedOut`、`elapsedMs`、`steps[]`；每步包含 `index`、`action`、`ok`、`dryRun`、实际延迟、`elapsedMs` 与动作结果，失败时包含 `error`。MCP 工具结果的 `isError` 在 `ok=false` 或 JSON 用法错误时为 `true`；结果 body 中的 `exitCode` 语义：`0` 成功，`1` 执行/文件/模型/OCR 错误，`2` JSON 用法错误。

## 动作列表（精简接口）

模型/文档默认使用以下 12 个高层动作；旧动作名和旧字段仍由解析层兼容，但不再作为推荐接口。

| action | 字段 |
| --- | --- |
| `observe` | `mode`: `all`/`windows`/`env`（默认 `all`，OCR 与元素融合识别）；`query` 同时过滤文本与元素；`window`/`screen`/`region`/`image` |
| `click` | `x`、`y`、`button`、`count`、`modifiers`、`holdMs`（`count:2` 双击，`button:"right"` 右键） |
| `move` | `x`、`y`、`durationMs`（带 durationMs 为悬停） |
| `drag` | `from`/`to`、`button`、`modifiers`、`durationMs`、`holdMs` |
| `scroll` | `delta`、`horizontal`、可选 `x`/`y` |
| `type` | `text`、可选 `submit`（如 `Enter`） |
| `key` | `keys`、`repeat`、`holdMs` |
| `launch` | `target`（支持 `winword.exe` 等程序名，按 App Paths/PATH/Windows 目录解析）、`args`、`cwd`、`wait`、`focus`、`timeout` |
| `window` | `operation`: `focus`/`close`/`minimize`/`maximize`/`restore`/`move`/`resize`；`window`；`x`/`y`/`width`/`height` |
| `wait-for` | `window` 或 `text`/`element`、`gone`、`timeout`、`poll` |
| `clipboard` | `operation`: `get`/`setText`/`setFiles`/`clear`/`paste`；`text`/`files` |
| `wait` | `ms` |
| `file` | `operation`: `write`/`mkdir`/`rename`/`delete`；`path`、`to`、`content`、`mode`: `create`/`overwrite`/`append`、`encoding`、`parents`、`overwrite`、`recursive` |

顶层推荐字段：`steps`、`vision`、`window`、`delayMs`、`stopOnError`、`timeoutMs`。评分/缓存/后端等视觉配置统一放在 `vision`；窗口选择器统一为 `window: { process, title, class, hwnd }`。完整 Schema 见 `docs/gui-chain.schema.json`。

## 典型动作链示例

### OCR + 元素定位（一条链完成）

```json
{
  "language": "zh-Hans-CN",
  "model": "D:\\LingoMCP\\Models\\icon_detect_v3.onnx",
  "backend": "cpu",
  "inputSize": 960,
  "steps": [
    { "action": "ocr", "process": "Weixin", "noCache": true },
    { "action": "find-text", "process": "Weixin", "query": "发送", "matchMode": "contains", "maxResults": 5 },
    { "action": "find-element", "process": "Weixin", "label": "发送" },
    { "action": "click", "x": 920, "y": 1307, "delayBeforeMs": { "min": 100, "max": 300 } }
  ]
}
```

### 分析本地图片

```json
{
  "compact": true,
  "steps": [
    { "action": "ocr", "image": "C:\\temp\\screen.png", "language": "en-US" },
    { "action": "elements", "image": "C:\\temp\\screen.png", "fusion": true },
    { "action": "analyze", "image": "C:\\temp\\screen.png", "ocr": true, "elements": true }
  ]
}
```

### 干跑预演

```json
{
  "dryRun": true,
  "compact": true,
  "steps": [
    { "action": "ocr", "image": "C:\\temp\\screen.png" },
    { "action": "click", "x": 5, "y": 5 }
  ]
}
```

完整动作示例见本文各节，JSON Schema 见 `docs/gui-chain.schema.json`。

## 目录结构

```text
Lingo/
├─ src/
│  └─ Mcp/
│     ├─ Lingo.Mcp.csproj        # 单工程：MCP 服务 + 动作链运行时 + 本地视觉内核
│     ├─ Program.cs              # --headless / --tray / 设置界面入口
│     ├─ McpServerHost.cs        # Kestrel HTTP MCP JSON-RPC 服务与 Basic 认证
│     ├─ McpChainBridge.cs       # 动作链串行调度与共享视觉服务复用
│     ├─ McpSettings.cs          # SQLite 配置加载/保存与设置合并
│     ├─ McpUpdater.cs           # GitHub Release 自动更新与 SHA256 模型校验
│     ├─ SettingsWindow.xaml     # 纯 WPF 深色设置界面（无第三方 UI 库）
│     ├─ ActionChain/            # 统一 JSON 动作链执行器与公共运行时 API
│     ├─ Recording/              # 操作记录：全局输入钩子、截屏采集、关键区域分析、记录存储
│     ├─ App/                    # 设置、路径、日志与 SQLite 存储
│     └─ Core/                   # OCR、元素检测、实时画面采集、模型与数据结构
├─ docs/gui-chain.schema.json    # 动作链 JSON Schema（内嵌到 MCP 工具 inputSchema）
├─ docs/agent-ui/                # Agent 界面预览图
├─ agent/                        # 独立开发的 LinGo Agent（不引用 src 项目代码）
│  ├─ Lingo.Agent.csproj
│  ├─ MainWindow.xaml / SettingsWindow.xaml / ActionChainWindow.xaml / ReplayWindow.xaml
│  ├─ AgentEngine.cs / AgentDatabase.cs / AgentStores.cs / ActionChainMemory.cs
│  ├─ LlmClient.cs / McpClient.cs / ContextBuilder.cs / Security.cs
│  └─ README.md
├─ models/                       # 模型源文件（打包为独立模型 zip）
├─ scripts/publish.ps1           # 打包 MCP/Agent zip、模型 zip 与模型 SHA256 清单
├─ tests/run-chain-tests.ps1     # 通过 MCP 执行的动作链能力测试
├─ tests/run-mcp-tests.ps1       # MCP HTTP/JSON-RPC 契约与认证测试
├─ publish.cmd                   # 一键发布入口
└─ publish/                      # 发布输出（MCP/Agent/模型 zip、.sha256 与模型清单）
```

## 环境要求

- Windows 10/11 x64
- 发布包为**单文件自包含 exe**：`lingo-mcp-<版本>.zip` 内只有一个 `lingo-mcp.exe`，`lingo-agent-<版本>.zip` 内只有一个 `lingo-agent.exe`；.NET 10 Desktop / ASP.NET Core 运行时、全部依赖库与原生库（WPF、ONNX Runtime / DirectML、SQLite 等）都已打包进 exe，目标机器无需安装 .NET 10 Runtime（仅在从源码构建或测试时需要 .NET 10 SDK）。首次启动时 exe 会把内置原生库解压到 `%TEMP%\.net\` 下再运行
- OCR 使用 PP-OCRv5 / PP-OCRv6 ONNX 模型，不需要 Windows 语言包或网络；OCR 与元素识别模型统一由 `lingo-models-<版本>.zip` 提供（MCP/Agent zip 均不包含模型）
- 默认使用 DirectML（GPU）加速推理；DirectML 不可用或初始化失败时自动回退 CPU
- OCR 模型支持 `small`（PP-OCRv6 small，默认）、`mobile`（PP-OCRv5 mobile，快速）与 `server`（PP-OCRv5 server，高精度）三种档位，均支持中文与英文界面文字

## 模型文件

模型单独打包为 `lingo-models-<版本>.zip`。解压后目录结构为：

```text
Models/
├─ icon_detect_v3.onnx
├─ icon_detect_v3.json
├─ LICENSE-icon_detect_v3.txt
├─ README.md
└─ ocr/
   ├─ PP-OCRv6_det_small.onnx                 # small（默认）文本检测
   ├─ PP-OCRv6_rec_small.onnx                 # small（默认）文本识别
   ├─ ch_PP-OCRv5_det_mobile.onnx             # mobile 文本检测
   ├─ ch_PP-OCRv5_rec_mobile.onnx             # mobile 文本识别
   ├─ ch_PP-OCRv5_det_server.onnx             # server 高精度文本检测
   ├─ ch_PP-OCRv5_rec_server.onnx             # server 高精度文本识别
   ├─ ch_ppocr_mobile_v2.0_cls_infer.onnx     # 方向分类（三档共用）
   ├─ ppocrv5_dict.txt                        # v5 字符表回退文件
   ├─ ppocrv6_dict.txt                        # v6 字符表回退文件
   ├─ LICENSE-PaddleOCR.txt
   ├─ LICENSE-RapidOCR.txt
   └─ README.md
```

将模型 zip 解压到 `lingo-mcp.exe` 所在目录即可自动查找 `Models\icon_detect_v3.onnx` 与 `Models\ocr\*`。也可以通过以下方式指定：

- JSON `vision`（步骤内可覆盖）：`model` / `elementModel`、`ocrModelTier`、`ocrModelDirectory`、`backend`、`inferenceCacheIdleMinutes`
- 环境变量：`LINGO_ICON_MODEL`、`LINGO_OCR_MODEL_DIR`、`LINGO_OCR_TIER`
- 设置界面 / SQLite 数据库 `lingo.db` 的 `app_settings`：`elementModelPath`、`ocrModelDirectory`、`ocrModelTier`（旧版 `settings.json` 会在首次启动时导入数据库，之后不再写入）
- 放到应用数据目录：`%APPDATA%\LingoControl\Models\icon_detect_v3.onnx` 与 `%APPDATA%\LingoControl\Models\ocr\*`

## 部署步骤

以下以发布包 `1.7.2`、部署目录 `D:\LingoMCP` 为例：

1. 从 GitHub Release 下载 `lingo-mcp-<版本>.zip` 和 `lingo-models-<版本>.zip`。
2. 解压 MCP zip。MCP zip 内只有一个顶层目录 `lingo-mcp-<版本>\`，其中仅有单文件 `lingo-mcp.exe`，将它放到部署目录即可：

```powershell
New-Item -ItemType Directory -Force D:\LingoMCP | Out-Null
Expand-Archive .\lingo-mcp-1.7.2.zip -DestinationPath D:\LingoMCP -Force
Move-Item D:\LingoMCP\lingo-mcp-1.7.2\lingo-mcp.exe D:\LingoMCP -Force
Remove-Item D:\LingoMCP\lingo-mcp-1.7.2 -Recurse -Force
```

3. 将模型包解压到 `lingo-mcp.exe` 所在目录。模型包内自带 `Models\` 顶层目录，解压后应得到 `Models\icon_detect_v3.onnx` 与 `Models\ocr\` 下的 OCR 模型：

```powershell
Expand-Archive .\lingo-models-1.7.2.zip -DestinationPath D:\LingoMCP -Force
```

4. 启动 `D:\LingoMCP\lingo-mcp.exe` 打开设置界面，确认识别与模型配置并保存；也可以使用 `--headless` 以无界面常驻模式启动服务。
5. 在 MCP 客户端或 HTTP 请求中调用 `lingo_run_chain`，先执行 `{"compact":true,"steps":[{"action":"info"}]}` 验证环境与模型状态；再按需执行 `analyze`、`observe` 等动作。

## 设置与缓存

设置统一保存在数据目录的 SQLite 数据库 `lingo.db` 的 `app_settings` 表（`%APPDATA%\LingoControl\lingo.db`），设置界面会自动维护 OCR/元素模型、推理后端与缓存开关；旧版 `settings.json` 会在首次读取时自动导入数据库（原文件保留但不再写入）。支持以下字段：

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `elementModelPath` | `""` | 元素识别模型路径；空则自动搜索 `Models` 目录 |
| `ocrModelTier` | `"small"` | PP-OCR 模型档位：`small`（PP-OCRv6 small，默认）/ `mobile`（PP-OCRv5 mobile，快速）/ `server`（PP-OCRv5 server，高精度） |
| `ocrModelDirectory` | `""` | PP-OCR 模型目录；空则搜索 `Models\ocr`，需包含所选档位 det/rec 与共用 cls 模型 |
| `inferenceCacheIdleMinutes` | `60` | 推理模型会话空闲回收时间（分钟）：最后一次推理调用后计时，`0` 表示不清理缓存 |
| `useDirectML` | `true` | 是否优先使用 DirectML（GPU 优先，失败自动回退 CPU） |
| `elementDetectionBackend` | `"auto"` | `auto` / `cpu` / `directml` |
| `elementConfidenceThreshold` | `0.25` | 元素置信度阈值 |
| `elementNmsIouThreshold` | `0.45` | NMS IoU 阈值 |
| `elementMaxDetections` | `100` | 最大检测数量 |
| `elementInputSize` | `640` | 元素检测输入尺寸 |
| `elementCacheEnabled` | `true` | 元素磁盘缓存开关 |
| `elementCacheDirectory` | `""` | 元素与 OCR 共用缓存目录；空则使用数据目录的 `lingo.db`，自定义目录时缓存写入该目录下的 `lingo.db` |
| `elementCacheMaxFiles` | `1000` | 元素缓存最大记录数（1–1000000） |
| `ocrCacheEnabled` | `true` | OCR 磁盘缓存开关 |
| `ocrCacheMaxFiles` | `1000` | OCR 缓存最大记录数（1–1000000） |
| `ocrDefaultLanguage` | `""` | 默认 OCR 语言；空或 `auto` 自动识别（PP-OCRv5/v6 支持中文与英文） |

缓存说明：

- 元素缓存与 OCR 缓存保存在 SQLite 数据库的 `element_cache` / `ocr_cache` 表（字段 `cache_key`、`created_utc`、`payload`），两者独立清理、互不干扰；默认使用数据目录的 `lingo.db`，配置了 `elementCacheDirectory` / `cacheDir` 时使用该目录下的 `lingo.db`。
- 元素缓存键包含图片像素内容 SHA-256、区域/整图尺寸、模型路径/修改时间/大小、sidecar、后端与检测参数；OCR 缓存键包含区域像素 SHA-256、区域/整图尺寸、语言标签、精度档位、模型文件指纹与推理后端；`payload` 列保存对应识别结果的 JSON。
- 不保存图片；超出记录数上限时按最近写入时间清理旧记录。旧版 `element-cache` 目录中的 JSON 缓存文件不再读写，可自行删除。
- 元素识别与 OCR 共用的 ONNX Runtime 模型会话缓存（DirectML/CPU）在最后一次推理调用后空闲超过 `inferenceCacheIdleMinutes`（默认 60 分钟）自动释放；设为 `0` 可保持模型常驻不清理。
- OCR 推理加速（不改变模型精度）：检测/识别使用固定形状 DirectML 会话（形状桶 + 固定 batch/宽度，避免动态 shape 重编译），并按分辨率形状缓存会话；检测模型与常用识别宽度在首次请求时并行编译；MCP 启动后在后台预热常用分辨率/宽度模型；大图使用等尺寸重叠分块；检测与识别缩放直接从 BGRA 像素双线性采样到归一化张量，避免逐行创建 Bitmap/Graphics 的中间开销。
- 环境变量 `LINGO_ELEMENT_CACHE_DIR` 可覆盖缓存目录，`LINGO_ICON_MODEL` 可覆盖元素模型路径，`LINGO_OCR_MODEL_DIR` / `LINGO_OCR_TIER` 可覆盖 OCR 模型目录/精度档位；JSON 的 `cacheDir` / `model` / `ocrModelTier` / `noCache` 仅作用于本次动作链。

## 从源码构建与测试

```powershell
dotnet build src\Mcp\Lingo.Mcp.csproj -c Release
powershell -NoProfile -ExecutionPolicy Bypass -File tests\run-mcp-tests.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File tests\run-chain-tests.ps1
```

测试覆盖 MCP HTTP/JSON-RPC 契约与认证、SQLite 配置与缓存、动作链库上传/查询（`lingo_chain_save` 返回唯一 ID、`lingo_chain_list` 列出 ID 与描述、元数据字段可执行）、操作记录查询工具契约（仅 list/get，录制/停止工具已移除并返回未知工具错误、HTTP 下载路由已移除）、动作链 dry-run、OCR、元素识别、实时画面分析与本地图片视觉动作，以及 `tests/fixtures/screenshots/` 视觉用例与期望结果对比，说明见 `tests/README.md`。

## 打包发布

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish.ps1
```

默认生成：

- `publish\lingo-mcp-<版本>.zip` 与 `.sha256`
- `publish\lingo-agent-<版本>.zip` 与 `.sha256`
- `publish\lingo-models-<版本>.zip` 与 `.sha256`
- `publish\lingo-models-<版本>.sha256.json`（模型逐文件 SHA256 清单，用于自动更新比对）

MCP zip 内仅含单文件 `lingo-mcp.exe`（已内置 .NET 10 运行时、WPF / ASP.NET Core、全部第三方依赖与 ONNX Runtime / DirectML 原生库，托盘与窗口图标也已内嵌在 exe 中），不包含模型文件；Agent zip 内仅含单文件 `lingo-agent.exe`（同样内置运行时与全部依赖），源码位于独立目录 `agent\`；模型包根目录为 `Models\`。两个 zip 解压即用，不依赖目标机器安装的 .NET 10 Runtime。可使用 `-SkipMcp`、`-SkipAgent`、`-SkipModels` 跳过对应产物；`-FrameworkDependent` 可改为框架依赖发布（此时需要目标机器安装 .NET 10 Desktop / ASP.NET Core 运行时）；`-MultiFile` 可改回 exe 与运行时 DLL 平铺的多文件发布方式。

## 推荐 LLM Agent 工作流

1. 不确定环境时先运行包含 `{ "action": "info" }` 的动作链，检查 `ocrLanguages`、`ocrModelAvailable`、`ocrModelTier`、`modelAvailable` 与 `screens[]`。
2. 需要感知界面时，在动作链中使用 `observe`、`ocr`、`find-text`、`elements`、`find-element` 或 `analyze`；本地图片使用 `image` 字段，实时画面使用 `screen`/`region`/窗口选择器。
3. 解析步骤结果：OCR 定位用 `lines[].centerX/centerY` 或 `words[].centerX/centerY`；元素定位用 `elements[].centerX/centerY` 或 `elements[].screenCenterX/screenCenterY`；`find-text` / `find-element` 返回的 `screenCenterX/screenCenterY` 可直接用于后续 `click`。
4. 将识别、决策与操作合并为一条动作链一次执行；可先用顶层 `dryRun: true` 预演，再正常执行。
5. 如果 `elements` 返回 `backend=cpu` 且 `requestedBackend=directml`、`backendFallback=true`，说明 DirectML 初始化失败并已回退 CPU；可在 JSON 中设置 `"backend": "cpu"` 消除重试。

## 常见问题

- **模型缺失**：MCP/Agent zip 均不包含模型。将 `lingo-models-<版本>.zip` 解压到程序目录（会得到 `Models\icon_detect_v3.onnx` 与 `Models\ocr\`），或在 JSON `vision` 中使用 `model` / `ocrModelDirectory`、环境变量 `LINGO_ICON_MODEL` / `LINGO_OCR_MODEL_DIR`、`lingo.db` 中 `app_settings` 的 `elementModelPath` / `ocrModelDirectory` 指定。`info` 动作会返回 `modelAvailable`、`ocrModelAvailable`、`ocrModelDirectory` 与 `ocrModelError` 便于诊断。
- **OCR 语言/档位**：PP-OCRv5/v6 模型支持中文与英文标签（`zh-Hans-CN`、`zh-CN`、`en-US`、`en-GB`），通过 `info` 查看 `ocrLanguages[]`、`ocrModelTier` 与 `ocrModelVersion`。默认 `ocrModelTier: "small"`（PP-OCRv6 small），可在 JSON `vision.ocrModelTier`、`lingo.db` 设置或 MCP 设置界面切换 `small` / `mobile` / `server`。
- **元素识别较慢/内存高**：降低 `inputSize`（如 640）或使用 `region`；高分辨率桌面推荐 960 与 DirectML。重复识别会命中缓存（`cacheHit: true`）；可用 `cacheDir` 指定缓存目录或 `noCache: true` 临时关闭。
- **画面采集失败/黑屏或无法点击输入**：请在已解锁的交互式桌面会话中运行；锁屏/安全桌面（`LockApp` / `LogonUI`）下 Windows 会阻止模拟鼠标键盘，`info` 动作会返回 `secureDesktop: true` 与 `foregroundWindow` 便于诊断，`focus`/`click`/`type` 等动作会返回明确错误。多显示器可通过 `info` 查看 `screens[]` 后在动作中使用 `screen`。使用 `launch` 打开界面时建议同时指定 `waitProcess`/`waitTitle`，动作会自动聚焦等待到的窗口（可用 `focus: false` 关闭）。
- **图片格式**：支持 PNG/JPEG/BMP/GIF/TIFF；最大 200,000,000 像素；输出 UTF-8 JSON。
- **模型许可**：`icon_detect_v3` 来自 Microsoft OmniParser v2，MIT License；PP-OCRv5 / PP-OCRv6 模型来自 PaddleOCR / RapidOCR Model Zoo，Apache License 2.0；许可文本随模型包提供。

## MCP 服务（lingo-mcp）

`lingo-mcp.exe` 是 Windows 常驻 MCP 服务，内置统一 JSON 动作链执行器与本地视觉内核，工具输入输出遵循 `docs/gui-chain.schema.json`。

MCP 功能：

- 深色设置界面（左侧 7 个功能图标导航：MCP 服务、视觉识别与数据、操作记录、定时任务、动作链管理、历史日志、启动与更新；右侧显示对应独立设置页，底部固定服务状态与启动/停止/保存/退出操作栏），使用纯 WPF 原生控件与自绘深色主题（不依赖任何第三方 UI 库）并支持 PerMonitorV2 DPI 自适应：绑定 IP、端口、Basic 认证用户名/Token、数据目录、OCR 档位（`small` / `mobile` / `server`）/模型目录、元素模型文件、推理后端（默认 DirectML GPU 优先并自动回退 CPU）、推理缓存空闲回收时间、OCR/元素识别缓存开关、开机自启、自动更新、更新代理（http / https / socks5，默认为空即直连）；关闭窗口后最小化到托盘继续运行
- 绑定地址可选 `127.0.0.1`（本地 IPv4）、`::1`（本地 IPv6）、`0.0.0.0` / `::`（所有网卡），以及自动枚举的系统当前 IPv4/IPv6 地址
- Basic 认证：默认开启，用户名默认 `lingo`，Token 可一键随机生成/复制；同时兼容 `Authorization: Bearer <token>`
- 托盘常驻运行（纯 WPF 实现：Shell_NotifyIcon + WPF 弹出菜单，不依赖 WinForms），关闭设置窗口后服务继续在后台运行
- 操作记录：设置界面「操作记录」卡片在本机一键开始录制 / 停止并分析；MCP 只提供 `lingo_record_list`、`lingo_record_get` 两个查询工具
- 动作链库：MCP 提供 `lingo_chain_save`（动作链 JSON 含 `name`/`description` 元数据，存入 SQLite 并返回唯一 `chainId`）与 `lingo_chain_list`（查询已存动作链的 ID、名称与描述）
- OCR 与元素识别缓存默认开启并存储在 SQLite 数据库 `lingo.db` 中，可配置数据目录
- 从 GitHub Release 自动更新软件版本，并按逐文件 SHA256 比对模型文件，一致时跳过更新
- 独立发布包 `lingo-mcp-<版本>.zip`，不包含模型文件

### 运行方式

```powershell
# 打开设置界面（默认启动服务）
lingo-mcp.exe

# 开机自启使用：启动后最小化到托盘
lingo-mcp.exe --tray

# 无界面常驻模式（用于服务化、测试或脚本）
lingo-mcp.exe --headless --config C:\path\to\mcp.json --data-dir D:\LingoData
```

- 配置文件：默认 SQLite 数据库 `%APPDATA%\LingoControl\lingo.db`（`mcp_config` 表）；`--config` 可指定旧版 `mcp.json` 路径（对应的数据库为该目录下的 `lingo.db`）或直接指定 `.db` 数据库文件；旧版 `mcp.json` 会在首次加载时导入数据库，之后不再写入。环境变量 `LINGO_MCP_CONFIG` 语义相同。
- `--headless` 不显示设置界面，直接按配置启动 HTTP 服务；日志写入数据目录 `logs\mcp-YYYYMMDD.log`。
- 设置界面关闭按钮默认最小化到托盘；托盘菜单提供「打开设置」「启动服务/停止服务」「退出」。
- 主程序图标为透明背景的灰白色电脑显示器，不显示绿色箭头；只有托盘图标在检测到可用更新时才会叠加右下角绿色向上箭头，平时与主程序图标保持一致。
- 程序作为托盘常驻应用运行，不占用任务栏按钮；设置窗口通过托盘图标打开。

### 设置项与配置文件

`mcp_config` 表（`id=1` 的 JSON 记录，设置界面会自动维护；Token 为空时首次加载自动随机生成）：

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `bindAddress` | `"127.0.0.1"` | 绑定 IP，支持 IPv4/IPv6、`0.0.0.0`、`::`、`localhost` |
| `port` | `8765` | 监听端口，1–65535 |
| `authEnabled` | `true` | 是否启用 Basic/Token 认证 |
| `authUsername` | `"lingo"` | Basic 认证用户名 |
| `authToken` | 自动生成 | Basic 密码 / Bearer Token，可在界面随机生成或复制 |
| `dataDirectory` | `""` | 数据目录；空表示 `%APPDATA%\LingoControl` |
| `ocrCacheEnabled` | `true` | 是否开启 OCR 磁盘缓存 |
| `elementCacheEnabled` | `true` | 是否开启元素识别磁盘缓存 |
| `ocrModelTier` | `"small"` | PP-OCR 模型档位：`small`（PP-OCRv6 small，默认）/ `mobile`（PP-OCRv5 mobile）/ `server`（PP-OCRv5 server） |
| `ocrModelDirectory` | `""` | OCR 模型目录；空则自动搜索 `Models\ocr` |
| `elementModelPath` | `""` | 元素识别 ONNX 模型路径；空则自动搜索 `Models\icon_detect_v3.onnx` |
| `inferenceBackend` | `"auto"` | 共用推理后端：`auto`（DirectML GPU 优先，自动回退 CPU）/ `directml` / `cpu` |
| `inferenceCacheIdleMinutes` | `60` | 推理模型会话空闲回收分钟数；`0` 表示不清理模型缓存 |
| `autoStart` | `false` | 是否写入当前用户开机自启 |
| `autoUpdate` | `true` | 是否启动后台自动检查并安装更新 |
| `startServerOnLaunch` | `true` | 打开程序时是否自动启动 MCP 服务 |
| `minimizeToTray` | `true` | 关闭设置窗口时保留托盘运行 |

数据目录中会维护（配置与缓存统一存放在 SQLite 数据库，不再生成 JSON 配置文件）：

- `lingo.db`：SQLite 数据库（WAL、`busy_timeout`），包含 `app_settings`（识别与缓存设置）、`element_cache` 与 `ocr_cache`（元素/OCR 识别缓存）、`action_chains`（动作链库：ID、名称、描述、链 JSON）、`scheduled_tasks`（定时任务：计划类型、星期/日期、时间、关联动作链、上次结果与下次运行时间）、`app_logs`（历史日志：时间戳、级别、分类、内容，默认保留 1 个月）、默认路径下的 `mcp_config`（MCP 服务配置），以及操作记录表 `recording_sessions`（会话状态、计数、摘要与完整记录 JSON）、`recording_events`（原始输入事件）、`recording_frames`（截屏帧元数据）
- `recordings\`：操作记录数据，按会话 id 分目录保存 `frames\`（截屏 JPEG），完整记录写入 `recordings\<id>\record.json`
- 自定义缓存目录（`elementCacheDirectory` / `cacheDir`）下也会创建对应的 `lingo.db`
- `logs\`：服务与更新日志（文本日志，非 JSON）
- `Models\`：可选模型目录（程序目录与数据目录的 `Models\icon_detect_v3.onnx` 与 `Models\ocr\` 都会被查找）
- 旧版 `settings.json` 与 `mcp.json` 会在升级后首次加载时一次性导入 `lingo.db`（`app_settings` / `mcp_config`），旧文件保留但不再更新；旧版 `element-cache\` 下的 JSON 缓存不迁移、不再读写，可自行删除

### 认证与绑定安全

启用认证后，除 `GET /health` 外的 `/mcp` 请求都需要携带凭证：

```text
Authorization: Basic base64(<authUsername>:<authToken>)
```

例如用户名 `lingo`、Token `abc123` 时：

```text
Authorization: Basic bGluZ286YWJjMTIz
```

也支持：

```text
Authorization: Bearer <authToken>
```

认证失败返回 HTTP `401` 与 `WWW-Authenticate: Basic realm="lingo-mcp"`。默认只绑定 `127.0.0.1` 并开启认证；如果设置为 `0.0.0.0` 或 `::`，请确保 Token 足够随机并配合防火墙/可信网络使用。

### HTTP 接口（MCP 接口文档）

服务默认监听：

```text
POST http://127.0.0.1:8765/mcp
GET  http://127.0.0.1:8765/health
```

- 传输方式：Streamable HTTP，JSON-RPC 2.0，请求与响应均为 `application/json`
- 支持 MCP 方法：`initialize`、`notifications/initialized`、`ping`、`tools/list`、`tools/call`
- 提供 5 个工具：`lingo_run_chain`、`lingo_chain_save`、`lingo_chain_list`、`lingo_record_list`、`lingo_record_get`
- `lingo_run_chain` 的 `arguments` **就是动作链 JSON 根对象本身**（不是包装对象），必须包含 `steps`，根字段与 `docs/gui-chain.schema.json` 完全一致
- 工具返回内容：
  - `content[0].text`：JSON 字符串形式的结果（`lingo_run_chain` 为动作链结果，操作记录工具为对应记录 JSON）
  - `structuredContent`：同一份结果解析后的 JSON 对象
  - `isError`：`lingo_run_chain` 在动作链结果 `ok=false` 或 JSON 用法错误时为 `true`；操作记录工具在失败（如 `not_found`、`not_ready`、`invalid_arguments`）时为 `true`，失败 JSON 含 `ok:false`、`error`（错误码）与 `message`

#### 1. 初始化

请求：

```json
{
  "jsonrpc": "2.0",
  "id": 1,
  "method": "initialize",
  "params": {
    "protocolVersion": "2025-03-26",
    "capabilities": {},
    "clientInfo": { "name": "my-client", "version": "1.0.0" }
  }
}
```

响应：

```json
{
  "jsonrpc": "2.0",
  "id": 1,
  "result": {
    "protocolVersion": "2025-03-26",
    "capabilities": { "tools": { "listChanged": false } },
    "serverInfo": { "name": "lingo-mcp", "version": "1.7.2" },
    "instructions": "lingo-mcp runs Windows local visual GUI automation action chains. Call lingo_run_chain with a Lingo JSON action chain object (steps is required). ..."
  }
}
```

初始化后客户端可以发送通知（无 `id`，服务返回 HTTP `202` 且无响应体）：

```json
{ "jsonrpc": "2.0", "method": "notifications/initialized" }
```

#### 2. 工具列表

请求：

```json
{ "jsonrpc": "2.0", "id": 2, "method": "tools/list" }
```

响应中的 `result.tools` 包含 `lingo_run_chain`（其 `inputSchema` 即 `docs/gui-chain.schema.json` 的内容）、动作链库工具 `lingo_chain_save` / `lingo_chain_list` 与操作记录查询工具 `lingo_record_list` / `lingo_record_get`（各自的 `inputSchema` 描述其参数）。

#### 3. 调用动作链

请求（示例：查询环境信息）：

```json
{
  "jsonrpc": "2.0",
  "id": 3,
  "method": "tools/call",
  "params": {
    "name": "lingo_run_chain",
    "arguments": {
      "compact": true,
      "steps": [
        { "action": "info" }
      ]
    }
  }
}
```

响应：

```json
{
  "jsonrpc": "2.0",
  "id": 3,
  "result": {
    "content": [
      {
        "type": "text",
        "text": "{\"ok\":true,\"action\":\"chain\",\"steps\":[...]}"
      }
    ],
    "structuredContent": {
      "ok": true,
      "action": "chain",
      "steps": []
    },
    "isError": false
  }
}
```

再例如在动作链里先干跑校验视觉识别：

```json
{
  "jsonrpc": "2.0",
  "id": 4,
  "method": "tools/call",
  "params": {
    "name": "lingo_run_chain",
    "arguments": {
      "compact": true,
      "steps": [
        { "action": "analyze", "ocr": true, "elements": true, "dryRun": true }
      ]
    }
  }
}
```

调用错误约定：

- JSON 解析失败：JSON-RPC `-32700`
- 请求结构或参数错误 / 未知工具：`-32600` / `-32602`
- 未知方法：`-32601`
- 动作链执行失败或 JSON 用法错误：仍返回工具结果，`isError: true`，`content[0].text` 中为失败语义的 JSON（用法错误含 `exitCode: 2` 与 `usageError: true`）

#### 4. 操作记录（本地录制 + MCP 查询）

操作记录的**录制与停止由本机设置界面触发**（`lingo-mcp.exe` 的「操作记录」卡片：开始记录 / 停止并分析），不通过 MCP 暴露给外部 Agent；MCP 客户端只能通过以下两个查询工具读取已生成的记录，协议与 `lingo_run_chain` 相同的 JSON-RPC `tools/call`：

| 工具 | 参数 | 返回 |
| --- | --- | --- |
| `lingo_record_list` | `limit`(默认 20，1–100)、`offset`(默认 0) | `{ ok, total, limit, offset, records[] }`，每条含 `id`、`title`、`status`、`startedAt`、`stoppedAt`、`durationMs`、`eventCount`、`actionCount`、`frameCount`、`stopReason`、`hasRecord`、`summary` |
| `lingo_record_get` | `id`（省略取最近一条已完成记录）、`includeEvents`(默认 `false`) | `{ ok, id, title, status, startedAt, stoppedAt, durationMs, record, error?, events? }`；记录不存在 `not_found`，未完成 `not_ready`，分析失败 `analysis_failed` |

调用 `lingo_record_start` / `lingo_record_stop` / `lingo_record_status` / `lingo_record_download` 等已删除的工具会返回 JSON-RPC `-32602 Unknown tool` 错误。

录制与分析流程（本机自动完成，无需外部干预）：

- 状态流转：`recording` → `analyzing` → `completed`（全部分析成功）/ `completed_with_errors`（部分关键区域或模型不可用，错误记入 `analysis.errors`、`analysis.ocrError`、`analysis.elementsError`）/ `failed` / `cancelled`
- 录制期间：全局低级鼠标/键盘钩子采集事件（只入队，不阻塞输入），后台线程按周期定时截屏并在鼠标抬起/滚轮/按键时立即补充截屏，每 100 条或 1 秒批量写入 SQLite；默认过滤自动化注入的输入
- 停止后分析：把原始事件推导为时间轴动作（`click` 含双击合并、`drag`、`scroll`、`type` 连续键入合并、`key` 组合键），对每个动作涉及的关键点裁剪 ROI（鼠标动作 360×220、键盘动作 440×240 像素，按帧去重，上限 200 个区域），分别执行 `OcrService` 识别与 `ElementDetectionService` 元素检测（分析时禁用持久缓存），并将结果与动作关联；模型缺失时降级为仅执行可用分析并记入错误
- 结构化记录（`record`）顶层字段：`id`、`title`、`status`、`startedAt`、`stoppedAt`、`durationMs`、`stopReason`、`coordinateSpace`（`screen-pixels`）、`virtualScreen`、`screens`、`capture`、`summary`、`analysis`、`frames[]`、`keyRegions[]`、`timeline[]`
  - `timeline[]`：`seq`、`action`（`click`/`drag`/`scroll`/`type`/`key`）、`at`、`tMs`、`durationMs`、`x`/`y`，以及 `button`/`count`、`toX`/`toY`/`distance`、`delta`/`notches`/`horizontal`、`text`/`length`、`key`/`modifiers`；并关联 `window`、`frameId`、`screenshot`、`keyRegionId`、`target`（`kind` 为 `element` 或 `ocr`，含 `label`/`text`、`type`、`className`、`confidence`、矩形、`centerX`/`centerY`、`distance`）
  - `keyRegions[]`：`id`、`frameId`、`screenshot`、`timeMs`、`roi`（屏幕坐标）、`ocr{ text, language, engine, lineCount, lines[] }`、`elements[]`、`elementCount`、`error`
  - `summary`：`eventCount`、`actionCount`、`actionCounts`、`clickCount`、`doubleClickCount`、`rightClickCount`、`dragCount`、`scrollCount`、`typeCount`、`keyCount`、`typedText`（拼接的键入文本）、`keys[]`、`windows[]` 与分析摘要
  - 原始输入事件 `events[]` 仅在 `includeEvents=true` 时随 `lingo_record_get` 返回

#### 5. 动作链库（上传与查询）

动作链 JSON 根对象支持可选元数据字段 `name`（名称）与 `description`（描述），运行时忽略，不影响动作链执行。`lingo_chain_save` 的 `arguments` 就是动作链 JSON 根对象本身（与 `lingo_run_chain` 相同，必须包含 `steps`），上传后完整 JSON（含元数据）存入数据目录 SQLite 数据库 `lingo.db` 的 `action_chains` 表，并返回数据库中的唯一 ID。

| 工具 | 参数 | 返回 |
| --- | --- | --- |
| `lingo_chain_save` | 动作链 JSON 根对象（必含 `steps`，1–1000 步；可选 `name`(≤200 字符)、`description`(≤2000 字符)、`chainId`) | `{ ok, chainId, name, description, stepCount, createdAt, updatedAt, overwritten? }`；`chainId` 形如 `chain_yyyyMMdd_HHmmss_xxxxxx`；提供已存在的 `chainId` 时覆盖原动作链（返回同一 ID 且 `overwritten: true`），`chainId` 不存在返回 `error: "not_found"`；缺少/空 `steps`、字段超长时 `isError=true`，`error: "invalid_arguments"` |
| `lingo_chain_list` | `limit`(默认 20，1–100)、`offset`(默认 0) | `{ ok, total, limit, offset, chains[] }`，每条含 `chainId`、`name`、`description`、`stepCount`、`createdAt`、`updatedAt`，按创建时间倒序 |

调用示例：

```json
{
  "jsonrpc": "2.0",
  "id": 9,
  "method": "tools/call",
  "params": {
    "name": "lingo_chain_save",
    "arguments": {
      "name": "打开记事本并输入",
      "description": "启动记事本，输入 hello 后回车",
      "steps": [
        { "action": "launch", "target": "notepad.exe" },
        { "action": "type", "text": "hello", "submit": "Enter" }
      ]
    }
  }
}
```

返回：

```json
{
  "ok": true,
  "chainId": "chain_20270101_220000_a1b2c3",
  "name": "打开记事本并输入",
  "description": "启动记事本，输入 hello 后回车",
  "stepCount": 2,
  "createdAt": "2027-01-01T22:00:00.0000000Z"
}
```

说明：带 `name` / `description` 元数据的动作链可以直接通过 `lingo_run_chain` 执行（元数据字段被运行时忽略）；省略 `name` 时自动生成“动作链 yyyy-MM-dd HH:mm:ss”。每次 `lingo_chain_save` 都会新建一条记录并返回新的唯一 ID（不做同名覆盖）。

PowerShell 直接调用示例：

```powershell
$token = "你的 Token"
$headers = @{
  Authorization = "Basic " + [Convert]::ToBase64String(
    [Text.Encoding]::UTF8.GetBytes("lingo:$token"))
}
$body = @{
  jsonrpc = "2.0"
  id = 1
  method = "tools/call"
  params = @{
    name = "lingo_run_chain"
    arguments = @{
      compact = $true
      steps = @(@{ action = "info" })
    }
  }
} | ConvertTo-Json -Depth 20

Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:8765/mcp" `
  -Headers $headers -ContentType "application/json" -Body $body
```

常见支持 Streamable HTTP 的 MCP 客户端配置示例（字段名以客户端实际规范为准）：

```json
{
  "mcpServers": {
    "lingo": {
      "type": "http",
      "url": "http://127.0.0.1:8765/mcp",
      "headers": {
        "Authorization": "Basic <base64(lingo:token)>"
      }
    }
  }
}
```

### 开机自启

设置界面勾选「开机自启」并保存后，会写入当前用户注册表：

```text
HKCU\Software\Microsoft\Windows\CurrentVersion\Run
LingoMcp = "<程序目录>\lingo-mcp.exe" --tray
```

登录 Windows 后程序会以 `--tray` 方式启动并自动运行 MCP 服务；不需要管理员权限。

### 自动更新

设置界面勾选「自动检查并安装更新」时，程序启动约 8 秒后检查一次 GitHub Release，之后每 6 小时检查一次；也可以点击「检查更新」立即检查并确认应用更新。如需仅重新获取模型文件，可点击「下载同版本模型」：它从与当前程序版本号同名的 Release（优先 tag `<版本>`，其次 `v<版本>`）下载 `lingo-models-<版本>.zip`，校验 SHA256 后解压到模型目录，不更新程序、不需要重启，结果写入历史日志。

**更新代理**：「启动与更新」页提供 http / https / socks5 代理设置，默认为空（直连）。可填 `主机:端口`（协议由下拉选择）或完整 URL（如 `http://127.0.0.1:7890`、`socks5://127.0.0.1:1080`，支持 `用户名:密码@`）；保存后自动检查更新、手动「检查更新」、「下载同版本模型」与软件包下载均通过该代理访问 GitHub Release。LinGo Agent 的「通用与语音」页也提供同一代理设置，保存时会同步到本机 MCP 配置；若 MCP 自身未配置代理，也会回退读取 Agent 的代理设置。

更新规则：

- 数据来源：自动更新用 `https://api.github.com/repos/linimbus/Lingo/releases/latest`；「下载同版本模型」用 `https://api.github.com/repos/linimbus/Lingo/releases/tags/<当前版本>`
- **软件版本**：用 Release 的 `tag_name` 与当前 `lingo-mcp` 程序集版本按版本号比较；只有 Release 版本更高才更新
- **托盘更新标识**：检查到软件或模型更新时，托盘图标右下角显示绿色向上箭头；平时、检查无更新或模型更新完成后恢复普通显示器图标，主程序图标始终不带绿色箭头
- **软件更新包**：匹配 `lingo-mcp-<版本>.zip`（优先精确匹配，否则匹配 `lingo-mcp-*.zip`），如存在 `.zip.sha256` 会先校验 SHA256；解压后由临时 PowerShell 脚本等待当前进程退出、覆盖安装目录并带原参数重启
- **模型更新包**：匹配 `lingo-models-*.zip` 与 `lingo-models-*.sha256.json`（发布脚本生成，包含 `archiveSha256` 和 `Models/` 下每个文件的 SHA256）
- **模型文件比较**：读取模型清单，对本地 `Models\` 下每个文件计算 SHA256；全部一致则不下载、不更新模型
- 模型文件不一致时下载模型 zip，校验压缩包 SHA256 与解压后逐文件 SHA256，再更新到模型目录；如果同时有软件更新，会先把模型放入更新暂存目录一并替换再重启
- 如果 Release 缺少模型 SHA256 清单且本地已有模型，会跳过模型更新以避免无意义的大文件下载；本地缺模型时仍会下载模型包
- 自动更新不覆盖模型以外的用户文件；模型 zip 解压后缺失/哈希不符会中止更新

相关环境变量（通常只需默认值）：

- `LINGO_MCP_CONFIG`：覆盖 `mcp.json` 路径（对应数据库为该目录下的 `lingo.db`；也可直接指定 `.db` 文件）
- `LINGO_MCP_UPDATE_API_BASE`：覆盖 GitHub API 基础地址（测试/镜像用）
- `LINGO_MCP_UPDATE_REPOSITORY`：覆盖仓库 `owner/name`（默认 `linimbus/Lingo`）

发布时 `scripts\publish.ps1` 会生成 `lingo-mcp-<版本>.zip`、`.sha256`，以及模型包逐文件清单 `lingo-models-<版本>.sha256.json`。

### MCP 打包

`scripts\publish.ps1` 默认以**单文件自包含**方式同时构建 MCP、Agent 和模型包（每个程序只产出一个 exe，内置 .NET 10 运行时与全部依赖，不依赖目标机器预装 Runtime；`-FrameworkDependent` 改为框架依赖发布，`-MultiFile` 改为多文件平铺发布）：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish.ps1
```

产物：

```text
publish\
├─ lingo-mcp-<版本>.zip
├─ lingo-mcp-<版本>.zip.sha256
├─ lingo-agent-<版本>.zip
├─ lingo-agent-<版本>.zip.sha256
├─ lingo-models-<版本>.zip
├─ lingo-models-<版本>.zip.sha256
└─ lingo-models-<版本>.sha256.json
```

`lingo-mcp-<版本>.zip` 内只有一个顶层目录 `lingo-mcp-<版本>\` 和其中的单文件 `lingo-mcp.exe`，不包含模型文件；托盘与窗口图标已内嵌为程序集资源，不再附带外部 `app.ico` / `app.png`。部署时把模型包解压出的 `Models\` 放到 `lingo-mcp.exe` 同级目录即可。单文件 exe 首次启动时会把内置原生库解压到临时目录，因此首次启动会比后续稍慢。

## LinGo Agent（独立桌面 Agent）

`agent\` 目录是独立开发的 Windows 桌面 Agent 项目（`agent\Lingo.Agent.csproj`，纯 WPF 界面与自建浅色主题，不依赖第三方 UI 库，PerMonitorV2 DPI 自适应），不引用 `src\` 下的 MCP 项目代码，单独打包为 `lingo-agent-<版本>.zip`。

- 多 LLM 模型配置（OpenAI Compatible，适配本地 9B 模型）与多 MCP 服务器管理
- 多会话管理，每个会话独立选择 LLM 模型和 MCP 服务器
- 文字与 Windows 系统语音输入（STT；UWP 语音隐私策略不可用时自动回退到桌面 SAPI 语音识别）
- 通过 `lingo-mcp` 的 `lingo_run_chain` 完成界面采集、动作执行与动作后校验
- 上下文压缩（token 级估算预算）、JSON/安全校验、语义化动作后校验、重试换策略、循环保护、人工接管
- 统一 SQLite 数据库 `agent.db`：保存模型 / MCP / 通用配置、会话与消息、任务检查点以及可命名的已验证动作链长期记忆；设置界面支持数据库备份与 JSON 导出 / 导入。动作链记忆跨会话 / MCP 共享，可被模型通过 `decision="memory"` 直接调用 MCP 执行；会话中模型也可通过 `decision="remember"` 提出新建/修改建议并询问用户确认后写入；界面中支持搜索、查看、修改、删除和测试执行
- 任务轨迹学习：执行过程中保存已验证成功步骤与纠错要点，任务完成后默认不再主动提醒；用户可通过会话上方「创建动作链」按钮主动整理并保存为长期记忆
- 会话辅助：调试开关默认折叠 OCR/元素识别/思考/动作/校验等调试信息；上下文百分比按当前模型上下文窗口计算，点击可确认压缩上下文；设置入口位于会话列表下方「系统设置」和程序右击菜单
- 安全与可靠性：DPAPI 加密 API Key / Token、敏感动作确认、锁屏检测、MCP 连接池与自动重连、动作超时幂等保护、任务检查点恢复、截图保留期清理；兼容推理模型空内容回退（`reasoning_effort=none` / 扩大 `max_tokens`）
- 会话日志、步骤截图与历史回放

从 GitHub Release 下载 `lingo-agent-<版本>.zip`，解压得到单文件 `lingo-agent.exe` 后直接运行（自包含单文件发布，内置 .NET 10 运行时，无需安装 .NET 10 Runtime）。首次启动会在 `%APPDATA%\LingoAgent\agent.db` 直接创建 SQLite 数据库，并尝试导入本机 `%APPDATA%\LingoControl\lingo.db`（`mcp_config` 表）或旧版 `%APPDATA%\LingoControl\mcp.json` 的 MCP 配置；在设置中配置 LLM 与 MCP 后即可新建会话开始任务。

界面预览见 `docs\agent-ui\main.png`、`settings.png`、`memory.png`。

详细使用说明见 `agent\README.md`。
