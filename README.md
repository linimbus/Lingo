# lingo-cli

`lingo-cli.exe` 是一个独立的本地图片识别命令行工具，支持处理本地图片或直接截取当前屏幕，提供两类核心能力：

1. **`ocr`**：基于 Windows 原生 `Windows.Media.Ocr` 的高精度 OCR，返回全文、行/词文本、边界框和中心坐标。
2. **`elements`**：基于 ONNX Runtime 与 OmniParser `icon_detect_v3` 的图标/UI 元素检测，支持 OCR 标签融合、置信度过滤、NMS、动态输入尺寸以及 DirectML/CPU 推理。

它不依赖网络连接；可直接处理本地图片（PNG / JPEG / BMP / GIF / TIFF 等 System.Drawing 支持的格式）或实时截屏，将结构化 JSON 输出到标准输出或 `--output` 文件，便于脚本与 AI Agent 调用。

## 目录结构

```text
Lingo/
├─ src/
│  ├─ Program.cs                 # CLI 入口与命令解析
│  ├─ App/                       # 设置、路径与日志
│  ├─ Core/                      # OCR、元素检测、模型与数据结构
│  ├─ SKILL.md                   # Agent 技能说明（随 CLI zip 发布）
│  └─ Lingo.csproj
├─ models/                       # 模型源文件（打包为独立模型 zip）
│  ├─ icon_detect_v3.onnx
│  ├─ icon_detect_v3.json
│  ├─ LICENSE-icon_detect_v3.txt
│  └─ README.md
├─ scripts/
│  └─ publish-cli.ps1            # 同时打包 CLI zip 与模型 zip
├─ publish.cmd                   # 一键发布入口
└─ publish/                      # 发布输出（CLI zip、模型 zip 与 .sha256）
```

## 环境要求

- Windows 10/11 x64
- .NET 10 Desktop Runtime 与 ASP.NET Core Runtime（框架依赖发布）
- OCR 使用 Windows 内置 OCR，不需要网络；需要安装对应语言的 Windows 语言包与“光学字符识别”功能
- 图标/UI 元素识别需要 `icon_detect_v3.onnx` 模型文件（CLI zip 不包含模型）
- 仅使用 `ocr` 命令时不需要模型

## 模型文件

模型单独打包为 `lingo-models-<版本>.zip`。解压后目录结构为：

```text
Models/
├─ icon_detect_v3.onnx
├─ icon_detect_v3.json
├─ LICENSE-icon_detect_v3.txt
└─ README.md
```

将模型 zip 解压到 `lingo-cli.exe` 所在目录即可自动查找 `Models\icon_detect_v3.onnx`。也可以通过以下方式指定：

- 命令行 `--model <路径>`
- 环境变量 `LINGO_ICON_MODEL`
- `settings.json` 的 `elementModelPath`
- 放到应用数据目录：`%APPDATA%\LingoControl\Models\icon_detect_v3.onnx`

## 快速开始

```powershell
# 检查 OCR 语言、模型、DirectML 与缓存状态
lingo-cli info

# OCR 识别
lingo-cli ocr screenshot.png
lingo-cli ocr screenshot.png --language zh-Hans-CN --output ocr.json
lingo-cli ocr screenshot.png --region 100,100,800,600

# OCR + 元素识别
lingo-cli ocr screenshot.png --elements --input-size 960

# 统一识别命令：输出 OCR + 元素全部内容（默认两者都输出）
lingo-cli analyze screenshot.png --ocr --elements -o result.json
lingo-cli analyze screenshot.png --ocr          # 仅 OCR
lingo-cli analyze screenshot.png --elements     # 仅元素

# 直接截屏并同时返回 OCR + 元素识别结果（需要模型）
lingo-cli screenshot --ocr --elements --input-size 960 -o screen.json
lingo-cli screenshot --fullscreen --screen primary
lingo-cli screenshot --screenshot-region 0,0,1280,720 --screen primary
lingo-cli screenshot --screen all --screenshot-fullscreen --backend cpu

# 只截屏 OCR（不需要模型）/ 只截屏元素识别
lingo-cli ocr --screenshot --language zh-Hans-CN
lingo-cli elements --screenshot --no-ocr

# 仅元素识别
lingo-cli elements screenshot.png --input-size 960 --confidence 0.25 --iou 0.45 -o elements.json
lingo-cli elements screenshot.png --backend cpu --no-ocr
```

## 命令

### `analyze <图片>` — 统一 OCR + 元素识别

```powershell
lingo-cli analyze screenshot.png
lingo-cli analyze screenshot.png --ocr --elements -o result.json
lingo-cli analyze screenshot.png --ocr
lingo-cli analyze screenshot.png --elements --no-ocr
lingo-cli analyze --screenshot --ocr --elements --screen primary
```

`recognize` 是 `analyze` 的等价别名。该命令合并了 `ocr` 与 `elements` 的能力，使用 `--ocr` / `--elements` 选择输出内容：

- 同时指定 `--ocr --elements`（或都不指定，默认）：输出全部内容，顶层为 OCR 结果字段，`elements` 为完整元素检测结果对象（与 `ocr <图片> --elements` 一致）。
- 仅 `--ocr`：只输出 OCR 结果（不需要模型）。
- 仅 `--elements`：只输出元素检测结果（默认融合 OCR 标签，可用 `--no-ocr` 跳过标签融合）。
- 加 `--screenshot` 时直接截屏识别，支持全部截屏参数（`--screen`、`--screenshot-fullscreen`、`--screenshot-region` 等）。

`ocr` 和 `elements` 命令保留作为快捷方式：`ocr <图片> --elements` 等价于输出全部内容，`elements <图片> --ocr --elements` 也可输出全部内容。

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
- `elementCacheEnabled`、`elementCacheDirectory`（当前生效的缓存根目录）、`elementCacheDefaultDirectory`、`elementCacheMaxFiles`
- `ocrCacheEnabled`、`ocrCacheMaxFiles`、`ocrCacheDirectory`（OCR 缓存子目录）
- 路径非法时另含 `elementCacheError`

### `ocr <图片>` — OCR 文字识别

```powershell
lingo-cli ocr screenshot.png
lingo-cli ocr screenshot.png --language zh-Hans-CN --output ocr.json
lingo-cli ocr screenshot.png --region 100,100,800,600
lingo-cli ocr screenshot.png --language en-US --elements --input-size 960
```

| 选项 | 说明 |
| --- | --- |
| `-l, --language <tag>` | OCR 语言，如 `zh-Hans-CN`、`zh-Hant-TW`、`en-US`、`ja-JP`；省略时使用 `settings.json` 的 `ocrDefaultLanguage`/系统首选语言 |
| `-r, --region x,y,w,h` | 只识别图片中的矩形区域；输出坐标仍是**原图绝对像素坐标** |
| `--elements` | 同时运行元素识别，并在 OCR 结果的 `elements` 字段返回完整元素检测结果（需要模型） |
| `--model <path>` | 指定 `icon_detect_v3.onnx` 路径（用于 `--elements`） |
| `--backend auto\|cpu\|directml` | 元素推理后端；省略时遵循设置的 `useDirectML` |
| `--confidence <0.01-0.99>` | 元素置信度阈值 |
| `--iou <0.05-0.95>` | NMS IoU 阈值 |
| `--max-detections <1-300>` | 最大元素数量 |
| `--input-size <320-1280>` | 元素检测输入尺寸，必须为 32 的倍数；密集界面推荐 `960` |
| `--cache-dir <目录>` | 元素与 OCR 缓存共用根目录（覆盖 `settings.json`；相对路径相对数据目录） |
| `--no-cache` | 本次运行同时禁用元素与 OCR 磁盘缓存 |
| `--screenshot` | 不读取图片文件，直接截取当前屏幕作为输入（与图片路径互斥） |
| `--screen primary\|all\|<索引>` | 截屏目标显示器，默认 `primary`；`all` 为全部显示器虚拟桌面，索引对应 `info` 的 `screens[]` |
| `--screenshot-fullscreen` | 截取所选屏幕目标的全屏；别名 `--screenshot-full`、`--fullscreen`；与区域参数互斥 |
| `--screenshot-region x,y,w,h` | 仅截取所选屏幕目标中的指定区域；别名 `--capture-region`；`--region` 仍兼容 |
| `-o, --output <file>` | 写入 UTF-8 JSON 文件而不是标准输出 |
| `--compact` | 输出紧凑 JSON |

主要返回字段：

- `connectionId`（`cli`）、`region`（`{x,y,width,height}`）、`fullWidth`、`fullHeight`
- `text`、`hasText`
- `lines[]`、`words[]`：包含 `text`、`x/y/width/height/right/bottom/centerX/centerY`（原图绝对像素坐标）
- `lineCount`、`wordCount`、`charCount`
- `language`、`engine`（`Windows.Media.Ocr`）、`coordinateSpace`（`remote-screen-pixels` 在本地图片中表示原图像素坐标）
- `processing`（缩放、分块数、耗时等）、`cacheHit`
- `elements`（仅 `--elements` 时）：字段与 `elements` 命令一致
- `screenshot`（仅截屏时）：`selection`、`screenIndex`、`deviceName`、`x/y/width/height`（截取区域在虚拟桌面中的位置）、`captureMs`

### `elements <图片>` — 图标/UI 元素识别

```powershell
lingo-cli elements screenshot.png
lingo-cli elements screenshot.png --input-size 960 --confidence 0.25 --iou 0.45 -o elements.json
lingo-cli elements screenshot.png --backend directml --language zh-Hans-CN
lingo-cli elements screenshot.png --backend cpu --no-ocr
```

| 选项 | 说明 |
| --- | --- |
| `-l, --language <tag>` | 用于融合元素标签的 OCR 语言 |
| `-r, --region x,y,w,h` | 只在指定区域检测；返回坐标仍是原图绝对坐标 |
| `--model <path>` | 指定 `icon_detect_v3.onnx` |
| `--backend auto\|cpu\|directml` | 推理后端；省略使用设置（`useDirectML` 默认开启，优先 DirectML，失败自动回退 CPU） |
| `--confidence <0.01-0.99>` | 置信度阈值，默认取设置值（通常 `0.25`） |
| `--iou <0.05-0.95>` | NMS IoU 阈值，默认取设置值（通常 `0.45`） |
| `--max-detections <1-300>` | 最大检测数量 |
| `--input-size <320-1280>` | 动态输入尺寸，默认取设置值；高分辨率界面推荐 `960` |
| `--no-ocr` | 跳过 OCR 标签融合（更快；元素 `label`/`text` 为空） |
| `--cache-dir <目录>` | 元素与 OCR 缓存共用根目录 |
| `--no-cache` | 本次运行同时禁用元素与 OCR 磁盘缓存 |
| `--screenshot` | 不读取图片文件，直接截取当前屏幕作为输入（与图片路径互斥） |
| `--screen primary\|all\|<索引>` | 截屏目标显示器，默认 `primary` |
| `--screenshot-fullscreen` | 截取所选屏幕目标的全屏；别名 `--screenshot-full`、`--fullscreen` |
| `--screenshot-region x,y,w,h` | 仅截取所选屏幕目标中的指定区域；别名 `--capture-region` |
| `-o, --output <file>` | 写入 JSON 文件 |
| `--compact` | 紧凑 JSON |

主要返回字段：

- `region`、`fullWidth`、`fullHeight`
- `modelName`、`modelVersion`
- `elements[]`：每个元素包含
  - `type`（`button` / `icon`）、`className`、`label`、`text`
  - `confidence`
  - `x/y/width/height/right/bottom/centerX/centerY`（原图像素坐标，可直接用于点击定位）
  - `textBox`（融合到该元素的 OCR 文字框，可能为空）
- `elementCount`
- `processing`：`engine`、`backend`、`requestedBackend`、`backendFallback`、`modelName`、`modelVersion`、`inputWidth`、`inputHeight`、`scale`、`padX`、`padY`、阈值、候选/过滤数量、各阶段耗时（毫秒）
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

`capture` 是 `screenshot` 的等价别名。该命令直接截取当前屏幕，并发执行 OCR 与元素识别，默认输出与 `analyze --ocr --elements`（及 `ocr <图片> --elements`）一致的 JSON：顶层为 OCR 结果字段，`elements` 为完整元素检测结果对象，另含 `screenshot` 截屏元数据。

可用 `--ocr` / `--elements` 选择输出：`--ocr` 只输出 OCR（不需要模型），`--elements` 只输出元素（加 `--no-ocr` 跳过 OCR 标签融合），两者同时指定输出全部内容；都不指定时默认输出全部内容。

选项与 `ocr --elements` 相同（`--language`、`--region`/`--screenshot-region`、`--screen`、`--screenshot-fullscreen`、`--model`、`--backend`、`--confidence`、`--iou`、`--max-detections`、`--input-size`、`--cache-dir`、`--no-cache`、`--output`、`--compact`），不接受图片位置参数。

- `--screen`：`primary`（默认，主显示器）、`all`（全部显示器组成的虚拟桌面）或 `info` 返回的 `screens[].index`。
- `--screenshot-fullscreen`（别名 `--screenshot-full` / `--fullscreen`）：截取所选屏幕目标的全屏；与区域参数互斥。
- `--screenshot-region x,y,w,h`（别名 `--capture-region`）：仅截取所选屏幕目标中的指定区域，等价于截屏模式下的 `--region`；返回坐标仍是该截屏图片内的绝对像素坐标。
- `--screenshot-fullscreen` 与 `--screenshot-region`/`--region` 不能同时使用；都不指定时默认截取主显示器全屏。
- 需要把坐标转换为 Windows 虚拟桌面坐标时，加上 `screenshot.x` / `screenshot.y`。
- 截屏元素识别需要模型；只需截屏 OCR 时用 `ocr --screenshot`，不需要模型。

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

示例：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish-cli.ps1 -Version 1.4.0
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish-cli.ps1 -CpuOnly
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish-cli.ps1 -SkipModels
```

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

## 常见问题

- **模型缺失**：CLI zip 不包含模型。将 `lingo-models-<版本>.zip` 解压到同一目录，或使用 `--model` / `LINGO_ICON_MODEL` / `settings.json` 的 `elementModelPath` 指定；`ocr` 命令不受影响。
- **OCR 语言不可用**：运行 `lingo-cli info` 查看 `ocrLanguages[]`；在 Windows 设置 → 时间和语言 → 语言和区域安装对应语言及“光学字符识别”功能，或省略 `--language` 使用系统默认。
- **元素识别很慢/内存占用高**：降低 `--input-size`（如 `640`）或使用 `--region`；高分辨率桌面推荐 `--input-size 960` 与 DirectML。相同图片重复识别会命中磁盘内容缓存（`cacheHit: true`，跳过 ONNX 推理）；可用 `--cache-dir` 指定缓存目录，或配置 `elementCacheEnabled` / `elementCacheDirectory` / `LINGO_ELEMENT_CACHE_DIR`。
- **OCR 缓存**：相同区域、语言重复识别会命中 OCR 缓存（`cacheHit: true`）；可用 `--no-cache` 临时关闭，或通过 `ocrCacheEnabled` / `ocrCacheMaxFiles` 配置。
- **图片格式**：支持 PNG/JPEG/BMP/GIF/TIFF；最大 200,000,000 像素；输出 UTF-8 JSON。
- **截屏失败/黑屏**：请在已登录的交互式桌面会话中运行；锁屏或服务会话可能无法截取屏幕。多显示器可通过 `lingo-cli info` 查看 `screens[]` 后使用 `--screen <索引|all>`。
- **模型许可**：`icon_detect_v3` 来自 Microsoft OmniParser v2，MIT License；许可文本随模型包提供。

更多 Agent 使用说明见 `src/SKILL.md`（也会置于 CLI zip 根目录）。
