# lingo-cli

`lingo-cli.exe` 是面向 **LLM 驱动 GUI 自动操作** 的本地视觉感知命令行工具。它把当前屏幕或本地图片转换为 LLM 可以直接理解和定位的结构化 UI 信息，让大模型不仅能“看懂界面”，还能准确知道**点哪里、输入到哪、下一步操作什么**。

核心能力：

1. **OCR 文字识别**：基于 Windows 原生 `Windows.Media.Ocr`，返回全文、行/词文本、边界框和中心坐标。
2. **UI 元素识别**：基于 ONNX Runtime 与 OmniParser `icon_detect_v3`，检测图标、按钮等可交互元素，并融合 OCR 文字生成可读标签。
3. **实时截屏**：支持主屏、全部显示器虚拟桌面、全屏或指定区域截屏，直接返回 OCR 与元素结果。
4. **GUI 动作链控制**：通过统一 JSON 输入一次完成窗口、鼠标、键盘、剪贴板与等待条件组成的动作链，支持随机延迟范围和逐步结果返回。

它完全在本地运行，不依赖网络或云端视觉 API；输出结构化 JSON 到标准输出或 `--output` 文件，供 LLM Agent、自动化脚本和 GUI 操作层直接使用。

## 为什么适合 LLM 驱动的 GUI 自动化

LLM 本身擅长规划与决策，但很难直接从像素中稳定获取可点击坐标。`lingo-cli` 补齐了“视觉 → 结构化坐标”的关键一环：

- **可直接执行的坐标**：OCR 文本和 UI 元素均返回 `x/y/width/height/right/bottom/centerX/centerY`，LLM 可直接选择 `centerX/centerY` 进行点击或定位。
- **元素 + 语义融合**：图标框自动关联附近或框内的 OCR 文字，输出 `label`、`text` 和 `textBox`，帮助 LLM 理解“这是一个写着 Export 的按钮”，而不只是看到一堆框。
- **实时截屏感知闭环**：`screenshot` 命令一次调用即可获取当前屏幕的 OCR 和元素内容，适合“截屏 → LLM 决策 → 执行操作 → 再次截屏”的 GUI Agent 循环。
- **动作链执行能力**：`lingo-cli gui` 接收 LLM 生成的 JSON 动作链，一次调用连续完成聚焦窗口、点击、拖拽、输入、快捷键、剪贴板粘贴和条件等待；步骤间支持随机延迟范围，避免固定节奏导致界面未就绪或操作过于机械。
- **区域识别**：支持 `--region` 局部截屏/局部识别，适合关注弹窗、对话框或当前操作区域，降低延迟与噪声。
- **本地离线、隐私友好**：图片和屏幕内容不会上传到云端，无需 API Key，适合企业内网、敏感桌面和低延迟自动化场景。
- **轻量且可控**：支持 CPU / DirectML 推理，自动回退 CPU；置信度、NMS、输入尺寸和检测后端均可调；结果带明确字段与退出码，便于 Agent 稳定解析。
- **零侵入接入**：单个命令行工具即可接入任意 LLM Agent 或 GUI 自动化框架，不绑定特定模型、编辑器或操作层；配合 `SKILL.md` 可让 Agent 快速学会使用。

典型的 LLM GUI 自动操作流程：

```text
1. LLM/Agent 调用: lingo-cli screenshot --language zh-Hans-CN --output screen.json
2. CLI 返回: OCR 文本框 + 元素检测框 + 标签 + 中心坐标
3. LLM 根据目标（如“点击导出按钮”）选择 elements[].centerX/centerY 并生成 JSON 动作链
4. LLM/Agent 调用: lingo-cli gui --file actions.json
5. CLI 按顺序执行动作链并返回每步结果；随后再次截图，LLM 验证界面变化并继续下一步
```

## GUI 动作链能力

`lingo-cli gui` 把 LLM 生成的一系列 GUI 操作作为一个 JSON 动作链在单次 CLI 调用中连续执行，减少多次进程启动及焦点丢失风险，也便于统一记录每一步结果。

### 支持的操作用途

| 类别 | 支持的操作 |
| --- | --- |
| 窗口管理 | `windows` 枚举窗口；`focus` 查找/激活窗口（支持按进程、标题、类名、句柄与超时等待）；`launch` 启动程序或打开文件/URL；`close` / `minimize` / `maximize` / `restore` 窗口状态控制；`window-move` / `window-resize` 移动与调整窗口大小 |
| 鼠标控制 | `cursor` 获取或移动光标；`move` 移动；`hover` 悬停；`click` / `dblclick` / `rightclick` 点击（支持左/中/右键、次数、修饰键、按住时长）；`mousedown` / `mouseup` 单独按下/释放；`drag` 拖拽；`scroll` 垂直/水平滚轮 |
| 键盘输入 | `type` 输入文本（文本、文本文件或 Base64，支持字符间隔）；`key` 发送组合键（如 `Ctrl+V`、`Alt+N`，支持重复与按住时长）；`keydown` / `keyup` 单独按住/释放按键 |
| 剪贴板与文件 | `clipboard` 读取文本/文件列表、清空、设置文本或设置文件列表；`paste` 发送 `Ctrl+V`，可先设置文本或文件列表后粘贴 |
| 等待与条件 | `wait` 固定毫秒等待；`wait-for` 等待窗口、OCR 文本或元素标签出现/消失，支持超时与轮询、指定屏幕/区域/语言/模型与检测参数 |
| 截图与识别 | `screenshot` 截取屏幕/区域/窗口并可保存 PNG；`ocr` 对当前屏幕/区域/窗口执行 OCR 并返回文本、行、词；`find-text` 在 OCR 结果中按 `contains`/`exact`/`regex` 查找文字并返回坐标；`elements` 执行元素检测并返回元素列表；`find-element` 按 `label`/`text`/`type` 过滤元素并返回匹配坐标 |
| 动作链调度 | `stopOnError` 控制失败后停止或继续；`delayBetweenMs`、`delayBeforeMs`、`delayAfterMs` 支持毫秒整数或 `{min,max}` 随机延迟范围；全局或单步 `dryRun` 预演；输出每步耗时、延迟、结果或错误 |

### 典型动作链示例

```json
{
  "stopOnError": true,
  "delayBetweenMs": { "min": 100, "max": 300 },
  "steps": [
    { "action": "focus", "process": "Weixin", "timeout": 5000 },
    { "action": "click", "x": 920, "y": 1307, "delayBeforeMs": { "min": 100, "max": 300 } },
    { "action": "wait-for", "process": "Weixin", "title": "选择文件", "timeout": 5000 },
    { "action": "type", "text": "hello", "delayAfterMs": { "min": 200, "max": 600 } },
    { "action": "key", "keys": "Enter" }
  ]
}
```

```powershell
lingo-cli gui --file actions.json
lingo-cli gui --file actions.json --dry-run --compact
```

## 目录结构

```text
Lingo/
├─ src/
│  ├─ Program.cs                 # CLI 入口与命令解析
│  ├─ App/                       # 设置、路径与日志
│  ├─ Core/                      # OCR、元素检测、截屏、模型与数据结构
│  ├─ SKILL.md                   # Agent 技能说明（随 CLI zip 发布）
│  └─ Lingo.csproj
├─ models/                       # 模型源文件（打包为独立模型 zip）
├─ scripts/
│  └─ publish-cli.ps1            # 同时打包 CLI zip 与模型 zip
├─ tests/
│  ├─ run-tests.ps1              # CLI 契约与能力测试
│  └─ README.md                  # 测试说明
├─ publish.cmd                   # 一键发布入口
└─ publish/                      # 发布输出（CLI zip、模型 zip 与 .sha256）
```

## 环境要求

- Windows 10/11 x64
- .NET 10 Desktop Runtime 与 ASP.NET Core Runtime（框架依赖发布）
- OCR 使用 Windows 内置 OCR，不需要网络；需要安装对应语言的 Windows 语言包与“光学字符识别”功能
- 图标/UI 元素识别需要 `icon_detect_v3.onnx` 模型文件（CLI zip 不包含模型）
- 仅 `--ocr` 模式不需要模型

## 模型文件

模型单独打包为 `lingo-models-<版本>.zip`。解压后目录结构为：

```text
Models/
├─ icon_detect_v3.onnx
├─ icon_detect_v3.json
├─ LICENSE-icon_detect_v3.txt
└─ README.md
```

将模型 zip 解压到 `lingo-cli.exe` 与 `SKILL.md` 所在目录即可自动查找 `Models\icon_detect_v3.onnx`。也可以通过以下方式指定：

- 命令行 `--model <路径>`
- 环境变量 `LINGO_ICON_MODEL`
- `settings.json` 的 `elementModelPath`
- 放到应用数据目录：`%APPDATA%\LingoControl\Models\icon_detect_v3.onnx`

## 部署步骤

以下以发布包 `1.0.2`、部署目录 `D:\LingoCLI` 为例：

1. 从 GitHub Release 下载 `lingo-cli-<版本>.zip` 和 `lingo-models-<版本>.zip`。
2. 解压 CLI zip。CLI zip 内包含一个顶层目录 `lingo-cli-<版本>\`，确保最终的 `lingo-cli.exe`、`SKILL.md` 等文件位于部署目录中：

```powershell
New-Item -ItemType Directory -Force D:\LingoCLI | Out-Null
Expand-Archive .\lingo-cli-1.0.2.zip -DestinationPath D:\LingoCLI -Force
Move-Item D:\LingoCLI\lingo-cli-1.0.2\* D:\LingoCLI -Force
Remove-Item D:\LingoCLI\lingo-cli-1.0.2 -Recurse -Force
```

3. 将模型包解压到 `SKILL.md`（以及 `lingo-cli.exe`）所在的目录。模型包内自带 `Models\` 顶层目录，解压后应得到 `Models\icon_detect_v3.onnx`：

```powershell
Expand-Archive .\lingo-models-1.0.2.zip -DestinationPath D:\LingoCLI -Force
```

> 如果你保留了 CLI zip 的顶层目录（例如 `D:\LingoCLI\lingo-cli-1.0.2\`），请把模型包解压到该顶层目录内，也就是确保 `Models\` 与 `SKILL.md` 同级，而不是放到 `D:\LingoCLI\` 外层。

部署完成后的目录结构应为：

```text
D:\LingoCLI\
├─ lingo-cli.exe
├─ lingo-cli.dll
├─ lingo-cli.deps.json
├─ lingo-cli.runtimeconfig.json
├─ SKILL.md
├─ Models\
│  ├─ icon_detect_v3.onnx
│  ├─ icon_detect_v3.json
│  ├─ LICENSE-icon_detect_v3.txt
│  └─ README.md
└─ ...（其他运行时与 ONNX Runtime 文件）
```

4. 验证部署环境，确认 `modelAvailable` 为 `true`、`modelPath` 指向 `Models\icon_detect_v3.onnx`：

```powershell
D:\LingoCLI\lingo-cli.exe info
```

5. 可选：执行一次截屏识别验证 OCR 与元素识别：

```powershell
D:\LingoCLI\lingo-cli.exe screenshot --ocr --elements --input-size 960 --output screen.json
```

仅使用 `--ocr` 模式不需要模型文件；使用 `analyze`/`screenshot` 的元素检测能力时需要 `Models\icon_detect_v3.onnx`（或通过 `--model`、`LINGO_ICON_MODEL`、`settings.json` 的 `elementModelPath` 指定）。

## 快速开始

```powershell
# 检查 OCR 语言、模型、DirectML、显示器与缓存状态
lingo-cli info

# 分析本地图片：默认返回 OCR + 元素全部内容（元素需要模型）
lingo-cli analyze screenshot.png
lingo-cli analyze screenshot.png --output result.json

# 只输出 OCR（不需要模型）/ 只输出元素
lingo-cli analyze screenshot.png --ocr
lingo-cli analyze screenshot.png --elements --no-fusion

# 区域分析 / 指定 OCR 语言 / 调整元素检测
lingo-cli analyze screenshot.png --region 100,100,800,600
lingo-cli analyze screenshot.png --language zh-Hans-CN
lingo-cli analyze screenshot.png --input-size 960 --confidence 0.25 --iou 0.45

# 直接截屏：默认返回 OCR + 元素全部内容
lingo-cli screenshot
lingo-cli screenshot --ocr
lingo-cli screenshot --elements --no-fusion

# 截屏区域 / 全屏 / 多显示器
lingo-cli screenshot --fullscreen --screen primary
lingo-cli screenshot --region 0,0,1280,720 --screen primary
lingo-cli screenshot --screen all --fullscreen --backend cpu
```

## 命令

### `analyze <图片>` — 图片 OCR + 元素识别

```powershell
lingo-cli analyze screenshot.png
lingo-cli analyze screenshot.png --ocr --elements -o result.json
lingo-cli analyze screenshot.png --ocr
lingo-cli analyze screenshot.png --elements --no-fusion
```

`analyze` 合并了 OCR 与元素识别，通过 `--ocr` / `--elements` 选择输出：

- 都不指定或同时指定 `--ocr --elements`（默认）：输出全部内容，顶层为 OCR 字段，`elements` 为完整元素检测结果对象，`screenshot` 仅截屏时存在。
- 仅 `--ocr`：只输出 OCR 结果（不需要模型）。
- 仅 `--elements`：只输出元素检测结果；默认会执行 OCR 以融合元素标签，加 `--no-fusion` 可跳过融合（更快，`label`/`text` 为空）。

| 选项 | 说明 |
| --- | --- |
| `--ocr` | 只输出 OCR 结果；与 `--elements` 同用时输出全部内容 |
| `--elements` | 只输出元素结果；与 `--ocr` 同用时输出全部内容 |
| `--no-fusion` | 仅输出元素时跳过 OCR 标签融合，必须与 `--elements` 单独使用 |
| `-l, --language <tag>` | OCR 语言，如 `zh-Hans-CN`、`zh-Hant-TW`、`en-US`、`ja-JP`；省略使用 `settings.json` 的 `ocrDefaultLanguage`/系统首选语言 |
| `--region x,y,w,h` | 只处理指定矩形区域；输出坐标仍是**原图绝对像素坐标** |
| `--model <path>` | 指定 `icon_detect_v3.onnx` 路径 |
| `--backend auto\|cpu\|directml` | 元素推理后端；省略时遵循设置（`useDirectML` 默认开启，优先 DirectML，失败自动回退 CPU） |
| `--confidence <0.01-0.99>` | 元素置信度阈值，默认取设置值（通常 `0.25`） |
| `--iou <0.05-0.95>` | NMS IoU 阈值，默认取设置值（通常 `0.45`） |
| `--max-detections <1-300>` | 最大元素数量，默认取设置值（通常 `100`） |
| `--input-size <320-1280>` | 元素检测输入尺寸，必须为 32 的倍数；高分辨率界面推荐 `960` |
| `--cache-dir <目录>` | 元素与 OCR 缓存共用根目录（覆盖 `settings.json`；相对路径相对数据目录） |
| `--no-cache` | 本次运行同时禁用元素与 OCR 磁盘缓存 |
| `-o, --output <file>` | 写入 UTF-8 JSON 文件而不是标准输出 |
| `--compact` | 输出紧凑 JSON |

主要返回字段：

- `connectionId`（`cli`）、`region`（`{x,y,width,height}`）、`fullWidth`、`fullHeight`
- `text`、`hasText`
- `lines[]`、`words[]`：包含 `text`、`x/y/width/height/right/bottom/centerX/centerY`（原图绝对像素坐标）
- `lineCount`、`wordCount`、`charCount`
- `language`、`engine`（`Windows.Media.Ocr`）、`coordinateSpace`、`processing`、`cacheHit`
- `elements`（同时输出元素时）：完整元素检测结果对象，包含：
  - `elements[]`：`type`（`button` / `icon`）、`className`、`label`、`text`、`confidence`、`x/y/width/height/right/bottom/centerX/centerY`、`textBox`
  - `elementCount`、`modelName`、`modelVersion`
  - `processing`：`engine`、`backend`、`requestedBackend`、`backendFallback`、`inputWidth`、`inputHeight`、`scale`、`padX`、`padY`、阈值、候选/过滤数量、各阶段耗时（毫秒）

### `screenshot` — 直接截屏识别

```powershell
lingo-cli screenshot
lingo-cli screenshot --ocr
lingo-cli screenshot --elements --no-fusion
lingo-cli screenshot --fullscreen --screen primary
lingo-cli screenshot --region 0,0,1280,720 --screen primary
lingo-cli screenshot --screen all --fullscreen --backend cpu
```

直接截取当前屏幕，并发执行 OCR 与元素识别。默认输出全部内容（结构同 `analyze`，另含 `screenshot` 截屏元数据），可用 `--ocr` / `--elements` 选择输出；选项与 `analyze` 相同，另支持：

| 选项 | 说明 |
| --- | --- |
| `--screen primary\|all\|<索引>` | 截屏目标：`primary`（默认主显示器）、`all`（全部显示器虚拟桌面）或 `info` 的 `screens[].index` |
| `--fullscreen` | 截取所选屏幕目标的全屏；与 `--region` 互斥 |
| `--region x,y,w,h` | 仅截取所选屏幕目标中的指定区域；返回坐标相对该截屏图片 |
| `--save-image <文件>` | 将本次捕获的截图保存为 PNG |
| `--window-process` / `--window-title` / `--window-class` / `--window-hwnd` | 只捕获匹配的窗口区域（返回坐标相对该窗口截图） |
| `--window-capture screen\|print` | 窗口截图方式：`screen`（默认，屏幕区域复制）或 `print`（PrintWindow，可捕获被遮挡窗口） |

- `--fullscreen` 与 `--region` 互斥；都不指定时默认截取主显示器全屏。
- `screenshot` 字段：`selection`、`screenIndex`、`deviceName`、`x/y/width/height`（截屏在虚拟桌面中的位置）、`captureMs`。
- 需要虚拟桌面坐标时，在结果坐标上加 `screenshot.x` / `screenshot.y`。
- 截屏元素识别需要模型；仅截屏 OCR 时使用 `lingo-cli screenshot --ocr`，不需要模型。

### `info` — 检查运行环境

```powershell
lingo-cli info
lingo-cli info --compact
lingo-cli --data-dir D:\portable\data info
```

返回 JSON 字段：

- `version`
- `ocrLanguages[]`：当前 Windows 已安装 OCR 语言标签
- `ocrDefaultLanguage`：设置中的默认 OCR 语言（未配置为 `auto`）
- `useDirectML`、`configuredBackend`、`directMlAvailable`
- `modelAvailable`、`modelPath`、`modelError`、`modelSearchDirectory`
- `dataDirectory`
- `screens[]`：可用显示器列表（`index`、`deviceName`、`primary`、`x/y/width/height`）
- `virtualScreen`：所有显示器组成的虚拟桌面范围
- `elementInputSize`、`elementConfidenceThreshold`、`elementNmsIouThreshold`、`elementMaxDetections`
- `elementCacheEnabled`、`elementCacheDirectory`、`elementCacheDefaultDirectory`、`elementCacheMaxFiles`
- `ocrCacheEnabled`、`ocrCacheMaxFiles`、`ocrCacheDirectory`
- 路径非法时另含 `elementCacheError`

### `gui` — JSON 动作链 GUI 控制

`lingo-cli gui` 将所有 GUI 控制参数统一为 JSON 输入，一次调用执行完整动作链，并支持每步之间按动态随机范围等待。

输入方式三选一：

```powershell
lingo-cli gui --file actions.json          # 读取 JSON 文件（也可直接 gui actions.json）
lingo-cli gui --json '{"steps":[...]}'     # 直接传 JSON 字符串
Get-Content actions.json -Raw | lingo-cli gui --stdin
```

全局选项：`--dry-run`（只解析并返回各步骤计划，不实际执行/不等待）、`--compact`、`-o/--output <文件>`、`--allow-actions <a,b>`、`--deny-actions <a,b>`、`--block-dangerous-keys`、`--timeout-ms <ms>`；支持 Ctrl+C 取消。动作执行前会校验坐标是否在虚拟屏幕范围内。

JSON 结构：

```json
{
  "stopOnError": true,
  "delayBetweenMs": { "min": 100, "max": 300 },
  "steps": [
    { "action": "focus", "process": "Weixin", "timeout": 5000 },
    { "action": "click", "x": 920, "y": 1307, "delayBeforeMs": { "min": 100, "max": 300 } },
    { "action": "wait-for", "process": "Weixin", "title": "选择文件", "timeout": 5000 },
    { "action": "type", "text": "hello", "delayAfterMs": { "min": 200, "max": 600 } },
    { "action": "key", "keys": "Enter" }
  ]
}
```

- `stopOnError`：默认 `true`，步骤失败立即停止；`false` 继续执行后续步骤。
- `delayBetweenMs`（别名 `defaultDelayMs`）：步骤间默认延迟，可为毫秒整数或 `{"min":x,"max":y}` 随机范围。
- 每步可选 `delayBeforeMs` / `delayAfterMs`（别名 `delayMs`）：毫秒整数或 `{min,max}` 随机范围，每次执行随机取值；单步配置优先于 `delayBetweenMs`。
- 每步可选 `dryRun: true` 覆盖全局 `--dry-run`。
- 每步可选 `expectProcess` / `expectTitle` / `expectClass` / `expectHwnd`：执行前校验前台窗口，不匹配则步骤失败。
- 输出 JSON 包含 `ok`、`action:"chain"`、`dryRun`、`stepCount`、`completed`、`failed`、`stoppedEarly`、`cancelled`、`timedOut`、`elapsedMs`、`steps[]`；每步包含 `index`、`action`、`ok`、`dryRun`、实际延迟、`elapsedMs` 与动作结果，失败时含 `error`。
- JSON Schema 见 `docs/gui-chain.schema.json`。

支持的动作与字段：

| action | JSON 字段 |
| --- | --- |
| `windows` | `process`、`title`、`class`/`className`、`all`/`includeAll` |
| `focus` | 窗口选择器、`timeout`、`poll` |
| `launch` | `target`、`args`、`cwd`、`waitProcess`、`waitTitle`、`timeout`、`poll` |
| `close` / `minimize` / `maximize` / `restore` | 窗口选择器、`timeout`、`poll` |
| `window-move` / `window-resize` | 窗口选择器、`x`/`y` 或 `width`/`height` |
| `cursor` / `move` / `hover` | `x`、`y`、`durationMs`（`cursor` 可省略坐标获取当前位置） |
| `click` / `dblclick` / `rightclick` | `x`、`y`、`button`、`count`、`modifiers`、`holdMs` |
| `mousedown` / `mouseup` | 可选 `x`、`y`、`button` |
| `drag` | `from`/`to` 或 `x1`/`y1`/`x2`/`y2`、`button`、`modifiers`、`durationMs`、`holdMs` |
| `scroll` | `delta`、`horizontal`、可选 `x`/`y` |
| `type` | `text` / `textFile`（或 `file`） / `base64`、`intervalMs` |
| `key` / `keydown` / `keyup` | `keys`、`repeat`、`holdMs` |
| `clipboard` | `operation`（`get`/`clear`/`setText`/`setFiles`）、`clear`、`setText`/`text`/`textFile`/`base64`、`setFile`、`setFiles` |
| `paste` | 可选 `text`/`textFile`/`file`/`base64` 或 `files` 数组；默认直接发送 Ctrl+V |
| `wait` | `ms` |
| `wait-for` | 窗口选择器或 `text` / `elementLabel`、`gone`、`timeout`、`poll`、`screen`、`region`、`language`、`model`、`backend`、`inputSize`、`confidence`、`iou`、`maxDetections` |
| `screenshot` | `screen`、`region`、`fullscreen`、窗口选择器、`windowCapture`（`screen`/`print`）、`savePath`/`saveImage` |
| `ocr` | `language`、`screen`、`region`、窗口选择器、`savePath`、`noCache` |
| `find-text` | `query`、`matchMode`（`contains`/`exact`/`regex`）、`ignoreCase`、`maxResults`、`language`、`screen`、`region`、窗口选择器、`savePath`、`noCache` |
| `elements` | 可选过滤 `label`/`text`/`type`、`fusion`/`noFusion`、`screen`、`region`、窗口选择器、`model`、`backend`、`inputSize`、`confidence`、`iou`、`maxDetections`、`savePath`、`noCache` |
| `find-element` | 至少一个 `label`/`text`/`type`，其余字段同 `elements` |

窗口选择器字段：`process`、`title`、`class`/`className`、`hwnd`（十进制或 `0x` 十六进制）。视觉类动作（`screenshot`/`ocr`/`find-text`/`elements`/`find-element`）指定窗口选择器时截取该窗口，否则截取 `screen`（默认 `primary`）及可选 `region`；返回的 OCR/元素坐标包含 `originX`/`originY` 及 `screenX`/`screenY`/`screenCenterX`/`screenCenterY` 便于换算屏幕绝对坐标。

```powershell
lingo-cli gui --file actions.json --dry-run --compact
lingo-cli gui --json '{"steps":[{"action":"cursor"}]}'
lingo-cli gui --file actions.json -o result.json
```

全部 32 个动作的完整 JSON 示例见 `src/SKILL.md` 的「全动作示例」章节。

### 全局选项

```powershell
lingo-cli --data-dir <目录> <命令> ...
lingo-cli --help
lingo-cli --version
```

- `--data-dir`：使用指定数据目录（用于读取 `settings.json`、查找 `Models` 文件夹）；不指定时使用 `%APPDATA%\LingoControl`。
- 标准输出只输出 JSON（错误文本输出到 stderr）；退出码：`0` 成功，`1` 执行/文件/模型/OCR 错误，`2` 参数用法错误。

## 设置与缓存

CLI 会读取数据目录中的 `settings.json`（默认 `%APPDATA%\LingoControl\settings.json`），支持以下字段：

| 字段 | 默认值 | 说明 |
| --- | --- | --- |
| `elementModelPath` | `""` | 模型路径；空则自动搜索 `Models` 目录 |
| `useDirectML` | `true` | 是否优先使用 DirectML |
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
| `ocrDefaultLanguage` | `""` | 默认 OCR 语言；空或 `auto` 使用系统语言 |

缓存说明：

- 元素缓存位于 `<缓存根目录>\<两位分片>\<key>.json`；OCR 缓存位于 `<缓存根目录>\ocr\<两位分片>\<key>.json`，两者独立清理、互不干扰。
- 元素缓存键包含图片像素内容 SHA-256、区域/整图尺寸、模型路径/修改时间/大小、sidecar、后端与检测参数；OCR 缓存键包含区域像素 SHA-256、区域/整图尺寸与语言标签。
- 仅保存识别结果 JSON，不保存图片；超出记录数上限时按最近写入时间清理旧记录。
- 环境变量 `LINGO_ELEMENT_CACHE_DIR` 可覆盖缓存目录，`LINGO_ICON_MODEL` 可覆盖模型路径。

## 从源码构建

```powershell
dotnet build src\Lingo.csproj -c Release
```

运行 Debug 构建：

```powershell
src\bin\Debug\net10.0-windows10.0.19041.0\lingo-cli.exe info
```

运行测试：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tests\run-tests.ps1
```

测试覆盖命令输入校验、OCR、元素识别、截屏能力，以及 `tests/fixtures/screenshots/` 中丰富截屏用例与 `tests/fixtures/expected/` 期望结果对比，说明见 `tests/README.md`。

## 打包发布

在项目根目录执行：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish-cli.ps1
```

也可以直接双击根目录的 `publish.cmd`，命令行或自动化调用可加 `--no-pause`，或设置环境变量 `PUBLISH_NO_PAUSE=1` / `CI` 跳过结束时暂停。

默认会生成四个文件到 `publish\`：

- `lingo-cli-<版本>.zip`：CLI 主包，含 `lingo-cli.exe`、`.NET` 运行库、ONNX Runtime 原生库与 `SKILL.md`，**不包含模型文件**
- `lingo-cli-<版本>.zip.sha256`
- `lingo-models-<版本>.zip`：独立模型包，根目录为 `Models\`（含 `icon_detect_v3.onnx`、sidecar JSON、License 与说明）
- `lingo-models-<版本>.zip.sha256`

常用参数：

| 参数 | 说明 |
| --- | --- |
| `-Version <版本>` | 覆盖版本号（默认读取 `Lingo.csproj` 的 `<Version>`） |
| `-Config Debug\|Release` | 构建配置，默认 `Release` |
| `-Runtime win-x64` | 目标 RID |
| `-SelfContained` | 自包含发布（体积显著增大） |
| `-CpuOnly` | 仅打包 CPU ONNX Runtime（默认 DirectML + CPU 回退） |
| `-SkipCli` | 不打包 CLI zip |
| `-SkipModels` | 不打包模型 zip |
| `-OutputDir <目录>` | 自定义输出目录，默认 `publish` |

## 推荐 LLM Agent 工作流

1. 确认输入是一张本地可读图片，或直接使用 `screenshot` 命令截屏。
2. 不确定环境时先执行 `lingo-cli info`，检查 `ocrLanguages`、`modelAvailable` 与 `screens[]`。
3. 需要全部内容时执行 `lingo-cli analyze <image> --output <result.json>`，或直接截屏 `lingo-cli screenshot --output <result.json>`；只需 OCR 加 `--ocr`，只需元素加 `--elements`。
4. 解析 JSON，供 LLM 决策和生成操作：
   - OCR 定位文字：使用 `lines[].centerX/centerY` 或 `words[].centerX/centerY`。
   - 点击按钮/图标：使用 `elements[].centerX/centerY`（合并输出时为 `elements.elements[]`）；`label` 为融合后的按钮文字或附近图标标签。
   - 如果指定了 `--region x,y,w,h`，所有返回坐标仍是**原图/截屏图片坐标**，不要把区域偏移重复相加。
   - 截屏结果坐标相对所选截屏图片；如需虚拟桌面坐标，加上 `screenshot.x` / `screenshot.y`。
5. 如果 `elements` 返回 `backend=cpu` 且 `requestedBackend=directml`、`backendFallback=true`，说明 DirectML 初始化失败并已回退 CPU；可改用 `--backend cpu` 消除重试，或检查显卡/驱动/运行时。

## 常见问题

- **模型缺失**：CLI zip 不包含模型。将 `lingo-models-<版本>.zip` 解压到同一目录，或使用 `--model` / `LINGO_ICON_MODEL` / `settings.json` 的 `elementModelPath` 指定；`--ocr` 模式不受影响。
- **OCR 语言不可用**：运行 `lingo-cli info` 查看 `ocrLanguages[]`；在 Windows 设置 → 时间和语言 → 语言和区域安装对应语言及“光学字符识别”功能，或省略 `--language` 使用系统默认。
- **元素识别很慢/内存占用高**：降低 `--input-size`（如 `640`）或使用 `--region`；高分辨率桌面推荐 `--input-size 960` 与 DirectML。相同图片重复识别会命中磁盘内容缓存（`cacheHit: true`，跳过 ONNX 推理）；可用 `--cache-dir` 指定缓存目录，或配置 `elementCacheEnabled` / `elementCacheDirectory` / `LINGO_ELEMENT_CACHE_DIR`。
- **OCR 缓存**：相同区域、语言重复识别会命中 OCR 缓存（`cacheHit: true`）；可用 `--no-cache` 临时关闭，或通过 `ocrCacheEnabled` / `ocrCacheMaxFiles` 配置。
- **图片格式**：支持 PNG/JPEG/BMP/GIF/TIFF；最大 200,000,000 像素；输出 UTF-8 JSON。
- **截屏失败/黑屏**：请在已登录的交互式桌面会话中运行；锁屏或服务会话可能无法截取屏幕。多显示器可通过 `lingo-cli info` 查看 `screens[]` 后使用 `--screen <索引|all>`。
- **模型许可**：`icon_detect_v3` 来自 Microsoft OmniParser v2，MIT License；许可文本随模型包提供。

更多 Agent 使用说明见 `src/SKILL.md`（也会置于 CLI zip 根目录）。
