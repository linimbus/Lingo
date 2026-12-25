---
name: lingo-cli
description: Standalone Windows CLI for local-image or live-screenshot OCR (Windows.Media.Ocr) and icon/UI element detection (OmniParser icon_detect_v3 via ONNX Runtime). Use when a task needs high-precision OCR text with boxes, or actionable UI element boxes/centers/labels from a screenshot, live screen or image file.
---

# lingo-cli

`lingo-cli.exe` 是独立发布的本地图片 / 实时截屏识别 CLI，提供两类核心能力：

1. **`ocr`**：Windows 原生高精度 OCR，返回全文、行/词文本、边界框和中心坐标。
2. **`elements`**：OmniParser `icon_detect_v3` 图标/UI 元素检测，支持 OCR 标签融合、置信度过滤、NMS、动态输入尺寸和 DirectML/CPU 推理。

它可直接处理本地图片文件（PNG / JPEG / BMP / GIF / TIFF 等 System.Drawing 支持的格式）或直接截取当前屏幕，把结构化 JSON 输出到标准输出或 `--output` 文件，便于脚本和 AI Agent 调用。

## 环境要求

- Windows 10/11 x64
- .NET 10 Desktop Runtime 与 ASP.NET Core Runtime（与主程序框架依赖发布一致）
- OCR 使用 Windows 内置 OCR，不需要网络；需要安装对应语言的 Windows 语言包和“光学字符识别”功能
- 图标/UI 元素识别需要 `icon_detect_v3.onnx` **模型文件（本 CLI zip 不包含模型）**：
  - 将本工具发布中的 `lingo-models-<版本>.zip` 解压到 `lingo-cli.exe` 所在目录（合并出 `Models\icon_detect_v3.onnx` 及 sidecar JSON）；或
  - 放到应用数据目录 `Models\icon_detect_v3.onnx`；或
  - 使用 `--model <路径>`、环境变量 `LINGO_ICON_MODEL` 或 `settings.json` 的 `elementModelPath` 指定；或
  - 把模型放到 `%APPDATA%\LingoControl\Models\icon_detect_v3.onnx`。
- 仅使用 `ocr` 命令时不需要模型文件。
- 元素识别与 OCR 默认启用持久化内容缓存：元素缓存按图片像素内容（SHA-256）、模型和检测参数复用元素结果并跳过 ONNX 推理；OCR 缓存按区域像素内容（SHA-256）、几何与语言复用文本/行/词结果，保存在同一缓存根目录的 `ocr` 子目录。缓存目录默认为数据目录下 `element-cache`，可用 `--cache-dir <目录>`、`settings.json` 的 `elementCacheDirectory` 或环境变量 `LINGO_ELEMENT_CACHE_DIR` 配置；`--no-cache` 临时禁用元素与 OCR 磁盘缓存。缓存只保存结果 JSON 信息（不保存图片）；记录数量上限通过 `settings.json` 的 `elementCacheMaxFiles` 与 `ocrCacheMaxFiles`（默认各 1000，1–1000000）分别配置，超出后按最近写入时间清理旧记录。

可先运行 `lingo-cli info` 检查 OCR 语言、模型、DirectML、显示器与缓存状态。

## 命令

### `analyze <图片>` — 统一 OCR + 元素识别

```powershell
lingo-cli analyze screenshot.png
lingo-cli analyze screenshot.png --ocr --elements -o result.json
lingo-cli analyze screenshot.png --ocr
lingo-cli analyze screenshot.png --elements --no-ocr
lingo-cli analyze --screenshot --ocr --elements --screen primary
```

`recognize` 是等价别名。该命令合并 `ocr` 与 `elements`，用 `--ocr` / `--elements` 选择输出：两者同时指定或都不指定时输出全部内容（顶层 OCR + `elements` 完整对象）；仅 `--ocr` 只输出 OCR（不需要模型）；仅 `--elements` 只输出元素（默认融合 OCR 标签，可用 `--no-ocr` 跳过）。加 `--screenshot` 时直接截屏，支持全部截屏参数。

`ocr` / `elements` 保留为快捷命令：`ocr <图片> --elements` 与 `elements <图片> --ocr --elements` 均可输出全部内容。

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
- `useDirectML`：当前设置是否启用 DirectML（默认 `true`）
- `configuredBackend`：`directml` 或 `cpu`
- `directMlAvailable`：当前 ONNX Runtime 原生库是否包含 DirectML Provider
- `modelAvailable`、`modelPath`、`modelError`
- `modelSearchDirectory`：默认查找的 `Models` 目录
- `dataDirectory`
- `screens[]`：可用显示器列表（`index`、`deviceName`、`primary`、`x/y/width/height`）
- `virtualScreen`：所有显示器组成的虚拟桌面范围（`{x,y,width,height}`）
- `elementInputSize`、`elementConfidenceThreshold`、`elementNmsIouThreshold`、`elementMaxDetections`
- `elementCacheEnabled`、`elementCacheDirectory`（当前生效的缓存根目录）、`elementCacheDefaultDirectory`（默认缓存目录）、`elementCacheMaxFiles`（最大元素缓存记录数）、`ocrCacheEnabled`、`ocrCacheMaxFiles`（最大 OCR 缓存记录数）、`ocrCacheDirectory`（OCR 缓存子目录）；路径非法时另含 `elementCacheError`

### `ocr <图片>` — OCR 文字识别

```powershell
lingo-cli ocr screenshot.png
lingo-cli ocr screenshot.png --language zh-Hans-CN --output ocr.json
lingo-cli ocr screenshot.png --region 100,100,800,600
lingo-cli ocr screenshot.png --language en-US --elements --input-size 960
```

常用选项：

| 选项 | 说明 |
| --- | --- |
| `-l, --language <tag>` | OCR 语言，如 `zh-Hans-CN`、`zh-Hant-TW`、`en-US`、`ja-JP`；省略时使用 `settings.json` 的 `ocrDefaultLanguage`/系统首选语言 |
| `-r, --region x,y,w,h` | 只识别图片中的矩形区域；输出坐标仍是**原图绝对像素坐标** |
| `--elements` | 同时运行元素识别，并在 OCR 结果的 `elements` 字段返回图标/按钮框（需要模型） |
| `--model <path>` | 指定 `icon_detect_v3.onnx` 路径（用于 `--elements`） |
| `--backend auto\|cpu\|directml` | 元素推理后端；省略时遵循设置的 `useDirectML` |
| `--confidence <0.01-0.99>` | 元素置信度阈值 |
| `--iou <0.05-0.95>` | NMS IoU 阈值 |
| `--max-detections <1-300>` | 最大元素数量 |
| `--input-size <320-1280>` | 元素检测输入尺寸，必须为 32 的倍数；密集界面推荐 `960` |
| `--cache-dir <目录>` | 元素与 OCR 缓存共用根目录（覆盖 settings.json；相对路径相对数据目录） |
| `--no-cache` | 本次运行同时禁用元素与 OCR 磁盘缓存 |
| `--screenshot` | 不读取图片文件，直接截取当前屏幕作为输入（与图片路径互斥） |
| `--screen primary\|all\|<索引>` | 截屏目标显示器，默认 `primary`；索引见 `info` 的 `screens[]` |
| `--screenshot-fullscreen` | 截取所选屏幕目标的全屏；别名 `--screenshot-full`、`--fullscreen` |
| `--screenshot-region x,y,w,h` | 仅截取所选屏幕目标中的指定区域；别名 `--capture-region`；`--region` 兼容 |
| `-o, --output <file>` | 写入 UTF-8 JSON 文件而不是标准输出 |
| `--compact` | 输出紧凑 JSON |

主要返回字段：

- `connectionId`（`cli`）、`region`（`{x,y,width,height}`）、`fullWidth`、`fullHeight`
- `text`、`hasText`
- `lines[]`、`words[]`：每条/词包含 `text`、`x/y/width/height/right/bottom/centerX/centerY`（原图绝对像素坐标）
- `lineCount`、`wordCount`、`charCount`
- `language`、`engine`（`Windows.Media.Ocr`）、`coordinateSpace`（`remote-screen-pixels` 在本地图片中表示原图像素坐标）
- `processing`（缩放、分块数、耗时等）、`cacheHit`
- `elements`（仅 `--elements` 时）：字段与 `elements` 命令一致
- `screenshot`（仅截屏时）：`selection`、`screenIndex`、`deviceName`、`x/y/width/height`（截屏在虚拟桌面中的位置）、`captureMs`

### `elements <图片>` — 图标/UI 元素识别

```powershell
lingo-cli elements screenshot.png
lingo-cli elements screenshot.png --input-size 960 --confidence 0.25 --iou 0.45 -o elements.json
lingo-cli elements screenshot.png --backend directml --language zh-Hans-CN
lingo-cli elements screenshot.png --backend cpu --no-ocr
```

常用选项：

| 选项 | 说明 |
| --- | --- |
| `-l, --language <tag>` | 用于融合元素标签的 OCR 语言 |
| `-r, --region x,y,w,h` | 只在指定区域检测；返回坐标仍是原图绝对坐标 |
| `--model <path>` | 指定 `icon_detect_v3.onnx` |
| `--backend auto\|cpu\|directml` | 推理后端；省略使用设置（`useDirectML` 默认开启，优先 DirectML，失败自动回退 CPU） |
| `--confidence <0.01-0.99>` | 置信度阈值，默认取设置值（通常 `0.25`） |
| `--iou <0.05-0.95>` | NMS IoU 阈值，默认取设置值（通常 `0.45`） |
| `--max-detections <1-300>` | 最大检测数量 |
| `--input-size <320-1280>` | 动态输入尺寸，默认取设置值；推荐高分辨率界面用 `960` |
| `--no-ocr` | 跳过 OCR 标签融合（更快，但元素的 `label`/`text` 为空；仍可检测图标框） |
| `--cache-dir <目录>` | 元素与 OCR 缓存共用根目录（覆盖 settings.json；相对路径相对数据目录） |
| `--no-cache` | 本次运行同时禁用元素与 OCR 磁盘缓存 |
| `--screenshot` | 不读取图片文件，直接截取当前屏幕作为输入（与图片路径互斥） |
| `--screen primary\|all\|<索引>` | 截屏目标显示器，默认 `primary` |
| `--screenshot-fullscreen` | 截取所选屏幕目标的全屏；别名 `--screenshot-full`、`--fullscreen` |
| `--screenshot-region x,y,w,h` | 仅截取所选屏幕目标中的指定区域；别名 `--capture-region` |
| `-o, --output <file>` | 写入 JSON 文件 |
| `--compact` | 紧凑 JSON |

- `region`、`fullWidth`、`fullHeight`
- `modelName`、`modelVersion`
- `elements[]`：每个元素包含
  - `type`（`button` / `icon`）、`className`、`label`、`text`
  - `confidence`
  - `x/y/width/height/right/bottom/centerX/centerY`（原图像素坐标，可直接用于点击定位）
  - `textBox`（融合到该元素的 OCR 文字框，可能为空）
- `elementCount`
- `processing`：`engine`、`backend`（实际 `directml` 或 `cpu`）、`requestedBackend`、`backendFallback`、`modelName`、`modelVersion`、`inputWidth`、`inputHeight`、`scale`、`padX`、`padY`、阈值、候选/过滤数量、各阶段耗时（毫秒）
- `cacheHit`
- `screenshot`（仅截屏时）：截屏元数据，字段同 OCR 结果

### `screenshot` — 直接截屏并返回 OCR + 元素

```powershell
lingo-cli screenshot
lingo-cli screenshot --fullscreen --screen primary
lingo-cli screenshot --screenshot-region 0,0,1280,720 --screen primary --input-size 960 -o screen.json
lingo-cli screenshot --screen all --screenshot-fullscreen --backend cpu
lingo-cli screenshot --screen 1 --no-cache
```

`capture` 是 `screenshot` 的等价别名。该命令直接截取当前屏幕，并发执行 OCR 与元素识别，默认输出与 `analyze --ocr --elements` 一致的 JSON：顶层为 OCR 结果字段，`elements` 为完整元素检测结果对象，另含 `screenshot` 截屏元数据。

可用 `--ocr` / `--elements` 选择输出：`--ocr` 只输出 OCR（不需要模型），`--elements` 只输出元素（加 `--no-ocr` 跳过 OCR 标签融合），两者同时指定或都不指定时输出全部内容。

选项与 `ocr --elements` 相同，不接受图片位置参数。`--screen` 支持 `primary`（默认）、`all`（全部显示器虚拟桌面）或 `info` 的 `screens[].index`。

- `--screenshot-fullscreen`（别名 `--screenshot-full` / `--fullscreen`）：截取所选屏幕目标全屏。
- `--screenshot-region x,y,w,h`（别名 `--capture-region`，兼容 `--region`）：仅截取指定区域。
- 全屏与区域参数互斥；都不指定时默认主显示器全屏。
- 需要虚拟桌面坐标时加上 `screenshot.x` / `screenshot.y`。截屏元素识别需要模型；只需截屏 OCR 时用 `ocr --screenshot`。

### 全局选项

```powershell
lingo-cli --data-dir <目录> <命令> ...
lingo-cli --help
lingo-cli --version
```

- `--data-dir`：使用指定数据目录（用于读取其中的 `settings.json`、查找 `Models` 文件夹）；不指定时使用 `%APPDATA%\LingoControl`。
- 标准输出只输出 JSON（结果或错误文本输出到 stderr）；退出码：`0` 成功，`1` 执行/文件/模型/OCR 错误，`2` 参数用法错误。

## 推荐 Agent 工作流

1. 确认输入是一张本地可读图片，或直接使用截屏命令（`screenshot` / `ocr --screenshot` / `elements --screenshot`）。
2. 不确定环境时先执行 `lingo-cli info`，检查 `ocrLanguages`、`modelAvailable` 与 `screens[]`。
3. 需要文字和坐标时执行 `lingo-cli analyze <image> --ocr --elements --output <result.json>`（默认即输出全部内容）；只需 OCR 用 `--ocr`，只需元素用 `--elements`。直接识别当前屏幕用 `lingo-cli screenshot --ocr --elements --output <result.json>`。
4. 解析 JSON：
   - OCR 定位文字：使用 `lines[].centerX/centerY` 或 `words[].centerX/centerY`。
   - 点击按钮/图标：使用 `elements[].centerX/centerY`；`label` 为融合后的按钮文字或附近图标标签。
   - 如果指定了 `--region x,y,w,h`，所有返回坐标仍是**原图坐标**，不要把区域偏移重复相加。
   - 截屏结果坐标相对所选截屏图片；如需虚拟桌面坐标，加上 `screenshot.x` / `screenshot.y`。
5. 如果 `elements` 返回 `backend=cpu` 且 `requestedBackend=directml`、`backendFallback=true`，说明 DirectML 初始化失败并已回退 CPU；可改用 `--backend cpu` 消除重试，或检查显卡/驱动/运行时。

## 示例：先 OCR 再定位元素

```powershell
lingo-cli ocr .\screen.png --language zh-Hans-CN --elements --input-size 960 --output .\screen.json
```

从 `screen.json` 读取：

- 文本：`text` / `lines[].text`
- 元素：`elements.elements[]`（OCR 结果内嵌的 `elements` 是完整元素检测结果对象）
- 若只需元素：`elements` 命令的顶层 `elements[]` 就是数组。

## 常见问题

- **模型缺失**：`lingo-cli` 的 zip 不包含模型。将本工具的 `lingo-models-<版本>.zip` 解压到同一目录，或使用 `--model` 指向 `icon_detect_v3.onnx`；`ocr` 命令不受影响。
- **OCR 语言不可用**：运行 `lingo-cli info` 查看 `ocrLanguages[]`；在 Windows 设置 → 时间和语言 → 语言和区域安装对应语言及“光学字符识别”功能，或省略 `--language` 使用系统默认。
- **元素识别很慢/内存占用高**：降低 `--input-size`（如 `640`）或使用区域 `--region`；高分辨率桌面推荐 `--input-size 960` 与 DirectML。相同图片重复识别会命中磁盘内容缓存（`cacheHit: true`，跳过 ONNX 推理）；可用 `--cache-dir` 指定缓存目录，或 `settings.json` 的 `elementCacheEnabled`/`elementCacheDirectory` 与 `LINGO_ELEMENT_CACHE_DIR` 配置。缓存键包含模型与全部检测参数，修改参数或模型会自动重新识别。
- **图片格式**：支持 PNG/JPEG/BMP/GIF/TIFF；最大 200,000,000 像素；输出 UTF-8 JSON。
- **截屏失败/黑屏**：请在已登录的交互式桌面会话中运行；锁屏或服务会话可能无法截取屏幕。多显示器可通过 `lingo-cli info` 查看 `screens[]` 后使用 `--screen <索引|all>`。
- **模型许可**：`icon_detect_v3` 来自 Microsoft OmniParser v2，MIT License；许可文本随模型包提供。
