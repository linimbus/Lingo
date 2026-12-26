namespace LingoCli;

internal static partial class Program
{
    private static void PrintHelp()
    {
        Console.WriteLine(
            """
            lingo-cli — 本地图片与实时截屏 OCR / UI 元素识别命令行工具

            用法:
              lingo-cli [--data-dir <目录>] <命令> [选项]

            命令:
              analyze <图片>   OCR + 元素识别（默认输出全部内容，用 --ocr / --elements 选择）
              screenshot       直接截屏识别（默认输出全部内容，用 --ocr / --elements 选择）
              gui             JSON 动作链 GUI 控制：窗口/鼠标/键盘/剪贴板/等待条件
              info             查看 OCR 语言、模型、DirectML、显示器与缓存状态

            输出选择:
              --ocr                 只输出 OCR 结果（analyze / screenshot；省略时与 --elements 一起默认全选）
              --elements            只输出元素结果（analyze / screenshot）
              --no-fusion           元素结果不融合 OCR 标签（需与 --elements 单独使用，更快）

            识别选项:
              -l, --language <标签>  OCR 语言，如 zh-Hans-CN、en-US；省略使用设置或系统语言
              --region x,y,w,h       只处理指定区域（图片或截屏；返回坐标仍为原图/截屏绝对坐标）
              --model <路径>         指定 icon_detect_v3.onnx 路径
              --backend <模式>       auto | cpu | directml（默认遵循 settings.json）
              --confidence <值>      元素置信度阈值 0.01-0.99
              --iou <值>             NMS IoU 阈值 0.05-0.95
              --max-detections <n>   最大元素数量 1-300
              --input-size <px>      元素检测输入尺寸 320-1280（32 的倍数，推荐 960）

            截屏选项（screenshot）:
              --screen <目标>        primary | all | <索引>（默认 primary；索引见 info 的 screens[]）
              --fullscreen           截取所选屏幕目标的全屏（与 --region 互斥）
              --save-image <文件>    将本次捕获的截图保存为 PNG
              --window-process <名> / --window-title <标题> / --window-class <类> / --window-hwnd <句柄>
                                     捕获指定窗口区域（返回坐标相对该窗口截图）
              --window-capture <方式> 窗口截图方式：screen（默认，屏幕区域复制）或 print（PrintWindow，可捕获被遮挡窗口）
              说明: 都不指定时默认主显示器全屏；--screen all 表示全部显示器虚拟桌面。

            GUI 动作链（全部控制参数改为 JSON 输入一次执行）:
              lingo-cli gui --file <actions.json> [--dry-run] [--compact] [-o <结果.json>]
              lingo-cli gui --json '<JSON>' [--dry-run] ...
              lingo-cli gui --stdin [--dry-run] ...               # 从标准输入读取 JSON
              输入选项（三选一）: --file/-f <文件> | --json <JSON 字符串> | --stdin
                也可以使用单个位置参数作为 JSON 文件路径。
              顶层 JSON:
                { "stopOnError": true, "delayBetweenMs": {"min":100,"max":300}, "steps": [ {...} ] }
              steps[] 每步: action（必填），可选 delayBeforeMs / delayAfterMs（数值或 {min,max} 随机范围）、
                dryRun、expectProcess/expectTitle/expectClass/expectHwnd（执行前校验前台窗口）
              支持 action:
                windows / focus / launch / close / minimize / maximize / restore /
                window-move / window-resize / cursor / move / hover / click / dblclick /
                rightclick / mousedown / mouseup / drag / scroll / type / key / keydown /
                keyup / clipboard / paste / wait / wait-for / screenshot / ocr /
                find-text / elements / find-element
              常用字段:
                窗口: process/title/class/hwnd/timeout/poll/all
                点击: x/y/button/count/modifiers/holdMs；拖拽: from/to 或 x1/y1/x2/y2/durationMs；
                滚动: delta/horizontal/x/y；输入: text/textFile/base64/intervalMs；
                剪贴板: operation/clear/setText/setFile/setFiles；粘贴: text/textFile/base64/files；
                等待条件: text/elementLabel/gone/timeout/poll/screen/region/language/model/backend/inputSize
                视觉识别: screenshot（screen/region/窗口选择器/fullscreen/windowCapture/savePath）；
                  ocr（language/region/窗口选择器/savePath/noCache）；
                  find-text（query/matchMode/ignoreCase/maxResults/language/region/窗口选择器）；
                  elements（fusion/noFusion/region/窗口选择器/model/backend/inputSize/confidence/iou/maxDetections）；
                  find-element（label/text/type 至少一个，其余同 elements）。
              --dry-run 只解析并返回各步骤计划，不执行实际点击/输入/等待；输出包含每一步结果与耗时。
              安全与超时选项:
                --allow-actions <a,b,...>  仅允许执行列出的动作（白名单，逗号分隔）
                --deny-actions <a,b,...>   禁止执行列出的动作（黑名单，逗号分隔）
                --block-dangerous-keys     禁止 Win 键、Alt+F4 等危险组合键
                --timeout-ms <ms>          整条动作链超时（1-3600000 毫秒）；Ctrl+C 可取消。
              坐标会在执行前校验是否位于虚拟屏幕范围内；动作链 JSON Schema 见 docs/gui-chain.schema.json。

            缓存与输出:
              --cache-dir <目录>     元素与 OCR 缓存共用根目录（覆盖 settings.json）
              --no-cache             本次运行同时禁用元素与 OCR 磁盘缓存
              -o, --output <文件>    将 JSON 结果写入文件（UTF-8），默认输出到标准输出
              --compact              输出紧凑 JSON（默认缩进格式）
              --data-dir <目录>      指定数据目录（settings.json、Models、日志与默认缓存）
              -h, --help             显示帮助
              -V, --version          显示版本

            示例:
              lingo-cli info
              lingo-cli analyze screenshot.png
              lingo-cli analyze screenshot.png --ocr
              lingo-cli analyze screenshot.png --elements --no-fusion
              lingo-cli analyze screenshot.png --ocr --elements -o result.json
              lingo-cli screenshot
              lingo-cli screenshot --ocr --language zh-Hans-CN
              lingo-cli screenshot --elements --no-fusion
              lingo-cli screenshot --fullscreen --screen primary
              lingo-cli screenshot --region 0,0,1280,720 --screen primary
              lingo-cli screenshot --screen all --fullscreen --backend cpu
              lingo-cli screenshot --window-process Weixin --ocr --save-image wechat.png
              lingo-cli gui --file actions.json
              lingo-cli gui --file actions.json --dry-run --compact
              lingo-cli gui --json '{"steps":[{"action":"cursor"}]}'
              Get-Content actions.json -Raw | lingo-cli gui --stdin

            缓存说明:
              元素结果按像素内容、模型和检测参数生成 SHA-256 指纹持久化；OCR 结果按区域
              像素、几何与语言持久化到同一缓存根目录的 ocr 子目录。重复输入命中缓存时
              直接返回（cacheHit=true）。可用 --cache-dir、settings.json 的
              elementCacheDirectory 或环境变量 LINGO_ELEMENT_CACHE_DIR 配置缓存目录。

            模型说明:
              本工具不内置 icon_detect_v3.onnx。请将模型放到 lingo-cli.exe 同级
              Models\icon_detect_v3.onnx，或使用 --model、settings.json 的 elementModelPath、
              环境变量 LINGO_ICON_MODEL 指定。仅 --ocr 模式不需要模型。
            """);
    }
}
