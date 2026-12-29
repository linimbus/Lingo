# lingo-cli

`lingo-cli.exe` 是面向 **LLM 驱动 GUI 自动操作** 的本地视觉感知命令行工具。所有能力统一通过一个 JSON 动作链输入完成：一次调用可以连续执行截屏、OCR、文字/元素查找、本地图片分析、窗口控制、鼠标键盘、剪贴板与条件等待，无需反复调用命令或记忆大量命令行参数。

核心能力：

1. **统一 JSON 入口**：`lingo-cli actions.json` 或 `Get-Content actions.json -Raw | lingo-cli`，所有配置与参数都在 JSON 中。
2. **OCR 文字识别**：基于 PP-OCRv5 / PP-OCRv6 多档位 ONNX 模型（默认 `small` = PP-OCRv6 small，可选 `mobile` = PP-OCRv5 mobile 快速档、`server` = PP-OCRv5 server 高精度档），通过 `Microsoft.ML.OnnxRuntime` 执行，返回全文、行/词文本、边界框和中心坐标。
3. **UI 元素识别**：基于 ONNX Runtime 与 OmniParser `icon_detect_v3`，检测图标、按钮等可交互元素，并融合 OCR 文字生成可读标签。OCR 与元素识别共用同一推理运行时、DirectML（GPU 优先、自动回退 CPU）后端与模型空闲回收缓存。
4. **截图与视觉定位**：支持主屏、全部显示器虚拟桌面、区域、窗口（含 PrintWindow）截图、PNG 保存、屏幕/图片 OCR 与元素定位。
5. **GUI 动作链控制**：窗口、鼠标、键盘、剪贴板、等待条件与视觉识别可在同一条链中连续执行，支持随机延迟和逐步结果。

它完全在本地运行，不依赖网络或云端视觉 API；结果以 UTF-8 JSON 输出到标准输出或通过根字段 `output` 写入文件。

> 另提供与 CLI 独立打包的常驻 MCP 服务 `lingo-mcp.exe`：带设置界面、Basic Token 认证、开机自启、数据目录/缓存和 GitHub Release 自动更新，输入输出与 CLI 完全兼容。详见下文[「MCP 服务（lingo-mcp）」](#mcp-服务lingo-mcp)章节。

> 同时提供独立开发的 Windows 桌面应用 **LinGo Agent**（WPF + WPF UI）：通过 `lingo-mcp` 执行自然语言桌面任务，支持多 LLM / 多 MCP / 多会话、Windows 系统语音输入、SQLite 动作链长期记忆与安全确认。详见下文[「LinGo Agent（独立桌面 Agent）」](#lingo-agent独立桌面-agent)章节，独立发布包为 `lingo-agent-<版本>.zip`。

## 统一输入方式

```powershell
# 读取单个 JSON 文件
lingo-cli actions.json

# 无参数，从标准输入读取 JSON
Get-Content actions.json -Raw | lingo-cli

# 仅保留的信息参数
lingo-cli --help
lingo-cli --version
```

所有能力均通过动作链 JSON 执行：`analyze`、`screenshot`、`ocr`、`find-text`、`elements`、`find-element`、`info` 等均作为 `action` 使用。

最小示例：

```json
{
  "compact": true,
  "steps": [
    { "action": "info" }
  ]
}
```

## JSON 顶层配置

```json
{
  "dataDir": "D:\\LingoData",
  "dryRun": false,
  "output": "result.json",
  "compact": false,
  "stopOnError": true,
  "delayBetweenMs": { "min": 100, "max": 300 },
  "timeoutMs": 60000,
  "allowActions": ["screenshot", "ocr", "click"],
  "denyActions": ["close"],
  "blockDangerousKeys": true,
  "language": "zh-Hans-CN",
  "model": "D:\\LingoCLI\\Models\\icon_detect_v3.onnx",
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
| `dataDir` | 覆盖数据目录（`settings.json`、`Models`、默认缓存） |
| `dryRun` | `true` 时只校验并返回各步骤计划，不执行截图/OCR/元素检测/输入/等待 |
| `output` | 将最终 JSON 结果写入文件（UTF-8）；省略则输出到标准输出 |
| `compact` | 输出紧凑 JSON |
| `stopOnError` | 默认 `true`；`false` 时某步失败后继续执行后续步骤 |
| `delayBetweenMs` / `defaultDelayMs` | 步骤间默认延迟：毫秒整数或 `{"min":x,"max":y}` 随机范围 |
| `timeoutMs` | 整条动作链超时（1-3600000 毫秒）；支持 Ctrl+C 取消 |
| `allowActions` / `denyActions` | 动作白名单/黑名单（字符串数组或逗号分隔字符串） |
| `blockDangerousKeys` | 禁止 Win 键、Alt+F4 等危险组合键 |
| `language` / `languageTag` | 所有 OCR 步骤的默认语言 |
| `model` | 所有元素检测步骤的默认模型路径 |
| `cacheDir` / `noCache` | 缓存根目录 / 禁用元素与 OCR 缓存 |
| `backend` / `inputSize` / `confidence` / `iou` / `maxDetections` | 元素检测默认参数，步骤内字段可覆盖 |

步骤可选控制字段：`delayBeforeMs`、`delayAfterMs`（别名 `delayMs`）、`dryRun`、`expectProcess` / `expectTitle` / `expectClass` / `expectHwnd`（执行前校验前台窗口）。

输出 JSON 包含 `ok`、`action:"chain"`、`dryRun`、`stepCount`、`completed`、`failed`、`stoppedEarly`、`cancelled`、`timedOut`、`elapsedMs`、`steps[]`；每步包含 `index`、`action`、`ok`、`dryRun`、实际延迟、`elapsedMs` 与动作结果，失败时包含 `error`。退出码：`0` 成功，`1` 执行/文件/模型/OCR 错误，`2` JSON 用法错误。

## 动作列表（精简接口）

模型/文档默认使用以下 12 个高层动作；旧动作名和旧字段仍由解析层兼容，但不再作为推荐接口。

| action | 字段 |
| --- | --- |
| `observe` | `mode`: `all`/`windows`/`env`（默认 `all`，OCR 与元素融合识别）；`query` 同时过滤文本与元素；`window`/`screen`/`region`/`image`/`savePath` |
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

顶层推荐字段：`steps`、`vision`、`window`、`delayMs`、`stopOnError`、`timeoutMs`。评分/缓存/后端等视觉配置统一放在 `vision`；窗口选择器统一为 `window: { process, title, class, hwnd }`。完整 Schema 见 `docs/gui-chain.schema.json`，使用说明见 `src/SKILL.md`。

## 典型动作链示例

### 截屏 + OCR + 元素定位（一条链完成）

```json
{
  "language": "zh-Hans-CN",
  "model": "D:\\LingoCLI\\Models\\icon_detect_v3.onnx",
  "backend": "cpu",
  "inputSize": 960,
  "steps": [
    { "action": "screenshot", "windowCapture": "print", "process": "Weixin", "savePath": "C:\\temp\\wechat.png" },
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
    { "action": "screenshot", "region": { "x": 0, "y": 0, "width": 320, "height": 240 } },
    { "action": "ocr", "image": "C:\\temp\\screen.png" },
    { "action": "click", "x": 5, "y": 5 }
  ]
}
```

全部 34 个动作的完整 JSON 示例见 `src/SKILL.md` 的「全动作示例」章节，JSON Schema 见 `docs/gui-chain.schema.json`。

## 目录结构

```text
Lingo/
├─ src/
│  ├─ Program.cs                 # 统一 JSON 入口、输入读取与基础工具
│  ├─ Program.Gui.cs             # 动作链执行器、识别与 GUI 动作实现
│  ├─ Program.Api.cs             # 对 MCP 暴露的统一 JSON 动作链 API
│  ├─ Program.Help.cs            # 帮助文本
│  ├─ App/                       # 设置、路径与日志
│  ├─ Core/                      # OCR、元素检测、截屏、模型与数据结构
│  ├─ Mcp/                       # 独立 MCP 服务项目、WPF UI 设置界面、托盘与自动更新
│  │  ├─ Lingo.Mcp.csproj
│  │  ├─ Program.cs              # --headless / --tray / 设置界面入口
│  │  ├─ McpServerHost.cs        # Kestrel HTTP MCP JSON-RPC 服务与 Basic 认证
│  │  ├─ McpUpdater.cs           # GitHub Release 自动更新与 SHA256 模型校验
│  │  ├─ SettingsWindow.xaml     # WPF + WPF UI 设置界面
│  │  └─ Assets/                 # 透明背景显示器 + 绿色升级箭头图标
│  ├─ SKILL.md                   # Agent 技能说明（随 CLI/MCP zip 发布）
│  └─ Lingo.csproj
├─ docs/gui-chain.schema.json    # 统一动作链 JSON Schema（CLI/MCP 共用）
├─ docs/marketing/               # 小红书、知乎介绍文档与知乎封面
├─ agent/                        # 独立开发的 LinGo Agent（不引用 src 项目代码）
│  ├─ Lingo.Agent.csproj
│  ├─ MainWindow.xaml / SettingsWindow.xaml / ActionChainWindow.xaml / ReplayWindow.xaml
│  ├─ AgentEngine.cs / AgentDatabase.cs / AgentStores.cs / ActionChainMemory.cs
│  ├─ LlmClient.cs / McpClient.cs / ContextBuilder.cs / Security.cs
│  └─ README.md
├─ models/                       # 模型源文件（打包为独立模型 zip）
├─ scripts/publish-cli.ps1       # 打包 CLI/MCP/Agent zip、模型 zip 与模型 SHA256 清单
├─ tests/run-tests.ps1           # CLI 契约与能力测试
├─ tests/run-mcp-tests.ps1       # MCP HTTP/JSON-RPC 契约与认证测试
├─ publish.cmd                   # 一键发布入口
└─ publish/                      # 发布输出（CLI/MCP/Agent/模型 zip、.sha256 与模型清单）
```

## 环境要求

- Windows 10/11 x64
- .NET 10 Desktop Runtime 与 ASP.NET Core Runtime（框架依赖发布）
- OCR 使用 PP-OCRv5 / PP-OCRv6 ONNX 模型，不需要 Windows 语言包或网络；OCR 与元素识别模型统一由 `lingo-models-<版本>.zip` 提供（CLI/MCP/Agent zip 均不包含模型）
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

将模型 zip 解压到 `lingo-cli.exe` 与 `SKILL.md` 所在目录即可自动查找 `Models\icon_detect_v3.onnx` 与 `Models\ocr\*`。也可以通过以下方式指定：

- JSON `vision`（步骤内可覆盖）：`model` / `elementModel`、`ocrModelTier`、`ocrModelDirectory`、`backend`、`inferenceCacheIdleMinutes`
- 环境变量：`LINGO_ICON_MODEL`、`LINGO_OCR_MODEL_DIR`、`LINGO_OCR_TIER`
- `settings.json`：`elementModelPath`、`ocrModelDirectory`、`ocrModelTier`
- 放到应用数据目录：`%APPDATA%\LingoControl\Models\icon_detect_v3.onnx` 与 `%APPDATA%\LingoControl\Models\ocr\*`

## 部署步骤

以下以发布包 `1.6.0`、部署目录 `D:\LingoCLI` 为例：

1. 从 GitHub Release 下载 `lingo-cli-<版本>.zip` 和 `lingo-models-<版本>.zip`。
2. 解压 CLI zip。CLI zip 内包含一个顶层目录 `lingo-cli-<版本>\`，确保最终的 `lingo-cli.exe`、`SKILL.md` 等文件位于部署目录中：

```powershell
New-Item -ItemType Directory -Force D:\LingoCLI | Out-Null
Expand-Archive .\lingo-cli-1.6.0.zip -DestinationPath D:\LingoCLI -Force
Move-Item D:\LingoCLI\lingo-cli-1.6.0\* D:\LingoCLI -Force
Remove-Item D:\LingoCLI\lingo-cli-1.6.0 -Recurse -Force
```

3. 将模型包解压到 `SKILL.md`（以及 `lingo-cli.exe`）所在的目录。模型包内自带 `Models\` 顶层目录，解压后应得到 `Models\icon_detect_v3.onnx` 与 `Models\ocr\` 下的 OCR 模型：

```powershell
Expand-Archive .\lingo-models-1.6.0.zip -DestinationPath D:\LingoCLI -Force
```

4. 验证部署环境与模型状态：

```powershell
'{ "compact": true, "steps": [ { "action": "info" } ] }' | Set-Content info.json
D:\LingoCLI\lingo-cli.exe info.json
```

5. 可选：执行一次综合识别验证 OCR 与元素识别：

```powershell
@'
{
  "compact": true,
  "inputSize": 960,
  "steps": [
    { "action": "analyze", "ocr": true, "elements": true }
  ]
}
'@ | Set-Content detect.json
D:\LingoCLI\lingo-cli.exe detect.json
```

## 设置与缓存

CLI 会读取数据目录中的 `settings.json`（默认 `%APPDATA%\LingoControl\settings.json`），支持以下字段：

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
| `elementCacheDirectory` | `""` | 元素与 OCR 共用缓存根目录；空则使用数据目录下 `element-cache` |
| `elementCacheMaxFiles` | `1000` | 元素缓存最大记录数（1–1000000） |
| `ocrCacheEnabled` | `true` | OCR 磁盘缓存开关 |
| `ocrCacheMaxFiles` | `1000` | OCR 缓存最大记录数（1–1000000） |
| `ocrDefaultLanguage` | `""` | 默认 OCR 语言；空或 `auto` 自动识别（PP-OCRv5/v6 支持中文与英文） |

缓存说明：

- 元素缓存位于 `<缓存根目录>\<两位分片>\<key>.json`；OCR 缓存位于 `<缓存根目录>\ocr\<两位分片>\<key>.json`，两者独立清理、互不干扰。
- 元素缓存键包含图片像素内容 SHA-256、区域/整图尺寸、模型路径/修改时间/大小、sidecar、后端与检测参数；OCR 缓存键包含区域像素 SHA-256、区域/整图尺寸、语言标签、精度档位、模型文件指纹与推理后端。
- 仅保存识别结果 JSON，不保存图片；超出记录数上限时按最近写入时间清理旧记录。
- 元素识别与 OCR 共用的 ONNX Runtime 模型会话缓存（DirectML/CPU）在最后一次推理调用后空闲超过 `inferenceCacheIdleMinutes`（默认 60 分钟）自动释放；设为 `0` 可保持模型常驻不清理。CLI 每次进程退出会自然释放，MCP 常驻进程按该时间自动回收。
- OCR 推理加速（不改变模型精度）：检测/识别使用固定形状 DirectML 会话（形状桶 + 固定 batch/宽度，避免动态 shape 重编译），并按分辨率形状缓存会话；检测模型与常用识别宽度在首次请求时并行编译；MCP 启动后在后台预热常用分辨率/宽度模型；大图使用等尺寸重叠分块；检测与识别缩放直接从 BGRA 像素双线性采样到归一化张量，避免逐行创建 Bitmap/Graphics 的中间开销。
- 环境变量 `LINGO_ELEMENT_CACHE_DIR` 可覆盖缓存目录，`LINGO_ICON_MODEL` 可覆盖元素模型路径，`LINGO_OCR_MODEL_DIR` / `LINGO_OCR_TIER` 可覆盖 OCR 模型目录/精度档位；JSON 的 `cacheDir` / `model` / `ocrModelTier` / `noCache` 仅作用于本次动作链。

## 从源码构建与测试

```powershell
dotnet build src\Lingo.csproj -c Release
powershell -NoProfile -ExecutionPolicy Bypass -File tests\run-tests.ps1
```

测试覆盖统一 JSON 输入校验、动作链 dry-run、OCR、元素识别、截屏、视觉动作及 `tests/fixtures/screenshots/` 截屏用例与期望结果对比，说明见 `tests/README.md`。

## 打包发布

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish-cli.ps1
```

默认生成：

- `publish\lingo-cli-<版本>.zip` 与 `.sha256`
- `publish\lingo-mcp-<版本>.zip` 与 `.sha256`（独立 MCP 打包）
- `publish\lingo-agent-<版本>.zip` 与 `.sha256`（独立 Agent 打包）
- `publish\lingo-models-<版本>.zip` 与 `.sha256`
- `publish\lingo-models-<版本>.sha256.json`（模型逐文件 SHA256 清单，用于自动更新比对）

CLI zip 含 `lingo-cli.exe`、.NET 运行库、ONNX Runtime 原生库与 `SKILL.md`，不包含模型文件；MCP zip 含 `lingo-mcp.exe`、运行依赖、`SKILL.md`、图标，不包含模型文件；Agent zip 含 `lingo-agent.exe`、运行依赖与 `README.md`，源码位于独立目录 `agent\`；模型包根目录为 `Models\`。可使用 `-SkipCli`、`-SkipMcp`、`-SkipAgent`、`-SkipModels` 跳过对应产物。

## 推荐 LLM Agent 工作流

1. 不确定环境时先运行包含 `{ "action": "info" }` 的动作链，检查 `ocrLanguages`、`ocrModelAvailable`、`ocrModelTier`、`modelAvailable` 与 `screens[]`。
2. 需要感知界面时，在动作链中使用 `screenshot`、`ocr`、`find-text`、`elements`、`find-element` 或 `analyze`；本地图片使用 `image` 字段，实时截屏使用 `screen`/`region`/窗口选择器。
3. 解析步骤结果：OCR 定位用 `lines[].centerX/centerY` 或 `words[].centerX/centerY`；元素定位用 `elements[].centerX/centerY` 或 `elements[].screenCenterX/screenCenterY`；`find-text` / `find-element` 返回的 `screenCenterX/screenCenterY` 可直接用于后续 `click`。
4. 将识别、决策与操作合并为一条动作链一次执行；可先用顶层 `dryRun: true` 预演，再正常执行。
5. 如果 `elements` 返回 `backend=cpu` 且 `requestedBackend=directml`、`backendFallback=true`，说明 DirectML 初始化失败并已回退 CPU；可在 JSON 中设置 `"backend": "cpu"` 消除重试。

## 常见问题

- **模型缺失**：CLI/MCP/Agent zip 均不包含模型。将 `lingo-models-<版本>.zip` 解压到程序目录（会得到 `Models\icon_detect_v3.onnx` 与 `Models\ocr\`），或在 JSON `vision` 中使用 `model` / `ocrModelDirectory`、环境变量 `LINGO_ICON_MODEL` / `LINGO_OCR_MODEL_DIR`、`settings.json` 的 `elementModelPath` / `ocrModelDirectory` 指定。`info` 动作会返回 `modelAvailable`、`ocrModelAvailable`、`ocrModelDirectory` 与 `ocrModelError` 便于诊断。
- **OCR 语言/档位**：PP-OCRv5/v6 模型支持中文与英文标签（`zh-Hans-CN`、`zh-CN`、`en-US`、`en-GB`），通过 `info` 查看 `ocrLanguages[]`、`ocrModelTier` 与 `ocrModelVersion`。默认 `ocrModelTier: "small"`（PP-OCRv6 small），可在 JSON `vision.ocrModelTier`、`settings.json` 或 MCP 设置界面切换 `small` / `mobile` / `server`。
- **元素识别较慢/内存高**：降低 `inputSize`（如 640）或使用 `region`；高分辨率桌面推荐 960 与 DirectML。重复识别会命中缓存（`cacheHit: true`）；可用 `cacheDir` 指定缓存目录或 `noCache: true` 临时关闭。
- **截屏失败/黑屏或无法点击输入**：请在已解锁的交互式桌面会话中运行；锁屏/安全桌面（`LockApp` / `LogonUI`）下 Windows 会阻止模拟鼠标键盘，`info` 动作会返回 `secureDesktop: true` 与 `foregroundWindow` 便于诊断，`focus`/`click`/`type` 等动作会返回明确错误。多显示器可通过 `info` 查看 `screens[]` 后在动作中使用 `screen`。使用 `launch` 打开界面时建议同时指定 `waitProcess`/`waitTitle`，动作会自动聚焦等待到的窗口（可用 `focus: false` 关闭）。
- **图片格式**：支持 PNG/JPEG/BMP/GIF/TIFF；最大 200,000,000 像素；输出 UTF-8 JSON。
- **模型许可**：`icon_detect_v3` 来自 Microsoft OmniParser v2，MIT License；PP-OCRv5 / PP-OCRv6 模型来自 PaddleOCR / RapidOCR Model Zoo，Apache License 2.0；许可文本随模型包提供。

## MCP 服务（lingo-mcp）

`lingo-mcp.exe` 是独立于 CLI 打包的 Windows 常驻 MCP 服务。它复用与 `lingo-cli` 相同的 JSON 动作链执行器和 `docs/gui-chain.schema.json`，因此**输入格式、输出 JSON 结构、字段含义、退出码语义与 CLI 完全一致**。

MCP 版本提供：

- WPF + WPF UI（Fluent）设置界面，支持 PerMonitorV2 DPI 自适应：绑定 IP、端口、Basic 认证用户名/Token、数据目录、OCR 档位（`small` / `mobile` / `server`）/模型目录、元素模型文件、推理后端（默认 DirectML GPU 优先并自动回退 CPU）、推理缓存空闲回收时间、OCR/元素识别缓存开关、开机自启、自动更新；关闭窗口后最小化到托盘继续运行
- 绑定地址可选 `127.0.0.1`（本地 IPv4）、`::1`（本地 IPv6）、`0.0.0.0` / `::`（所有网卡），以及自动枚举的系统当前 IPv4/IPv6 地址
- Basic 认证：默认开启，用户名默认 `lingo`，Token 可一键随机生成/复制；同时兼容 `Authorization: Bearer <token>`
- 托盘常驻运行，关闭设置窗口后服务继续在后台运行
- OCR 与元素识别磁盘缓存默认开启，可配置数据目录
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

- 默认配置文件：`%APPDATA%\LingoControl\mcp.json`；可用 `--config` 或环境变量 `LINGO_MCP_CONFIG` 覆盖。
- `--headless` 不显示设置界面，直接按配置启动 HTTP 服务；日志写入数据目录 `logs\mcp-YYYYMMDD.log`。
- 设置界面关闭按钮默认最小化到托盘；托盘菜单提供「打开设置」「启动服务/停止服务」「退出」。
- 主程序图标为透明背景的灰白色电脑显示器，不显示绿色箭头；只有托盘图标在检测到可用更新时才会叠加右下角绿色向上箭头，平时与主程序图标保持一致。
- 程序作为托盘常驻应用运行，不占用任务栏按钮；设置窗口通过托盘图标打开。

### 设置项与配置文件

`mcp.json` 字段（设置界面会自动维护；Token 为空时首次加载自动随机生成）：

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

数据目录中会维护：

- `settings.json`：CLI/MCP 共用的识别与缓存设置；MCP 会将界面上的 OCR/元素模型、精度档位、推理后端/空闲回收与缓存开关合并写入
- `element-cache\`：元素识别磁盘缓存；OCR 缓存在 `element-cache\ocr\`
- `logs\`：服务与更新日志
- `Models\`：可选模型目录（程序目录与数据目录的 `Models\icon_detect_v3.onnx` 与 `Models\ocr\` 都会被查找）

### 认证与绑定安全

启用认证后，除 `GET /health` 外的 MCP 请求都需要携带凭证：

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
- 当前提供一个工具：`lingo_run_chain`
- `lingo_run_chain` 的 `arguments` **就是 CLI 动作链 JSON 根对象本身**（不是包装对象），必须包含 `steps`，根字段与 `docs/gui-chain.schema.json` 完全一致
- 工具返回内容：
  - `content[0].text`：与 `lingo-cli` 标准输出完全一致的 JSON 字符串
  - `structuredContent`：同一份结果解析后的 JSON 对象
  - `isError`：动作链结果 `ok=false` 或 JSON 用法错误时为 `true`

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
    "serverInfo": { "name": "lingo-mcp", "version": "1.6.0" },
    "instructions": "lingo-mcp runs Windows local visual GUI automation action chains. Call lingo_run_chain with the same JSON object accepted by lingo-cli (steps is required). ..."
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

响应中的 `result.tools` 包含 `lingo_run_chain`，其 `inputSchema` 即 `docs/gui-chain.schema.json` 的内容。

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

响应（`content[0].text` 为与 CLI 相同的 JSON 字符串）：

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
- 动作链执行失败或 JSON 用法错误：仍返回工具结果，`isError: true`，`content[0].text` 为与 CLI 相同语义的 JSON（用法错误含 `exitCode: 2` 与 `usageError: true`）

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

设置界面勾选「自动检查并安装更新」时，程序启动约 8 秒后检查一次 GitHub Release，之后每 6 小时检查一次；也可以点击「检查更新」立即检查并确认应用更新。

更新规则：

- 数据来源：`https://api.github.com/repos/linimbus/Lingo/releases/latest`
- **软件版本**：用 Release 的 `tag_name` 与当前 `lingo-mcp` 程序集版本按版本号比较；只有 Release 版本更高才更新
- **托盘更新标识**：检查到软件或模型更新时，托盘图标右下角显示绿色向上箭头；平时、检查无更新或模型更新完成后恢复普通显示器图标，主程序图标始终不带绿色箭头
- **软件更新包**：匹配 `lingo-mcp-<版本>.zip`（优先精确匹配，否则匹配 `lingo-mcp-*.zip`），如存在 `.zip.sha256` 会先校验 SHA256；解压后由临时 PowerShell 脚本等待当前进程退出、覆盖安装目录并带原参数重启
- **模型更新包**：匹配 `lingo-models-*.zip` 与 `lingo-models-*.sha256.json`（发布脚本生成，包含 `archiveSha256` 和 `Models/` 下每个文件的 SHA256）
- **模型文件比较**：读取模型清单，对本地 `Models\` 下每个文件计算 SHA256；全部一致则不下载、不更新模型
- 模型文件不一致时下载模型 zip，校验压缩包 SHA256 与解压后逐文件 SHA256，再更新到模型目录；如果同时有软件更新，会先把模型放入更新暂存目录一并替换再重启
- 如果 Release 缺少模型 SHA256 清单且本地已有模型，会跳过模型更新以避免无意义的大文件下载；本地缺模型时仍会下载模型包
- 自动更新不覆盖模型以外的用户文件；模型 zip 解压后缺失/哈希不符会中止更新

相关环境变量（通常只需默认值）：

- `LINGO_MCP_CONFIG`：覆盖 `mcp.json` 路径
- `LINGO_MCP_UPDATE_API_BASE`：覆盖 GitHub API 基础地址（测试/镜像用）
- `LINGO_MCP_UPDATE_REPOSITORY`：覆盖仓库 `owner/name`（默认 `linimbus/Lingo`）

发布时 `scripts\publish-cli.ps1` 会生成 `lingo-mcp-<版本>.zip`、`.sha256`，以及模型包逐文件清单 `lingo-models-<版本>.sha256.json`。

### MCP 打包

`scripts\publish-cli.ps1` 默认同时构建 CLI、MCP、Agent 和模型包：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish-cli.ps1
```

产物：

```text
publish\
├─ lingo-cli-<版本>.zip
├─ lingo-cli-<版本>.zip.sha256
├─ lingo-mcp-<版本>.zip
├─ lingo-mcp-<版本>.zip.sha256
├─ lingo-agent-<版本>.zip
├─ lingo-agent-<版本>.zip.sha256
├─ lingo-models-<版本>.zip
├─ lingo-models-<版本>.zip.sha256
└─ lingo-models-<版本>.sha256.json
```

`lingo-mcp-<版本>.zip` 与 CLI zip 分开打包，包含 `lingo-mcp.exe`、运行依赖、`SKILL.md`、普通图标 `app.ico` / `app.png` 与更新提示图标 `app-update.ico` / `app-update.png`，不包含模型文件；部署时把模型包解压出的 `Models\` 放到 `lingo-mcp.exe` 同级目录即可。

## LinGo Agent（独立桌面 Agent）

`agent\` 目录是独立开发的 Windows 桌面 Agent 项目（`agent\Lingo.Agent.csproj`，WPF + WPF UI 界面，PerMonitorV2 DPI 自适应），不引用 `src\` 下的 CLI/MCP 项目代码，单独打包为 `lingo-agent-<版本>.zip`。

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

从 GitHub Release 下载 `lingo-agent-<版本>.zip`，解压后运行 `lingo-agent.exe`（需要 .NET 10 Desktop Runtime）。首次启动会在 `%APPDATA%\LingoAgent\agent.db` 直接创建 SQLite 数据库，并尝试导入本机 `%APPDATA%\LingoControl\mcp.json` 的 MCP 配置；在设置中配置 LLM 与 MCP 后即可新建会话开始任务。

界面预览见 `docs\agent-ui\main.png`、`settings.png`、`memory.png`。

详细使用说明见 `agent\README.md`。

更多 Agent 使用说明见 `src/SKILL.md`（也会置于 CLI/MCP zip 根目录）。
