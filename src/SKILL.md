---
name: lingo-cli
description: Standalone Windows CLI for local-image or live-screenshot OCR (Windows.Media.Ocr) and icon/UI element detection (OmniParser icon_detect_v3 via ONNX Runtime). Use when a task needs high-precision OCR text with boxes, or actionable UI element boxes/centers/labels from a screenshot, live screen or image file.
---

# lingo-cli

`lingo-cli.exe` 是独立发布的本地图片 / 实时截屏识别 CLI，提供两类核心能力：

1. **OCR**：Windows 原生高精度 OCR，返回全文、行/词文本、边界框和中心坐标。
2. **元素识别**：OmniParser `icon_detect_v3` 图标/UI 元素检测，支持 OCR 标签融合、置信度过滤、NMS、动态输入尺寸和 DirectML/CPU 推理。

它可直接处理本地图片文件（PNG / JPEG / BMP / GIF / TIFF 等 System.Drawing 支持的格式）或直接截取当前屏幕，把结构化 JSON 输出到标准输出或 `--output` 文件，便于脚本和 AI Agent 调用。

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

### `gui <动作>` — 统一 GUI 控制入口

所有窗口/鼠标/键盘/剪贴板/等待操作通过 `lingo-cli gui <动作>` 执行，输出 JSON，支持 `--compact`、`-o/--output`；修改类动作支持 `--dry-run`。

常用动作：

- `windows`：列出窗口（`--process`、`--title`、`--class`、`--all`）
- `focus`：激活窗口（选择器 + `--timeout`、`--poll`）
- `launch`：启动程序/打开文件或 URL（`--args`、`--cwd`、`--wait-process`、`--wait-title`）
- `close` / `minimize` / `maximize` / `restore` / `window-move` / `window-resize`：窗口管理
- `cursor` / `move` / `hover`：鼠标位置、移动、悬停
- `click` / `dblclick` / `rightclick` / `mousedown` / `mouseup` / `drag` / `scroll`：鼠标操作（支持修饰键、按住时间、拖拽、水平滚动）
- `type` / `key` / `keydown` / `keyup`：文本输入（`--text`、`--file`、`--stdin`、`--base64`）与组合键
- `clipboard`：读取/设置文本或文件列表（`--set-text`、`--set-file`、`--set-files`、`--clear`）
- `paste`：发送 Ctrl+V（可用 `--text`/`--file`/`--stdin`/`--base64` 或 `--files <路径...>` 先设置剪贴板）
- `wait`：固定等待毫秒数；`wait-for`：等待窗口/文本/元素标签出现或消失（`--gone`、`--timeout`、`--poll`、`--element-label`）

窗口选择器：`--process`、`--title`、`--class`、`--hwnd`。

```powershell
lingo-cli gui focus --process Weixin --timeout 5000
lingo-cli gui click --x 920 --y 1307
lingo-cli gui type --text "hello"
lingo-cli gui key Ctrl+V
lingo-cli gui drag --from 100,200 --to 500,300
lingo-cli gui clipboard --set-files D:\file.txt
lingo-cli gui paste --files D:\file.txt
lingo-cli gui wait-for --process Weixin --title 选择文件 --timeout 5000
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
5. 如果 `elements` 返回 `backend=cpu` 且 `requestedBackend=directml`、`backendFallback=true`，说明 DirectML 初始化失败并已回退 CPU；可改用 `--backend cpu` 消除重试，或检查显卡/驱动/运行时。

## 常见问题

- **模型缺失**：`lingo-cli` 的 zip 不包含模型。将本工具的 `lingo-models-<版本>.zip` 解压到同一目录，或使用 `--model` 指向 `icon_detect_v3.onnx`；`--ocr` 模式不受影响。
- **OCR 语言不可用**：运行 `lingo-cli info` 查看 `ocrLanguages[]`；在 Windows 设置 → 时间和语言 → 语言和区域安装对应语言及“光学字符识别”功能，或省略 `--language` 使用系统默认。
- **元素识别很慢/内存占用高**：降低 `--input-size`（如 `640`）或使用区域 `--region`；高分辨率桌面推荐 `--input-size 960` 与 DirectML。相同图片重复识别会命中磁盘内容缓存（`cacheHit: true`，跳过 ONNX 推理）；可用 `--cache-dir` 指定缓存目录，或 `settings.json` 的 `elementCacheEnabled`/`elementCacheDirectory` 与 `LINGO_ELEMENT_CACHE_DIR` 配置。缓存键包含模型与全部检测参数，修改参数或模型会自动重新识别。
- **图片格式**：支持 PNG/JPEG/BMP/GIF/TIFF；最大 200,000,000 像素；输出 UTF-8 JSON。
- **截屏失败/黑屏**：请在已登录的交互式桌面会话中运行；锁屏或服务会话可能无法截取屏幕。多显示器可通过 `lingo-cli info` 查看 `screens[]` 后使用 `--screen <索引|all>`。
- **模型许可**：`icon_detect_v3` 来自 Microsoft OmniParser v2，MIT License；许可文本随模型包提供。

