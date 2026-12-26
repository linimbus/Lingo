---
name: lingo-cli
description: Standalone Windows CLI for local-image or live-screenshot OCR (Windows.Media.Ocr), icon/UI element detection (OmniParser icon_detect_v3 via ONNX Runtime), and JSON action-chain GUI control (window focus, mouse, keyboard, clipboard, wait-for, screenshot, OCR, find-text, elements, find-element). Use when a task needs OCR text with boxes, actionable UI element boxes/centers/labels, or executing a sequence of GUI actions with dynamic delays in one CLI call.
---

# lingo-cli

`lingo-cli.exe` 是独立发布的本地图片 / 实时截屏视觉识别与 GUI 动作链执行 CLI，提供三类核心能力：

1. **OCR**：Windows 原生高精度 OCR，返回全文、行/词文本、边界框和中心坐标。
2. **元素识别**：OmniParser `icon_detect_v3` 图标/UI 元素检测，支持 OCR 标签融合、置信度过滤、NMS、动态输入尺寸和 DirectML/CPU 推理。
3. **GUI 动作链执行**：通过 `lingo-cli gui` 接收 JSON 动作链，一次调用连续执行窗口、鼠标、键盘、剪贴板与等待条件操作，支持步骤间随机延迟范围、失败策略与逐步结果输出。

它可直接处理本地图片文件（PNG / JPEG / BMP / GIF / TIFF 等 System.Drawing 支持的格式）、直接截取当前屏幕，或根据识别结果生成并执行 GUI 动作链，把结构化 JSON 输出到标准输出或 `--output` 文件，便于脚本和 AI Agent 调用。

## 环境要求

- Windows 10/11 x64
- .NET 10 Desktop Runtime 与 ASP.NET Core Runtime（框架依赖发布）
- OCR 使用 Windows 内置 OCR，不需要网络；需要安装对应语言的 Windows 语言包和“光学字符识别”功能
- 图标/UI 元素识别需要 `icon_detect_v3.onnx` **模型文件（本 CLI zip 不包含模型）**：
  - 将本工具发布中的 `lingo-models-<版本>.zip` 解压到 `lingo-cli.exe` 所在目录（合并出 `Models\icon_detect_v3.onnx` 及 sidecar JSON）；或
  - 放到应用数据目录 `Models\icon_detect_v3.onnx`；或
  - 使用 `--model <路径>`、环境变量 `LINGO_ICON_MODEL` 或 `settings.json` 的 `elementModelPath` 指定；或
  - 把模型放到 `%APPDATA%\LingoControl\Models\icon_detect_v3.onnx`。
- 仅 `--ocr` 模式不需要模型文件。
- 元素识别与 OCR 默认启用持久化内容缓存：元素缓存按图片像素内容（SHA-256）、模型和检测参数复用元素结果并跳过 ONNX 推理；OCR 缓存按区域像素内容（SHA-256）、几何与语言复用文本/行/词结果，保存在同一缓存根目录的 `ocr` 子目录。缓存目录默认为数据目录下 `element-cache`，可用 `--cache-dir <目录>`、`settings.json` 的 `elementCacheDirectory` 或环境变量 `LINGO_ELEMENT_CACHE_DIR` 配置；`--no-cache` 临时禁用元素与 OCR 磁盘缓存。缓存只保存结果 JSON 信息（不保存图片）；记录数量上限通过 `settings.json` 的 `elementCacheMaxFiles` 与 `ocrCacheMaxFiles`（默认各 1000，1–1000000）分别配置，超出后按最近写入时间清理旧记录。

可先运行 `lingo-cli info` 检查 OCR 语言、模型、DirectML、显示器与缓存状态。

## 命令

### `analyze <图片>` — 图片 OCR + 元素识别

```powershell
lingo-cli analyze screenshot.png
lingo-cli analyze screenshot.png --ocr --elements -o result.json
lingo-cli analyze screenshot.png --ocr
lingo-cli analyze screenshot.png --elements --no-fusion
```

默认输出全部内容（顶层 OCR + `elements` 完整对象）；`--ocr` 只输出 OCR（不需要模型）；`--elements` 只输出元素（默认融合 OCR 标签，加 `--no-fusion` 跳过融合）。

| 选项 | 说明 |
| --- | --- |
| `--ocr` | 只输出 OCR；与 `--elements` 同用时输出全部内容 |
| `--elements` | 只输出元素；与 `--ocr` 同用时输出全部内容 |
| `--no-fusion` | 仅输出元素时跳过 OCR 标签融合，需与 `--elements` 单独使用 |
| `-l, --language <tag>` | OCR 语言，如 `zh-Hans-CN`、`zh-Hant-TW`、`en-US`、`ja-JP`；省略时使用 `settings.json` 的 `ocrDefaultLanguage`/系统首选语言 |
| `--region x,y,w,h` | 只处理图片中的矩形区域；输出坐标仍是**原图绝对像素坐标** |
| `--model <path>` | 指定 `icon_detect_v3.onnx` 路径 |
| `--backend auto\|cpu\|directml` | 元素推理后端；省略时遵循设置的 `useDirectML` |
| `--confidence <0.01-0.99>` | 元素置信度阈值 |
| `--iou <0.05-0.95>` | NMS IoU 阈值 |
| `--max-detections <1-300>` | 最大元素数量 |
| `--input-size <320-1280>` | 元素检测输入尺寸，必须为 32 的倍数；密集界面推荐 `960` |
| `--cache-dir <目录>` | 元素与 OCR 缓存共用根目录（覆盖 settings.json；相对路径相对数据目录） |
| `--no-cache` | 本次运行同时禁用元素与 OCR 磁盘缓存 |
| `-o, --output <file>` | 写入 UTF-8 JSON 文件而不是标准输出 |
| `--compact` | 输出紧凑 JSON |

主要返回字段：

- `connectionId`（`cli`）、`region`（`{x,y,width,height}`）、`fullWidth`、`fullHeight`
- `text`、`hasText`
- `lines[]`、`words[]`：每条/词包含 `text`、`x/y/width/height/right/bottom/centerX/centerY`（原图绝对像素坐标）
- `lineCount`、`wordCount`、`charCount`
- `language`、`engine`（`Windows.Media.Ocr`）、`coordinateSpace`、`processing`、`cacheHit`
- `elements`（同时输出元素时）：完整元素检测结果对象：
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

直接截取当前屏幕，并发执行 OCR 与元素识别。默认输出全部内容（结构同 `analyze`，另含 `screenshot` 截屏元数据），可用 `--ocr` / `--elements` 选择输出。选项与 `analyze` 相同，另支持：

| 选项 | 说明 |
| --- | --- |
| `--screen primary\|all\|<索引>` | 截屏目标：`primary`（默认主显示器）、`all`（全部显示器虚拟桌面）或 `info` 的 `screens[].index` |
| `--fullscreen` | 截取所选屏幕目标的全屏；与 `--region` 互斥 |
| `--region x,y,w,h` | 仅截取所选屏幕目标中的指定区域；返回坐标相对该截屏图片 |
| `--save-image <文件>` | 将本次捕获的截图保存为 PNG |
| `--window-process` / `--window-title` / `--window-class` / `--window-hwnd` | 只捕获匹配的窗口区域 |
| `--window-capture screen\|print` | 窗口截图方式：`screen`（默认，屏幕区域复制）或 `print`（PrintWindow，可捕获被遮挡窗口） |

- `--fullscreen` 与 `--region` 互斥；都不指定时默认截取主显示器全屏。
- `screenshot` 字段：`selection`、`screenIndex`、`deviceName`、`x/y/width/height`、`captureMs`。
- 需要虚拟桌面坐标时，在结果坐标上加 `screenshot.x` / `screenshot.y`。
- 截屏元素识别需要模型；使用 `screenshot --ocr` 不需要模型。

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
- `virtualScreen`：虚拟桌面范围
- `elementInputSize`、`elementConfidenceThreshold`、`elementNmsIouThreshold`、`elementMaxDetections`
- `elementCacheEnabled`、`elementCacheDirectory`、`elementCacheDefaultDirectory`、`elementCacheMaxFiles`
- `ocrCacheEnabled`、`ocrCacheMaxFiles`、`ocrCacheDirectory`
- 路径非法时另含 `elementCacheError`

### `gui` — JSON 动作链 GUI 控制

所有 GUI 控制统一通过 JSON 输入，不再使用逐动作 CLI 参数；一次调用可执行包含多个动作及动态延迟范围的完整动作链。

输入方式（三选一）：

- `--file <路径>` / `-f <路径>`：从 JSON 文件读取；也可以用单个位置参数作为 JSON 文件路径
- `--json '<JSON>'`：直接传入 JSON 字符串
- `--stdin`：从标准输入读取 JSON

全局选项：`--dry-run`（只解析并返回各步骤计划，不实际执行/不等待）、`--compact`、`-o, --output <文件>`、`--allow-actions <a,b>`（动作白名单）、`--deny-actions <a,b>`（动作黑名单）、`--block-dangerous-keys`（禁止 Win 键、Alt+F4 等危险组合键）、`--timeout-ms <ms>`（整条链超时，支持 Ctrl+C 取消）。动作执行前会校验坐标是否在虚拟屏幕范围内。

顶层 JSON 结构：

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

- `stopOnError`：默认 `true`，某步失败立即停止；为 `false` 时继续执行后续步骤。
- `delayBetweenMs`（别名 `defaultDelayMs`）：默认步骤间延迟，可为毫秒整数或 `{"min":整数,"max":整数}` 随机范围。
- 每一步可选 `delayBeforeMs` / `delayAfterMs`（别名 `delayMs`）：毫秒整数或随机范围，每次执行在该范围内随机取值；单步显式配置优先于 `delayBetweenMs`。
- 每一步可选 `dryRun: true` 覆盖全局 `--dry-run`。
- 每一步可选 `expectProcess` / `expectTitle` / `expectClass` / `expectHwnd`：执行前校验前台窗口，不匹配则步骤失败（`--dry-run` 下跳过运行时校验）。
- 输出 JSON 包含：`ok`、`action: "chain"`、`dryRun`、`stepCount`、`completed`、`failed`、`stoppedEarly`、`cancelled`、`timedOut`、`elapsedMs`、`steps[]`；每个步骤包含 `index`、`action`、`ok`、`dryRun`、实际 `delayBeforeMs` / `delayAfterMs`、`elapsedMs`、动作结果字段，失败时包含 `error`。
- JSON Schema 见仓库 `docs/gui-chain.schema.json`。

支持的步骤动作（`steps[].action`）：

| action | 字段 |
| --- | --- |
| `windows` | `process`、`title`、`class`/`className`、`all`/`includeAll` |
| `focus` | 窗口选择器、`timeout`、`poll` |
| `launch` | `target`、`args`（字符串或数组）、`cwd`、`waitProcess`、`waitTitle`、`timeout`、`poll` |
| `close` / `minimize` / `maximize` / `restore` | 窗口选择器、`timeout`、`poll` |
| `window-move` / `window-resize` | 窗口选择器；`x`,`y` 或 `width`,`height` |
| `cursor` | 无字段时获取光标位置；或 `x`,`y` 移动光标 |
| `move` | `x`、`y` |
| `hover` | `x`、`y`、`durationMs` |
| `click` / `dblclick` / `rightclick` | `x`、`y`（省略用当前光标）、`button`（`left`/`right`/`middle`）、`count`、`modifiers`（字符串或数组，如 `["Ctrl","Shift"]`）、`holdMs` |
| `mousedown` / `mouseup` | 可选 `x`、`y`、`button` |
| `drag` | `from`/`to`（`{x,y}`、`[x,y]` 或 `"x,y"`）或 `x1`/`y1`/`x2`/`y2`；`button`、`modifiers`、`durationMs`、`holdMs` |
| `scroll` | `delta`（正数向上/右，负数向下/左）、`horizontal`、可选 `x`/`y` |
| `type` | `text` / `textFile`（或 `file`） / `base64` 三选一；`intervalMs` |
| `key` | `keys`（如 `Ctrl+V`）、`repeat`、`holdMs` |
| `keydown` / `keyup` | `keys` |
| `clipboard` | 默认读取；`operation` 可显式指定 `get`/`clear`/`setText`/`setFiles`；`clear`、`setText`/`text`/`textFile`/`base64`、`setFile` 或 `setFiles` 数组 |
| `paste` | 可选 `text`/`textFile`/`file`/`base64` 先设置文本，或 `files` 数组先设置文件列表；不提供则直接发送 Ctrl+V |
| `wait` | `ms` |
| `wait-for` | 窗口选择器或 `text` / `elementLabel` 至少一个；`gone` 等待消失、`timeout`（默认 10000）、`poll`（默认 500）、`screen`、`region`、`language`、`model`、`backend`、`inputSize`、`confidence`、`iou`、`maxDetections` |
| `screenshot` | `screen`、`region`、`fullscreen`、窗口选择器、`windowCapture`（`screen`/`print`）、`savePath`/`saveImage` |
| `ocr` | `language`、`screen`、`region`、窗口选择器、`savePath`、`noCache` |
| `find-text` | `query`、`matchMode`（`contains`/`exact`/`regex`）、`ignoreCase`、`maxResults`、`language`、`screen`、`region`、窗口选择器、`savePath`、`noCache` |
| `elements` | 可选过滤 `label`/`text`/`type`、`fusion`/`noFusion`、`screen`、`region`、窗口选择器、`model`、`backend`、`inputSize`、`confidence`、`iou`、`maxDetections`、`savePath`、`noCache` |
| `find-element` | 至少一个 `label`/`text`/`type`，其余字段同 `elements` |

窗口选择器字段：`process`、`title`、`class`/`className`、`hwnd`（十进制或 `0x` 十六进制）。

视觉类动作（`screenshot`/`ocr`/`find-text`/`elements`/`find-element`）指定窗口选择器时截取该窗口，否则截取 `screen`（默认 `primary`）及可选 `region`。返回的 OCR/元素坐标包含 `originX`/`originY`（截屏原点）以及 `screenX`/`screenY`/`screenCenterX`/`screenCenterY`，可直接作为 `click`/`move` 的屏幕坐标使用。

```powershell
lingo-cli gui --file actions.json
lingo-cli gui --file actions.json --dry-run --compact
lingo-cli gui --json '{"steps":[{"action":"cursor"}]}'
Get-Content actions.json -Raw | lingo-cli gui --stdin
```

#### 全动作示例

以下示例覆盖当前支持的全部 32 个动作。它们按类别拆分，便于按需组合；有副作用的操作可先用 `--dry-run` 预演。

**窗口管理**

```json
{
  "stopOnError": true,
  "steps": [
    { "action": "windows", "process": "Weixin", "title": "微信", "class": "Qt514", "all": false },
    { "action": "focus", "process": "Weixin", "title": "微信", "className": "Qt514QWindowIcon", "timeout": 5000, "poll": 100 },
    { "action": "focus", "hwnd": "0x4F1A2C", "timeout": 3000 },
    { "action": "launch", "target": "notepad.exe", "args": ["D:\\notes.txt"], "cwd": "D:\\", "waitProcess": "notepad", "waitTitle": "notes.txt", "timeout": 5000, "poll": 100 },
    { "action": "window-move", "process": "notepad", "x": 100, "y": 100, "timeout": 3000 },
    { "action": "window-resize", "process": "notepad", "width": 900, "height": 600, "timeout": 3000 },
    { "action": "minimize", "process": "notepad", "timeout": 3000 },
    { "action": "maximize", "process": "notepad", "timeout": 3000 },
    { "action": "restore", "process": "notepad", "timeout": 3000 },
    { "action": "close", "process": "notepad", "timeout": 3000 }
  ]
}
```

**鼠标、拖拽与滚动**

```json
{
  "steps": [
    { "action": "cursor" },
    { "action": "cursor", "x": 100, "y": 200 },
    { "action": "move", "x": 120, "y": 220 },
    { "action": "hover", "x": 120, "y": 220, "durationMs": 300 },
    { "action": "click", "x": 120, "y": 220, "button": "left", "count": 1, "modifiers": ["Ctrl"], "holdMs": 50 },
    { "action": "dblclick", "x": 120, "y": 220, "button": "left" },
    { "action": "rightclick", "x": 120, "y": 220 },
    { "action": "mousedown", "x": 120, "y": 220, "button": "left" },
    { "action": "mouseup", "x": 120, "y": 220, "button": "left" },
    { "action": "drag", "from": { "x": 100, "y": 200 }, "to": { "x": 400, "y": 300 }, "button": "left", "modifiers": ["Shift"], "durationMs": 500, "holdMs": 100 },
    { "action": "drag", "x1": 100, "y1": 200, "x2": 400, "y2": 300, "durationMs": 400 },
    { "action": "scroll", "x": 500, "y": 400, "delta": 5, "horizontal": false },
    { "action": "scroll", "x": 500, "y": 400, "delta": -3, "horizontal": true }
  ]
}
```

**键盘输入**

```json
{
  "steps": [
    { "action": "type", "text": "hello 世界", "intervalMs": 10 },
    { "action": "type", "textFile": "C:\\temp\\text.txt", "intervalMs": 8 },
    { "action": "type", "base64": "aGVsbG8=" },
    { "action": "key", "keys": "Ctrl+V", "repeat": 1, "holdMs": 20 },
    { "action": "keydown", "keys": "Shift" },
    { "action": "keyup", "keys": "Shift" }
  ]
}
```

**剪贴板与粘贴**

```json
{
  "steps": [
    { "action": "clipboard" },
    { "action": "clipboard", "operation": "get" },
    { "action": "clipboard", "operation": "setText", "setText": "hello" },
    { "action": "clipboard", "setText": "hello" },
    { "action": "clipboard", "textFile": "C:\\temp\\text.txt" },
    { "action": "clipboard", "base64": "aGVsbG8=" },
    { "action": "clipboard", "operation": "setFiles", "setFiles": ["D:\\file1.txt", "D:\\file2.txt"] },
    { "action": "clipboard", "setFile": "D:\\file.txt" },
    { "action": "clipboard", "clear": true },
    { "action": "paste" },
    { "action": "paste", "text": "hello" },
    { "action": "paste", "textFile": "C:\\temp\\text.txt" },
    { "action": "paste", "files": ["D:\\file.txt"] }
  ]
}
```

**等待与条件**

```json
{
  "steps": [
    { "action": "wait", "ms": 200 },
    { "action": "wait-for", "process": "Weixin", "title": "选择文件", "timeout": 5000, "poll": 200 },
    { "action": "wait-for", "text": "发送成功", "language": "zh-Hans-CN", "timeout": 10000 },
    { "action": "wait-for", "elementLabel": "发送", "model": ".\\Models\\icon_detect_v3.onnx", "backend": "cpu", "inputSize": 960, "confidence": 0.25, "iou": 0.45, "maxDetections": 100, "timeout": 10000 },
    { "action": "wait-for", "process": "Weixin", "title": "选择文件", "gone": true, "timeout": 5000 },
    { "action": "wait-for", "text": "处理中", "gone": true, "screen": "primary", "region": { "x": 0, "y": 0, "width": 800, "height": 600 }, "timeout": 10000 }
  ]
}
```

**截图与识别**

```json
{
  "steps": [
    { "action": "screenshot" },
    { "action": "screenshot", "savePath": "C:\\temp\\screen.png", "region": { "x": 0, "y": 0, "width": 1280, "height": 720 } },
    { "action": "screenshot", "process": "Weixin", "windowCapture": "print", "savePath": "C:\\temp\\wechat.png" },
    { "action": "ocr", "language": "zh-Hans-CN", "region": { "x": 0, "y": 0, "width": 800, "height": 600 } },
    { "action": "ocr", "process": "Weixin", "language": "zh-Hans-CN", "savePath": "C:\\temp\\wechat-ocr.png" },
    { "action": "find-text", "query": "发送", "matchMode": "contains", "ignoreCase": true, "maxResults": 10, "language": "zh-Hans-CN" },
    { "action": "find-text", "query": "^错误[:：].*", "matchMode": "regex", "ignoreCase": false, "region": { "x": 0, "y": 0, "width": 1280, "height": 720 } },
    { "action": "elements", "fusion": true, "inputSize": 960, "confidence": 0.25, "iou": 0.45, "maxDetections": 100 },
    { "action": "elements", "fusion": false, "process": "Weixin", "backend": "cpu", "inputSize": 640 },
    { "action": "find-element", "label": "发送", "model": ".\\Models\\icon_detect_v3.onnx", "backend": "cpu", "inputSize": 960, "confidence": 0.25, "iou": 0.45, "maxDetections": 100 }
  ]
}
```

动作链之间可使用延迟范围：

```json
{
  "delayBetweenMs": { "min": 100, "max": 300 },
  "steps": [
    { "action": "move", "x": 100, "y": 200, "delayBeforeMs": 50 },
    { "action": "click", "x": 100, "y": 200, "delayAfterMs": { "min": 200, "max": 500 } },
    { "action": "wait", "ms": 100 }
  ]
}
```

### 全局选项

```powershell
lingo-cli --data-dir <目录> <命令> ...
lingo-cli --help
lingo-cli --version
```

- `--data-dir`：使用指定数据目录（用于读取其中的 `settings.json`、查找 `Models` 文件夹）；不指定时使用 `%APPDATA%\LingoControl`。
- 标准输出只输出 JSON（结果或错误文本输出到 stderr）；退出码：`0` 成功，`1` 执行/文件/模型/OCR 错误，`2` 参数用法错误。

## 推荐 Agent 工作流

1. 确认输入是一张本地可读图片，或直接使用 `screenshot` 命令截屏。
2. 不确定环境时先执行 `lingo-cli info`，检查 `ocrLanguages`、`modelAvailable` 与 `screens[]`。
3. 需要全部内容时执行 `lingo-cli analyze <image> --output <result.json>`，或直接截屏 `lingo-cli screenshot --output <result.json>`；只需 OCR 加 `--ocr`，只需元素加 `--elements`。
4. 解析 JSON：
   - OCR 定位文字：使用 `lines[].centerX/centerY` 或 `words[].centerX/centerY`。
   - 点击按钮/图标：使用 `elements[].centerX/centerY`（合并输出时为 `elements.elements[]`）；`label` 为融合后的按钮文字或附近图标标签。
   - 如果指定了 `--region x,y,w,h`，所有返回坐标仍是**原图/截屏图片坐标**，不要把区域偏移重复相加。
   - 截屏结果坐标相对所选截屏图片；如需虚拟桌面坐标，加上 `screenshot.x` / `screenshot.y`。
5. **执行动作链**：LLM 根据目标生成 JSON 动作链，写入 `actions.json` 后执行 `lingo-cli gui --file actions.json --output result.json`；可先加 `--dry-run` 预演。动作链中可包含 `focus`、`click`、`type`、`key`、`wait-for`、`screenshot`、`ocr`、`find-text`、`elements`、`find-element` 等步骤，并用 `delayBetweenMs` / `delayBeforeMs` / `delayAfterMs` 的 `{min,max}` 配置随机延迟。`find-text` / `find-element` 返回的 `screenCenterX` / `screenCenterY` 可直接用于后续 `click`。
6. 检查动作链返回的 `steps[].ok`、`steps[].error` 和 `ok` 字段；完成后再次执行 `screenshot` 验证界面变化，并继续下一轮决策。
7. 如果 `elements` 返回 `backend=cpu` 且 `requestedBackend=directml`、`backendFallback=true`，说明 DirectML 初始化失败并已回退 CPU；可改用 `--backend cpu` 消除重试，或检查显卡/驱动/运行时。

## 示例：识别后生成并执行 GUI 动作链

```powershell
# 1. 先识别当前屏幕，获取 OCR 与元素坐标
lingo-cli screenshot --ocr --elements --language zh-Hans-CN --input-size 960 --output screen.json

# 2. 大模型读取 screen.json，生成动作链 actions.json 后预演并执行
lingo-cli gui --file actions.json --dry-run --compact
lingo-cli gui --file actions.json --output result.json
```

`actions.json` 示例（等待界面元素出现后点击、输入并回车，步骤间随机延迟 100–300ms）：

```json
{
  "stopOnError": true,
  "delayBetweenMs": { "min": 100, "max": 300 },
  "steps": [
    { "action": "focus", "process": "Weixin", "timeout": 5000 },
    { "action": "wait-for", "process": "Weixin", "text": "文件传输助手", "timeout": 5000 },
    { "action": "click", "x": 556, "y": 606, "delayBeforeMs": { "min": 100, "max": 300 } },
    { "action": "type", "text": "hello" },
    { "action": "key", "keys": "Enter", "delayAfterMs": { "min": 200, "max": 500 } }
  ]
}
```

## 常见问题

- **模型缺失**：`lingo-cli` 的 zip 不包含模型。将本工具的 `lingo-models-<版本>.zip` 解压到同一目录，或使用 `--model` 指向 `icon_detect_v3.onnx`；`--ocr` 模式不受影响。
- **OCR 语言不可用**：运行 `lingo-cli info` 查看 `ocrLanguages[]`；在 Windows 设置 → 时间和语言 → 语言和区域安装对应语言及“光学字符识别”功能，或省略 `--language` 使用系统默认。
- **元素识别很慢/内存占用高**：降低 `--input-size`（如 `640`）或使用区域 `--region`；高分辨率桌面推荐 `--input-size 960` 与 DirectML。相同图片重复识别会命中磁盘内容缓存（`cacheHit: true`，跳过 ONNX 推理）；可用 `--cache-dir` 指定缓存目录，或 `settings.json` 的 `elementCacheEnabled`/`elementCacheDirectory` 与 `LINGO_ELEMENT_CACHE_DIR` 配置。缓存键包含模型与全部检测参数，修改参数或模型会自动重新识别。
- **图片格式**：支持 PNG/JPEG/BMP/GIF/TIFF；最大 200,000,000 像素；输出 UTF-8 JSON。
- **截屏失败/黑屏**：请在已登录的交互式桌面会话中运行；锁屏或服务会话可能无法截取屏幕。多显示器可通过 `lingo-cli info` 查看 `screens[]` 后使用 `--screen <索引|all>`。
- **模型许可**：`icon_detect_v3` 来自 Microsoft OmniParser v2，MIT License；许可文本随模型包提供。

