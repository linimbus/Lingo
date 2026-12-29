# PP-OCRv5 / PP-OCRv6 ONNX 模型目录

本目录包含 LingO 多档位文字识别模型，统一由 `Microsoft.ML.OnnxRuntime` 执行，与元素识别模型共用 DirectML（GPU 优先、自动回退 CPU）推理后端和 60 分钟空闲缓存回收机制。

## 档位与文件

| `ocrModelTier` | 模型版本 | 文本检测 | 文本识别 | 字符表回退 | 说明 |
| --- | --- | --- | --- | --- | --- |
| `small`（默认） | PP-OCRv6 small | `PP-OCRv6_det_small.onnx` | `PP-OCRv6_rec_small.onnx` | `ppocrv6_dict.txt` | 默认档位，中英日等混合，兼顾速度与精度 |
| `mobile` | PP-OCRv5 mobile | `ch_PP-OCRv5_det_mobile.onnx` | `ch_PP-OCRv5_rec_mobile.onnx` | `ppocrv5_dict.txt` | 轻量快速档 |
| `server` | PP-OCRv5 server | `ch_PP-OCRv5_det_server.onnx` | `ch_PP-OCRv5_rec_server.onnx` | `ppocrv5_dict.txt` | 高精度档，模型较大 |

三个档位共用方向分类模型：`ch_ppocr_mobile_v2.0_cls_infer.onnx`（0°/180°）。

## 模型来源与校验

来源：RapidOCR Model Zoo v3.10.0（原始模型来自 PaddleOCR PP-OCRv5 / PP-OCRv6，Apache License 2.0）。

- 下载根地址：`https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/`
- 字符表根地址：`https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/paddle/`

| 文件 | 大小 | SHA256 |
| --- | --- | --- |
| `PP-OCRv6_det_small.onnx` | 9,929,594 | `090f04abcd9d9a7498bc4ebf677e4cb9bdce1fe4197ddb7e529f1ef44e1ff94f` |
| `PP-OCRv6_rec_small.onnx` | 21,234,383 | `6f327246b50388f3c176ae304bd95767ea6dc0c9ae92153ef8cbe210b3c14884` |
| `ch_PP-OCRv5_det_mobile.onnx` | 4,819,576 | `4d97c44a20d30a81aad087d6a396b08f786c4635742afc391f6621f5c6ae78ae` |
| `ch_PP-OCRv5_rec_mobile.onnx` | 16,631,306 | `5825fc7ebf84ae7a412be049820b4d86d77620f204a041697b0494669b1742c5` |
| `ch_PP-OCRv5_det_server.onnx` | 88,118,768 | `0f8846b1d4bba223a2a2f9d9b44022fbc22cc019051a602b41a7fda9667e4cad` |
| `ch_PP-OCRv5_rec_server.onnx` | 84,577,022 | `e09385400eaaaef34ceff54aeb7c4f0f1fe014c27fa8b9905d4709b65746562a` |
| `ch_ppocr_mobile_v2.0_cls_infer.onnx` | 585,532 | `e47acedf663230f8863ff1ab0e64dd2d82b838fceb5957146dab185a89d6215c` |
| `ppocrv5_dict.txt` | 74,012 | `d1979e9f794c464c0d2e0b70a7fe14dd978e9dc644c0e71f14158cdf8342af1b`（v5 识别模型内嵌字符表，文件为回退） |
| `ppocrv6_dict.txt` | 74,947 | `b5f2bfe2bdd9448429e3e82b51c789775d9b42f2403d082b00662eb77e401c5d`（v6 small 识别模型内嵌字符表，文件为回退） |

许可：Apache License 2.0，见同目录 `LICENSE-PaddleOCR.txt` 与 `LICENSE-RapidOCR.txt`。

## 配置方式

- CLI / 动作链 JSON：`vision.ocrModelTier`（或步骤内 `ocrModelTier`）= `small` / `mobile` / `server`。
- 环境变量：`LINGO_OCR_TIER=small|mobile|server`，`LINGO_OCR_MODEL_DIR=<目录>`。
- `settings.json`：`ocrModelTier`、`ocrModelDirectory`。
- MCP 设置界面：「OCR 精度」下拉选择 `small` / `mobile` / `server`，可同时配置 OCR 模型目录。

默认查找程序目录 `Models\ocr`、应用数据目录 `Models\ocr`。旧版 PP-OCRv4 模型仅在自定义模型目录缺少 v5/v6 文件时作为 `mobile` / `server` 的兼容回退。
