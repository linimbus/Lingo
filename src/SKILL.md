---
name: lingo-cli
description: Windows built-in local vision (OCR + UI element detection) and GUI automation with one compact JSON action chain. Use for local-image or live-screen observation, window control, mouse/keyboard/clipboard actions and wait-for conditions. The same JSON is accepted by the MCP tool lingo_run_chain.
---

# lingo-cli / lingo-mcp 动作链

所有能力通过**一个 JSON 动作链**执行。CLI：`lingo-cli actions.json` 或 stdin；MCP：调用 `lingo_run_chain`，参数就是下文的 JSON 根对象。

## 顶层 JSON

```json
{
  "vision": { "language": "zh-CN", "backend": "auto", "cache": true },
  "window": { "process": "notepad" },
  "delayMs": 100,
  "stopOnError": true,
  "steps": [
    { "action": "observe" },
    { "action": "click", "x": 120, "y": 220 },
    { "action": "type", "text": "hello", "submit": "Enter" }
  ]
}
```

- `steps` 必填，1~1000 步。
- `vision`：全局视觉配置，可被单步 `vision` 覆盖。OCR 基于 PP-OCRv5/PP-OCRv6 多档位模型（`ocrModelTier`: `small` 默认=PP-OCRv6 small / `mobile`=PP-OCRv5 mobile 快速 / `server`=PP-OCRv5 server 高精度），与元素识别共用 ONNX Runtime 后端（`backend`: `auto` 默认 DirectML GPU 优先并自动回退 CPU），推理会话在最后一次调用后空闲 60 分钟释放（`inferenceCacheIdleMinutes`: 0 表示不清理）。
- `window`：全局窗口选择器，可被单步 `window` 覆盖。
- `delayMs`：步骤间默认延迟（毫秒，或 `{ "min": 0, "max": 200 }`）。
- `stopOnError`：默认 `true`。
- `timeoutMs`：整条链超时（可选）。
- 其余低频/调试选项由服务配置管理，无需写入模型默认输出。

## 动作

| action | 字段 |
| --- | --- |
| `observe` | `mode`: `all`/`windows`/`env`（默认 `all`，OCR 与元素融合在一次识别中）；`query` 同时过滤 OCR 文本与元素；`window`/`screen`/`region`/`image`/`fullscreen`/`savePath` |
| `click` | `x`、`y`（省略点击当前位置）、`button`: `left`/`right`/`middle`、`count`、`modifiers`、`holdMs` |
| `move` | `x`、`y`、`durationMs`（带 durationMs 为悬停） |
| `drag` | `from`/`to` 点对象、`button`、`modifiers`、`durationMs`、`holdMs` |
| `scroll` | `delta`、`horizontal`、可选 `x`、`y` |
| `type` | `text`、可选 `submit`（如 `Enter`） |
| `key` | `keys`（如 `Ctrl+S`）、`repeat`、`holdMs` |
| `launch` | `target`、`args`、`cwd`、`wait`: `{ "process", "title" }`、`focus`（默认 `true`）、`timeout` |
| `window` | `operation`: `focus`/`close`/`minimize`/`maximize`/`restore`/`move`/`resize`；`window`；移动/缩放用 `x`/`y`/`width`/`height` |
| `wait-for` | `window` 或 `text`/`element` 至少一个；`gone`、`timeout`、`poll` |
| `clipboard` | `operation`: `get`/`setText`/`setFiles`/`clear`/`paste`；`text` 或 `files` |
| `wait` | `ms` |
| `file` | `operation`: `write`/`mkdir`/`rename`/`delete`；`path`、`to`、`content`、`mode`: `create`/`overwrite`/`append`、`encoding`、`parents`、`overwrite`、`recursive` |

窗口选择器对象：`{ "process": "...", "title": "...", "class": "...", "hwnd": "0x..." }`，字段均可选。

视觉区域：`region`: `{ "x": 0, "y": 0, "width": 1280, "height": 720 }`。

## 示例

### 1. 一次观察当前界面

```json
{ "steps": [ { "action": "observe" } ] }
```

### 2. 观察并筛选文字或元素

```json
{ "steps": [ { "action": "observe", "query": "保存" } ] }
```

### 3. 查找包含“保存”的元素并点击

```json
{
  "steps": [
    { "action": "observe", "query": "保存" },
    { "action": "click", "x": 640, "y": 480 }
  ]
}
```

### 4. 启动 Word 并自动等待、聚焦

```json
{
  "steps": [
    { "action": "launch", "target": "winword.exe", "wait": { "process": "WINWORD" } }
  ]
}
```

### 5. 操作记事本并提交

```json
{
  "window": { "process": "notepad" },
  "steps": [
    { "action": "window", "operation": "focus" },
    { "action": "type", "text": "hello", "submit": "Enter" },
    { "action": "observe" }
  ]
}
```

### 6. 等待窗口/文字/元素出现

```json
{
  "steps": [
    { "action": "wait-for", "window": { "title": "记事本" }, "timeout": 10000 },
    { "action": "wait-for", "text": "保存成功", "timeout": 5000 }
  ]
}
```

### 7. 复制粘贴

```json
{
  "steps": [
    { "action": "clipboard", "operation": "setText", "text": "hello" },
    { "action": "clipboard", "operation": "paste" }
  ]
}
```

### 8. 文件管理

```json
{
  "steps": [
    { "action": "file", "operation": "mkdir", "path": "D:\\work\\demo", "parents": true },
    { "action": "file", "operation": "write", "path": "D:\\work\\demo\\note.txt", "mode": "create", "content": "hello" },
    { "action": "file", "operation": "write", "path": "D:\\work\\demo\\note.txt", "mode": "append", "content": "\nworld" },
    { "action": "file", "operation": "rename", "path": "D:\\work\\demo\\note.txt", "to": "D:\\work\\demo\\new.txt" },
    { "action": "file", "operation": "delete", "path": "D:\\work\\demo\\new.txt" }
  ]
}
```

文件动作受 `fileRoots`（`settings.json` 或环境变量 `LINGO_FILE_ROOTS`，分号分隔）限制；未配置时禁止操作系统目录（Windows、Program Files、ProgramData 等）。

## 返回结果

动作链返回 `ok`、`action: "chain"`、`stepCount`、`completed`、`failed`、`elapsedMs` 和 `steps[]`。每个步骤包含 `action`、`ok`、`elapsedMs`，失败时包含 `error`。

`observe` 默认一次返回截图/窗口信息、OCR 文本与融合元素、窗口列表；OCR 不再单独作为 mode，使用 `query` 可同时过滤 OCR 行和元素；`mode: "windows"` 只返回环境与窗口列表，`mode: "env"` 只返回环境信息。
