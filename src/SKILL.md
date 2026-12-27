---
name: lingo-cli
description: Standalone Windows CLI for local-image or live-screenshot OCR (Windows.Media.Ocr), icon/UI element detection (OmniParser icon_detect_v3 via ONNX Runtime), and unified JSON action-chain control (screenshot, ocr, find-text, elements, find-element, analyze, info, window focus, mouse, keyboard, clipboard, wait-for). Use when a task needs OCR text with boxes, actionable UI element boxes/centers/labels, or executing a sequence of visual recognition and GUI actions in one CLI call.
---

# lingo-cli

Windows 本地视觉感知与 GUI 自动化 CLI。所有能力统一通过**一个 JSON 动作链**执行：输入单个 JSON 文件，或通过标准输入传入 JSON。

> 本说明同样适用于 MCP 服务 `lingo-mcp.exe`：MCP 工具 `lingo_run_chain` 的 `arguments` 就是下文的同一个 JSON 动作链根对象，返回内容与 CLI 标准输出一致。MCP 安装、认证与 HTTP 接口见 `README.md` 的「MCP 服务（lingo-mcp）」章节。

## 环境要求

- Windows 10/11 x64
- .NET 10 Desktop Runtime 与 ASP.NET Core Runtime（框架依赖发布）
- OCR 使用 Windows 内置 OCR，需要安装对应语言的 Windows 语言包与“光学字符识别”功能
- 元素检测需要 `icon_detect_v3.onnx` 模型（默认查找 `Models\icon_detect_v3.onnx`，或用 JSON `model` / 环境变量 `LINGO_ICON_MODEL` 指定）
- 请在已登录的交互式桌面会话中运行截屏/GUI 动作
- 仅 OCR / 文字查找不需要模型

## 调用方式

```powershell
# 单个 JSON 文件
lingo-cli actions.json

# 从标准输入读取 JSON（无参数）
Get-Content actions.json -Raw | lingo-cli

# 信息
lingo-cli --help
lingo-cli --version
```

- `--help` / `--version` 是仅有的两个信息参数；其他输入均为动作链 JSON。
- 退出码：`0` 成功；`1` 执行/文件/模型/OCR 错误；`2` JSON 格式或用法错误。
- 标准输出为 JSON（错误文本输出到 stderr）；设置顶层 `output` 可将最终结果写入文件。

## 顶层 JSON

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
    { "action": "info" }
  ]
}
```

- `steps` 必填，非空数组，最多 1000 步。
- `dryRun`（顶层或单步）：只校验并返回计划，不执行截图/OCR/元素检测/输入/等待。
- `stopOnError`：默认 `true`，某步失败立即停止；`false` 继续执行后续步骤。
- `delayBetweenMs`（别名 `defaultDelayMs`）：步骤间默认延迟，整数毫秒或 `{"min":x,"max":y}` 随机范围。
- 每步可选 `delayBeforeMs` / `delayAfterMs`（别名 `delayMs`）。
- `timeoutMs`：整条链超时；支持 Ctrl+C 取消，输出 `cancelled` / `timedOut`。
- `allowActions` / `denyActions`：字符串数组或逗号分隔字符串。
- `blockDangerousKeys`：禁止 Win 键、Alt+F4 等危险组合键。
- `dataDir` / `language` / `model` / `cacheDir` / `noCache` / `backend` / `inputSize` / `confidence` / `iou` / `maxDetections` 作为全局默认值，步骤内同名字段可覆盖。
- 每步可选 `expectProcess` / `expectTitle` / `expectClass` / `expectHwnd`：执行前校验前台窗口，不匹配则步骤失败（dry-run 下跳过）。
- 输出 JSON：`ok`、`action:"chain"`、`dryRun`、`stepCount`、`completed`、`failed`、`stoppedEarly`、`cancelled`、`timedOut`、`elapsedMs`、`steps[]`；每步含 `index`、`action`、`ok`、`dryRun`、实际延迟、`elapsedMs` 与动作结果，失败含 `error`。
- JSON Schema：`docs/gui-chain.schema.json`。

## 支持的动作

| action | 字段 |
| --- | --- |
| `windows` | `process`、`title`、`class`/`className`、`all`/`includeAll` |
| `focus` | 窗口选择器、`timeout`、`poll` |
| `launch` | `target`（支持 `winword.exe` 等程序名，按 App Paths/PATH/Windows 目录解析，也支持完整路径）、`args`（字符串或数组）、`cwd`、`waitProcess`、`waitTitle`、`focus`（默认 `true`，等待到窗口后自动前台聚焦）、`timeout`、`poll` |
| `close` / `minimize` / `maximize` / `restore` | 窗口选择器、`timeout`、`poll` |
| `window-move` / `window-resize` | 窗口选择器；`x`,`y` 或 `width`,`height` |
| `cursor` | 无字段获取光标位置；或 `x`,`y` 移动光标 |
| `move` | `x`、`y` |
| `hover` | `x`、`y`、`durationMs` |
| `click` / `dblclick` / `rightclick` | `x`、`y`（省略用当前光标）、`button`、`count`、`modifiers`、`holdMs` |
| `mousedown` / `mouseup` | 可选 `x`、`y`、`button` |
| `drag` | `from`/`to` 或 `x1`/`y1`/`x2`/`y2`；`button`、`modifiers`、`durationMs`、`holdMs` |
| `scroll` | `delta`（正数向上/右，负数向下/左）、`horizontal`、可选 `x`/`y` |
| `type` | `text` / `textFile`（或 `file`） / `base64` 三选一；`intervalMs` |
| `key` | `keys`（如 `Ctrl+V`）、`repeat`、`holdMs` |
| `keydown` / `keyup` | `keys` |
| `clipboard` | 默认读取；`operation` 可显式指定 `get`/`clear`/`setText`/`setFiles`；`clear`、`setText`/`text`/`textFile`/`base64`、`setFile` 或 `setFiles` 数组 |
| `paste` | 可选 `text`/`textFile`/`file`/`base64` 先设置文本，或 `files` 数组先设置文件列表；不提供则直接发送 Ctrl+V |
| `wait` | `ms` |
| `wait-for` | 窗口选择器或 `text` / `elementLabel` 至少一个；`gone`、`timeout`（默认 10000）、`poll`（默认 500）、`screen`、`region`、`language`、`model`、`backend`、`inputSize`、`confidence`、`iou`、`maxDetections` |
| `screenshot` | `screen`、`region`、`fullscreen`、窗口选择器、`windowCapture`（`screen`/`print`）、`savePath`/`saveImage` |
| `ocr` | `image`（本地图片）或 `screen`/`region`/窗口选择器、`language`、`savePath`、`noCache`、`cacheDir` |
| `find-text` | `query`、`matchMode`（`contains`/`exact`/`regex`）、`ignoreCase`、`maxResults`、`language`、`image`/`screen`/`region`/窗口选择器、`savePath`、`noCache` |
| `elements` | 可选过滤 `label`/`text`/`type`、`fusion`/`noFusion`、`image`/`screen`/`region`/窗口选择器、`model`、`backend`、`inputSize`、`confidence`、`iou`、`maxDetections`、`savePath`、`noCache` |
| `find-element` | 至少一个 `label`/`text`/`type`，其余字段同 `elements` |
| `analyze` | 综合识别：`image` 或 `screen`/`region`/窗口选择器；`ocr`/`elements`/`fusion`/`noFusion`，其余同 OCR/元素检测；都不指定时默认 OCR + 融合元素 |
| `info` | 无字段；返回版本、OCR 语言、显示器、虚拟桌面、模型与缓存状态 |

窗口选择器字段：`process`、`title`、`class`/`className`、`hwnd`（十进制或 `0x` 十六进制）。

## 视觉动作与坐标

- 视觉动作：`screenshot`、`ocr`、`find-text`、`elements`、`find-element`、`analyze`。
- 指定窗口选择器时截取该窗口；否则截取 `screen`（默认 `primary`）及可选 `region`；`ocr`/`find-text`/`elements`/`find-element`/`analyze` 支持 `image` 分析本地图片（`image` 不能与窗口选择器或 `fullscreen` 同时使用）。
- `screenshot` 只截取屏幕/窗口，不支持 `image`。
- `fullscreen` 与 `region` 互斥；窗口截图 `windowCapture: "print"` 可捕获被遮挡窗口。
- 返回的 OCR/元素坐标包含 `originX`/`originY`（截屏原点）以及 `screenX`/`screenY`/`screenRight`/`screenBottom`/`screenCenterX`/`screenCenterY`，可直接作为 `click`/`move` 的屏幕坐标。
- `find-text` 返回 `matches[]`，每项含 `text`、`lineText` 与坐标；`find-element` 返回 `matches[]`，每项为元素对象。
- `analyze` 默认返回 OCR 字段和嵌套 `elements` 对象；`ocr:true` 只返回 OCR，`elements:true` 只返回元素；`fusion:false`/`noFusion:true` 跳过 OCR 标签融合。
- 坐标动作执行前会校验是否位于虚拟屏幕范围内。

## 全动作示例

以下示例覆盖全部 34 个动作；有副作用的操作可先用顶层或单步 `dryRun: true` 预演。

### 环境与识别

```json
{
  "language": "zh-Hans-CN",
  "model": "D:\\LingoCLI\\Models\\icon_detect_v3.onnx",
  "backend": "cpu",
  "inputSize": 960,
  "steps": [
    { "action": "info" },
    { "action": "screenshot" },
    { "action": "screenshot", "savePath": "C:\\temp\\screen.png", "region": { "x": 0, "y": 0, "width": 1280, "height": 720 } },
    { "action": "screenshot", "process": "Weixin", "windowCapture": "print", "savePath": "C:\\temp\\wechat.png" },
    { "action": "ocr", "image": "C:\\temp\\screen.png", "language": "zh-Hans-CN", "noCache": true },
    { "action": "ocr", "process": "Weixin", "language": "zh-Hans-CN", "savePath": "C:\\temp\\wechat-ocr.png" },
    { "action": "find-text", "query": "发送", "matchMode": "contains", "ignoreCase": true, "maxResults": 10, "language": "zh-Hans-CN" },
    { "action": "find-text", "query": "^错误[:：].*", "matchMode": "regex", "ignoreCase": false, "region": { "x": 0, "y": 0, "width": 1280, "height": 720 } },
    { "action": "elements", "fusion": true, "inputSize": 960, "confidence": 0.25, "iou": 0.45, "maxDetections": 100 },
    { "action": "elements", "fusion": false, "process": "Weixin", "backend": "cpu", "inputSize": 640 },
    { "action": "find-element", "label": "发送", "model": "D:\\LingoCLI\\Models\\icon_detect_v3.onnx", "backend": "cpu", "inputSize": 960 },
    { "action": "analyze", "image": "C:\\temp\\screen.png" },
    { "action": "analyze", "ocr": true, "elements": true, "region": { "x": 0, "y": 0, "width": 1280, "height": 720 } },
    { "action": "analyze", "elements": true, "fusion": false, "process": "Weixin" }
  ]
}
```

### 窗口管理

```json
{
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

### 鼠标、拖拽与滚动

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
    { "action": "scroll", "x": 500, "y": 400, "delta": 5, "horizontal": false }
  ]
}
```

### 键盘输入

```json
{
  "steps": [
    { "action": "type", "text": "hello 世界", "intervalMs": 10 },
    { "action": "type", "textFile": "C:\\temp\\text.txt", "intervalMs": 8 },
    { "action": "key", "keys": "Ctrl+V", "repeat": 1, "holdMs": 20 },
    { "action": "keydown", "keys": "Shift" },
    { "action": "keyup", "keys": "Shift" }
  ]
}
```

### 剪贴板与粘贴

```json
{
  "steps": [
    { "action": "clipboard" },
    { "action": "clipboard", "operation": "get" },
    { "action": "clipboard", "setText": "hello" },
    { "action": "clipboard", "operation": "setFiles", "setFiles": ["D:\\file1.txt", "D:\\file2.txt"] },
    { "action": "clipboard", "clear": true },
    { "action": "paste" },
    { "action": "paste", "text": "hello" },
    { "action": "paste", "files": ["D:\\file.txt"] }
  ]
}
```

### 等待、延迟与条件

```json
{
  "stopOnError": true,
  "delayBetweenMs": { "min": 100, "max": 300 },
  "steps": [
    { "action": "wait", "ms": 200 },
    { "action": "wait-for", "process": "Weixin", "title": "选择文件", "timeout": 5000, "poll": 200 },
    { "action": "wait-for", "text": "发送成功", "language": "zh-Hans-CN", "timeout": 10000 },
    { "action": "wait-for", "elementLabel": "发送", "model": "D:\\Models\\icon_detect_v3.onnx", "backend": "cpu", "inputSize": 960, "timeout": 10000 },
    { "action": "wait-for", "process": "Weixin", "title": "选择文件", "gone": true, "timeout": 5000 }
  ]
}
```

## 推荐 Agent 工作流

1. 不确定环境时先执行 `info` 动作，读取 `ocrLanguages`、`modelAvailable`、`screens[]`。
2. 感知界面时直接用 `analyze` / `ocr` / `elements` / `find-text` / `find-element` / `screenshot`；实时截屏用 `screen`/`region`/窗口选择器，本地图片用 `image`。
3. 解析步骤结果：OCR 定位用 `lines[].centerX/centerY` 或 `words[].centerX/centerY`；元素定位用 `elements[].centerX/centerY`；`find-text`/`find-element` 返回的 `screenCenterX/screenCenterY` 可直接用于 `click`。
4. 将识别、决策与后续操作合并在同一动作链一次执行；有副作用时先用 `dryRun: true` 预演。
5. 检查 `ok`、`steps[].ok`、`steps[].error`；可用后续 `screenshot`/`analyze` 动作验证界面变化。

## 完整示例：识别后在同一动作链中操作

```json
{
  "compact": true,
  "language": "zh-Hans-CN",
  "model": "D:\\LingoCLI\\Models\\icon_detect_v3.onnx",
  "backend": "cpu",
  "inputSize": 960,
  "steps": [
    { "action": "focus", "process": "Weixin", "timeout": 5000 },
    { "action": "find-element", "label": "文件传输助手", "timeout": 2000 },
    { "action": "ocr", "process": "Weixin", "noCache": true },
    { "action": "click", "x": 556, "y": 606, "delayBeforeMs": { "min": 100, "max": 300 } },
    { "action": "type", "text": "hello", "delayAfterMs": { "min": 200, "max": 600 } },
    { "action": "key", "keys": "Enter" },
    { "action": "screenshot", "savePath": "C:\\temp\\after.png" }
  ]
}
```

## 常见问题

- **模型缺失**：将模型包解压到 `lingo-cli.exe` 同级形成 `Models\icon_detect_v3.onnx`，或在 JSON 中用 `model` / `LINGO_ICON_MODEL` / `settings.json` 的 `elementModelPath` 指定。
- **OCR 语言不可用**：用 `info` 动作查看 `ocrLanguages[]`，在 Windows 设置中安装对应语言及“光学字符识别”功能。
- **元素识别慢/内存高**：降低 `inputSize`（如 640）或使用 `region`；高分辨率推荐 960 与 DirectML；重复识别会命中缓存（`cacheHit: true`），可用 `cacheDir` 或 `noCache: true` 控制。
- **截屏失败/黑屏或鼠标键盘无反应**：请确认处于已解锁的交互式桌面会话；锁屏/安全桌面（`LockApp` / `LogonUI`）会阻止模拟输入，`info` 返回 `secureDesktop: true` 与 `foregroundWindow`，`focus`/`click`/`type`/`key` 会返回明确错误。用 `launch` 打开界面时建议指定 `waitProcess`/`waitTitle`，默认会自动聚焦等待到的窗口（`focus: false` 可关闭）。
- **点击位置不对**：如果是窗口截图/区域识别结果，使用 `screenCenterX`/`screenCenterY`（或 `centerX` + `originX`）作为 `click` 坐标；仅使用窗口内相对坐标会点到别处。
- **坐标用法**：截屏/窗口/区域结果坐标可结合 `originX`/`originY` 或直接使用 `screenCenterX`/`screenCenterY` 作为 `click` 坐标。
