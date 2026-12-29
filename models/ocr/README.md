# PP-OCRv4 ONNX 模型目录

本目录包含 LingO 使用的 PP-OCRv4 多精度文字识别模型，统一由 `Microsoft.ML.OnnxRuntime` 执行，与元素识别模型共用 DirectML（GPU 优先、自动回退 CPU）推理后端和 60 分钟空闲缓存回收机制。

## 模型文件

| 文件 | 精度档位 | 任务 | 大小 | 来源 SHA256 |
| --- | --- | --- | --- | --- |
| `ch_PP-OCRv4_det_infer.onnx` | mobile（快速，默认） | 文本检测 | 4,745,517 | `d2a7720d45a54257208b1e13e36a8479894cb74155a5efe29462512d42f49da9` |
| `ch_PP-OCRv4_rec_infer.onnx` | mobile（快速，默认） | 文本识别（内嵌字符表） | 10,857,958 | `48fc40f24f6d2a207a2b1091d3437eb3cc3eb6b676dc3ef9c37384005483683b` |
| `ch_PP-OCRv4_det_server_infer.onnx` | server（高精度） | 文本检测 | 113,352,104 | `cfa39a3f298f6d3fc71789834d15da36d11a6c59b489fc16ea4733728012f786` |
| `ch_PP-OCRv4_rec_server_infer.onnx` | server（高精度） | 文本识别（内嵌字符表） | 90,530,732 | `6a2676219be9907c7fc9cf61ebaa843bf2898777def567925b78886fcd90c07a` |
| `ch_ppocr_mobile_v2.0_cls_infer.onnx` | 共用 | 文本方向分类（0°/180°） | 585,532 | `e47acedf663230f8863ff1ab0e64dd2d82b838fceb5957146dab185a89d6215c` |
| `ppocr_keys_v1.txt` | 共用 | 字符表回退文件 | 26,249 | PaddleOCR PP-OCRv4 `ppocr_keys_v1.txt` |

模型来源（RapidOCR Model Zoo v3.4.0，原始模型来自 PaddleOCR PP-OCRv4）：

- 下载根地址：`https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.4.0/onnx/PP-OCRv4/`
- 字符表：`https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.4.0/paddle/PP-OCRv4/rec/ch_PP-OCRv4_rec_infer/ppocr_keys_v1.txt`
- 许可：Apache License 2.0，见同目录 `LICENSE-PaddleOCR.txt` 与 `LICENSE-RapidOCR.txt`。

## 本地加载

- 默认查找程序目录 `Models\ocr` 与应用数据目录 `Models\ocr`。
- 可在 `settings.json` 设置 `ocrModelDirectory`，或在 MCP 设置界面配置 OCR 模型目录。
- 可通过 `settings.json` 的 `ocrModelTier`（`mobile` / `server`）或 MCP 设置界面切换精度档位。
- 可用环境变量 `LINGO_OCR_MODEL_DIR` 覆盖目录、`LINGO_OCR_TIER` 覆盖档位（便于自动化测试）。
