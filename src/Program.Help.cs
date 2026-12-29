namespace LingoCli;

public static partial class Program
{
    private static void PrintHelp()
    {
        Console.WriteLine(
            """
            用法:
              lingo-cli [actions.json]         读取单个 JSON 文件并执行动作链
              Get-Content actions.json -Raw | lingo-cli
                                              无参数时从标准输入读取 JSON
              lingo-cli --help | --version

            说明:
              所有操作统一通过一个 JSON 动作链完成。
              JSON 顶层必须是对象，必须包含非空 steps 数组（最多 1000 步）。
              所有参数（dryRun、output、compact、stopOnError、延迟、超时、模型、语言、
              缓存、OCR/元素检测与截图目标等）均通过 JSON 字段传递。

            顶层配置:
              dataDir               数据目录（settings.json、Models、默认缓存）
              dryRun                true 时只校验并返回各步骤计划，不执行截图/OCR/元素检测/输入
              output                将最终 JSON 结果写入文件（UTF-8）；省略则输出到标准输出
              compact               true 输出紧凑 JSON
              stopOnError           默认 true；false 时某步失败后继续后续步骤
              delayBetweenMs        步骤间默认延迟：毫秒整数或 {"min":整数,"max":整数}
              defaultDelayMs        delayBetweenMs 的别名
              timeoutMs             整条动作链超时（1-3600000 毫秒）
              allowActions          动作白名单（字符串数组或逗号分隔字符串）
              denyActions           动作黑名单（字符串数组或逗号分隔字符串）
              blockDangerousKeys    禁止 Win 键、Alt+F4 等危险组合键
              language / languageTag 默认 OCR 语言
              model                 默认元素检测模型路径
              ocrModelTier          默认 OCR 档位：small（默认，PP-OCRv6 small）/ mobile（PP-OCRv5 mobile）/ server（PP-OCRv5 server）
              ocrModelDirectory     默认 OCR 模型目录（空则搜索 Models\ocr）
              inferenceCacheIdleMinutes 推理模型空闲回收分钟数（默认 60，0=不清理）
              cacheDir              元素与 OCR 缓存共用根目录
              noCache               禁用元素与 OCR 缓存
              backend               OCR/元素共用推理后端：auto / cpu / directml
              inputSize             默认元素检测输入尺寸（320-1280，32 的倍数）
              confidence            默认元素置信度阈值（0.01-0.99）
              iou                   默认 NMS IoU 阈值（0.05-0.95）
              maxDetections         默认最大元素数量（1-300）

            steps[] 每步:
              action（必填），可选 delayBeforeMs / delayAfterMs / delayMs、dryRun、
              expectProcess / expectTitle / expectClass / expectHwnd（执行前校验前台窗口）

            支持 action:
              windows / focus / launch / close / minimize / maximize / restore /
              window-move / window-resize / cursor / move / hover / click / dblclick /
              rightclick / mousedown / mouseup / drag / scroll / type / key / keydown /
              keyup / clipboard / paste / wait / wait-for /
              screenshot / ocr / find-text / elements / find-element / analyze / info

            常用字段:
              窗口: process/title/class/hwnd/timeout/poll/all
              点击: x/y/button/count/modifiers/holdMs；拖拽: from/to 或 x1/y1/x2/y2/durationMs
              滚动: delta/horizontal/x/y；输入: text/textFile/base64/intervalMs
              剪贴板: operation/clear/setText/setFile/setFiles；粘贴: text/textFile/base64/files
              等待条件: text/elementLabel/gone/timeout/poll/screen/region/language/model/backend/inputSize
              截图: screen/region/fullscreen/window 选择器/windowCapture(screen|print)/savePath
              OCR: language/region/window 选择器/savePath/noCache
              查找文字: query/matchMode(contains|exact|regex)/ignoreCase/maxResults
              元素检测: fusion/noFusion/region/window 选择器/model/backend/inputSize/confidence/iou/maxDetections
              查找元素: label/text/type 至少一个，其余同元素检测
              综合识别: analyze 支持 image（本地图片）或 screen/region/window 选择器；
                ocr/elements/fusion 控制输出（默认 OCR + 元素融合），其余参数同 OCR/元素检测
              环境信息: info 返回 version、ocrLanguages、ocrModelTier、ocrModelAvailable、
                推理缓存配置与命中状态、screens、virtualScreen、元素模型与缓存状态

            坐标说明:
              视觉类动作（screenshot/ocr/find-text/elements/find-element/analyze）
              指定窗口选择器时截取该窗口，否则截取 screen（默认 primary）及可选 region；
              指定 image 时分析本地图片。返回的 OCR/元素坐标包含 originX/originY 以及
              screenX/screenY/screenCenterX/screenCenterY，可直接用作 click/move 的屏幕坐标。
              坐标动作执行前会校验是否位于虚拟屏幕范围内；动作链 JSON Schema 见
              docs/gui-chain.schema.json。

            缓存说明:
              元素结果按像素内容、模型和检测参数生成 SHA-256 指纹持久化；OCR 结果按区域
              像素、几何、语言、精度档位、模型指纹与后端持久化到同一缓存根目录的 ocr
              子目录。重复输入命中缓存时直接返回（cacheHit=true）。可用 cacheDir、
              settings.json 的 elementCacheDirectory 或环境变量 LINGO_ELEMENT_CACHE_DIR
              配置缓存目录。OCR/元素 ONNX Runtime 会话按最后一次推理调用后空闲
              inferenceCacheIdleMinutes 分钟回收（默认 60，0 表示不清理）。

            模型说明:
              OCR 使用 PP-OCRv5/PP-OCRv6 多档位 ONNX 模型（Models\ocr\*，small/mobile/server），
              元素识别使用 icon_detect_v3.onnx，两者统一随模型包提供且共用推理后端。
              元素模型可使用 JSON 的 model、settings.json 的 elementModelPath、环境变量
              LINGO_ICON_MODEL 指定；OCR 模型可使用 ocrModelTier / ocrModelDirectory、
              settings.json 的 ocrModelTier / ocrModelDirectory、环境变量
              LINGO_OCR_TIER / LINGO_OCR_MODEL_DIR 指定。默认 DirectML GPU 优先并自动回退 CPU。

            示例:
              lingo-cli actions.json
              Get-Content actions.json -Raw | lingo-cli
            """);
    }
}
