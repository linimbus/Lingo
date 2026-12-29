# ONNX 模型目录（元素识别 + PP-OCRv5/PP-OCRv6）

本目录用于打包 `lingo-models-<版本>.zip`，其中包含元素识别模型 `icon_detect_v3.onnx`，以及 `ocr/` 子目录下的多档位 OCR 模型：`small`（默认，PP-OCRv6 small）、`mobile`（PP-OCRv5 mobile）与 `server`（PP-OCRv5 server）。PP-OCR 模型清单、来源与 SHA256 见 [`ocr/README.md`](ocr/README.md)。

## 图标检测模型

官方模型来源（Microsoft OmniParser v2，MIT License）：

- Hugging Face：`https://huggingface.co/microsoft/OmniParser-v2.0/blob/main/icon_detect_v3/model.pt`
- GitHub：`https://github.com/microsoft/OmniParser`
- 模型卡说明 `icon_detect_v3` 基于 MIT 许可的 YOLOv9-E（MultimediaTechLab/YOLO），模型权重为 MIT License，许可文本见 `LICENSE-icon_detect_v3.txt`。

官方 `icon_detect_v3/model.pt` 是 TorchScript 模型（输入 `[1,3,H,W]`，每层stride输出 logits 与 distance 共 6 个张量），不能直接用 Ultralytics 导出。使用：

```powershell
python scripts\export_icon_model.py --pt icon_detect_v3.pt
```

脚本会自动识别 TorchScript 官方模型并导出为 ONNX（动态 H/W、固定 batch=1），生成 sidecar JSON，并用 ONNX Runtime 与 PyTorch 对比输出数值。也可以从 HuggingFace 直接用代理下载：

```powershell
curl.exe -x http://192.168.3.3:8090 -L -o icon_detect_v3.pt `
  "https://huggingface.co/microsoft/OmniParser-v2.0/resolve/main/icon_detect_v3/model.pt"
```

将导出的文件放到此目录：

- `icon_detect_v3.onnx`：由 `scripts\export_icon_model.py` 从 `icon_detect_v3.pt` 导出（动态 H/W、固定 batch=1）
- `icon_detect_v3.json`（可选，导出脚本自动生成）：类别名称与输出格式配置

模型放入后重新构建，项目会把它复制到输出目录的 `Models\` 子目录并随发布包一起打包。

也可以不放在程序目录，改用以下方式指定：

- `settings.json` 中的 `elementModelPath`
- 环境变量 `LINGO_ICON_MODEL`

运行时默认优先查找程序目录 `Models\icon_detect_v3.onnx`，也支持应用数据目录 `Models\icon_detect_v3.onnx`。

支持的后处理配置（sidecar JSON）：

```json
{
  "classNames": ["icon"],
  "inputSize": 640,
  "dynamic": true,
  "stride": 32,
  "outputFormat": "auto",
  "boxFormat": "xywh_pixels",
  "hasObjectness": false,
  "nmsIncluded": false,
  "version": "v3"
}
```

- `outputFormat`：`auto` / `yolov9_multi`（官方 v3 的 3 stride × logits/dist 6 输出） / `yolov9_raw` / `end2end`
- `strides`：官方多输出模型的 stride 列表，默认 `[8,16,32]`
- `boxFormat`：单输出 raw 模型使用，`xywh_pixels`（默认） / `xywh_normalized` / `xyxy_pixels` / `xyxy_normalized`
- `hasObjectness`：单输出 raw 通道是否包含 objectness（YOLOv9 某些导出）
- `nmsIncluded`：ONNX 是否已内嵌 NMS（`end2end` 时每行 `[x1,y1,x2,y2,score,class]`）

官方 v3 sidecar 示例：

```json
{
  "classNames": ["icon"],
  "inputSize": 640,
  "dynamic": true,
  "strides": [8, 16, 32],
  "outputFormat": "yolov9_multi",
  "hasObjectness": false,
  "nmsIncluded": false,
  "version": "<sha256-prefix>"
}
```
