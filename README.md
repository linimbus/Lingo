# lingo-cli

`lingo-cli.exe` 是面向 **LLM 驱动 GUI 自动操作** 的本地视觉感知命令行工具。所有能力统一通过一个 JSON 动作链输入完成：一次调用可以连续执行截屏、OCR、文字/元素查找、本地图片分析、窗口控制、鼠标键盘、剪贴板与条件等待，无需反复调用命令或记忆大量命令行参数。

核心能力：

1. **统一 JSON 入口**：`lingo-cli actions.json` 或 `Get-Content actions.json -Raw | lingo-cli`，所有配置与参数都在 JSON 中。
2. **OCR 文字识别**：基于 Windows 原生 `Windows.Media.Ocr`，返回全文、行/词文本、边界框和中心坐标。
3. **UI 元素识别**：基于 ONNX Runtime 与 OmniParser `icon_detect_v3`，检测图标、按钮等可交互元素，并融合 OCR 文字生成可读标签。
4. **截图与视觉定位**：支持主屏、全部显示器虚拟桌面、区域、窗口（含 PrintWindow）截图、PNG 保存、屏幕/图片 OCR 与元素定位。
5. **GUI 动作链控制**：窗口、鼠标、键盘、剪贴板、等待条件与视觉识别可在同一条链中连续执行，支持随机延迟和逐步结果。

它完全在本地运行，不依赖网络或云端视觉 API；结果以 UTF-8 JSON 输出到标准输出或通过根字段 `output` 写入文件。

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

## 动作列表

| action | 字段 |
| --- | --- |
| `windows` | `process`、`title`、`class`/`className`、`all`/`includeAll` |
| `focus` | 窗口选择器、`timeout`、`poll` |
| `launch` | `target`、`args`、`cwd`、`waitProcess`、`waitTitle`、`focus`（默认 `true`，等待到窗口后自动前台聚焦）、`timeout`、`poll` |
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
| `ocr` | `image`（本地图片）或 `screen`/`region`/窗口选择器、`language`、`savePath`、`noCache` |
| `find-text` | `query`、`matchMode`（`contains`/`exact`/`regex`）、`ignoreCase`、`maxResults`、`language`、`image`/`screen`/`region`/窗口选择器、`savePath`、`noCache` |
| `elements` | 可选过滤 `label`/`text`/`type`、`fusion`/`noFusion`、`image`/`screen`/`region`/窗口选择器、`model`、`backend`、`inputSize`、`confidence`、`iou`、`maxDetections`、`savePath`、`noCache` |
| `find-element` | 至少一个 `label`/`text`/`type`，其余字段同 `elements` |
| `analyze` | 综合识别：`image` 或 `screen`/`region`/窗口选择器、`ocr`/`elements`/`fusion`/`noFusion`，其余同 OCR/元素检测；默认返回 OCR + 融合元素 |
| `info` | 返回版本、OCR 语言、显示器、虚拟桌面、模型与缓存状态 |

窗口选择器字段：`process`、`title`、`class`/`className`、`hwnd`（十进制或 `0x` 十六进制）。

视觉类动作（`screenshot`/`ocr`/`find-text`/`elements`/`find-element`/`analyze`）指定窗口选择器时截取该窗口，否则截取 `screen`（默认 `primary`）及可选 `region`；`ocr`/`find-text`/`elements`/`find-element`/`analyze` 支持 `image` 分析本地图片。返回的 OCR/元素坐标包含 `originX`/`originY`（截屏原点）以及 `screenX`/`screenY`/`screenCenterX`/`screenCenterY`，可直接作为 `click`/`move` 的屏幕坐标使用。`screenshot` 仅用于截取屏幕/窗口，不支持 `image`。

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
│  ├─ Program.Help.cs            # 帮助文本
│  ├─ App/                       # 设置、路径与日志
│  ├─ Core/                      # OCR、元素检测、截屏、模型与数据结构
│  ├─ SKILL.md                   # Agent 技能说明（随 CLI zip 发布）
│  └─ Lingo.csproj
├─ docs/gui-chain.schema.json    # 统一动作链 JSON Schema
├─ models/                       # 模型源文件（打包为独立模型 zip）
├─ scripts/publish-cli.ps1       # 同时打包 CLI zip 与模型 zip
├─ tests/run-tests.ps1           # CLI 契约与能力测试
├─ publish.cmd                   # 一键发布入口
└─ publish/                      # 发布输出（CLI zip、模型 zip 与 .sha256）
```

## 环境要求

- Windows 10/11 x64
- .NET 10 Desktop Runtime 与 ASP.NET Core Runtime（框架依赖发布）
- OCR 使用 Windows 内置 OCR，不需要网络；需要安装对应语言的 Windows 语言包与“光学字符识别”功能
- 图标/UI 元素识别需要 `icon_detect_v3.onnx` 模型文件（CLI zip 不包含模型）
- 仅 OCR 动作（`ocr`、`find-text`，或 `analyze` 仅 `ocr:true`）不需要模型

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

- JSON 顶层或步骤字段 `model`
- 环境变量 `LINGO_ICON_MODEL`
- `settings.json` 的 `elementModelPath`
- 放到应用数据目录：`%APPDATA%\LingoControl\Models\icon_detect_v3.onnx`

## 部署步骤

以下以发布包 `1.2.2`、部署目录 `D:\LingoCLI` 为例：

1. 从 GitHub Release 下载 `lingo-cli-<版本>.zip` 和 `lingo-models-<版本>.zip`。
2. 解压 CLI zip。CLI zip 内包含一个顶层目录 `lingo-cli-<版本>\`，确保最终的 `lingo-cli.exe`、`SKILL.md` 等文件位于部署目录中：

```powershell
New-Item -ItemType Directory -Force D:\LingoCLI | Out-Null
Expand-Archive .\lingo-cli-1.2.2.zip -DestinationPath D:\LingoCLI -Force
Move-Item D:\LingoCLI\lingo-cli-1.2.2\* D:\LingoCLI -Force
Remove-Item D:\LingoCLI\lingo-cli-1.2.2 -Recurse -Force
```

3. 将模型包解压到 `SKILL.md`（以及 `lingo-cli.exe`）所在的目录。模型包内自带 `Models\` 顶层目录，解压后应得到 `Models\icon_detect_v3.onnx`：

```powershell
Expand-Archive .\lingo-models-1.2.2.zip -DestinationPath D:\LingoCLI -Force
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
- 环境变量 `LINGO_ELEMENT_CACHE_DIR` 可覆盖缓存目录，`LINGO_ICON_MODEL` 可覆盖模型路径；JSON 的 `cacheDir` / `model` / `noCache` 仅作用于本次动作链。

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

默认生成 `publish\lingo-cli-<版本>.zip`、`.sha256`、`lingo-models-<版本>.zip`、`.sha256`。CLI zip 含 `lingo-cli.exe`、.NET 运行库、ONNX Runtime 原生库与 `SKILL.md`，不包含模型文件；模型包根目录为 `Models\`。

## 推荐 LLM Agent 工作流

1. 不确定环境时先运行包含 `{ "action": "info" }` 的动作链，检查 `ocrLanguages`、`modelAvailable` 与 `screens[]`。
2. 需要感知界面时，在动作链中使用 `screenshot`、`ocr`、`find-text`、`elements`、`find-element` 或 `analyze`；本地图片使用 `image` 字段，实时截屏使用 `screen`/`region`/窗口选择器。
3. 解析步骤结果：OCR 定位用 `lines[].centerX/centerY` 或 `words[].centerX/centerY`；元素定位用 `elements[].centerX/centerY` 或 `elements[].screenCenterX/screenCenterY`；`find-text` / `find-element` 返回的 `screenCenterX/screenCenterY` 可直接用于后续 `click`。
4. 将识别、决策与操作合并为一条动作链一次执行；可先用顶层 `dryRun: true` 预演，再正常执行。
5. 如果 `elements` 返回 `backend=cpu` 且 `requestedBackend=directml`、`backendFallback=true`，说明 DirectML 初始化失败并已回退 CPU；可在 JSON 中设置 `"backend": "cpu"` 消除重试。

## 常见问题

- **模型缺失**：CLI zip 不包含模型。将 `lingo-models-<版本>.zip` 解压到同一目录，或在 JSON 中使用 `model` / `LINGO_ICON_MODEL` / `settings.json` 的 `elementModelPath` 指定；仅 OCR 动作不受影响。
- **OCR 语言不可用**：通过 `info` 动作查看 `ocrLanguages[]`；在 Windows 设置 → 时间和语言 → 语言和区域安装对应语言及“光学字符识别”功能，或省略 `language` 使用系统默认。
- **元素识别较慢/内存高**：降低 `inputSize`（如 640）或使用 `region`；高分辨率桌面推荐 960 与 DirectML。重复识别会命中缓存（`cacheHit: true`）；可用 `cacheDir` 指定缓存目录或 `noCache: true` 临时关闭。
- **截屏失败/黑屏或无法点击输入**：请在已解锁的交互式桌面会话中运行；锁屏/安全桌面（`LockApp` / `LogonUI`）下 Windows 会阻止模拟鼠标键盘，`info` 动作会返回 `secureDesktop: true` 与 `foregroundWindow` 便于诊断，`focus`/`click`/`type` 等动作会返回明确错误。多显示器可通过 `info` 查看 `screens[]` 后在动作中使用 `screen`。使用 `launch` 打开界面时建议同时指定 `waitProcess`/`waitTitle`，动作会自动聚焦等待到的窗口（可用 `focus: false` 关闭）。
- **图片格式**：支持 PNG/JPEG/BMP/GIF/TIFF；最大 200,000,000 像素；输出 UTF-8 JSON。
- **模型许可**：`icon_detect_v3` 来自 Microsoft OmniParser v2，MIT License；许可文本随模型包提供。

更多 Agent 使用说明见 `src/SKILL.md`（也会置于 CLI zip 根目录）。
