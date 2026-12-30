# lingo-cli / lingo-mcp tests

Black-box CLI contract and capability tests live in `tests/run-tests.ps1`. The script invokes the real `lingo-cli.exe` with unified JSON action chains (file or stdin), validates exit codes, JSON shape, coordinates and action behavior.

Black-box MCP server tests live in `tests/run-mcp-tests.ps1`. The script starts `lingo-mcp.exe --headless` with a temporary `mcp.json`, verifies automatic token generation, Basic/Bearer auth, MCP initialize/tools/list/tools/call JSON-RPC flows, default OCR/element cache settings and JSON error semantics.

## Run

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tests\run-tests.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File tests\run-mcp-tests.ps1
```

Options:

```powershell
# Test a specific executable
powershell -NoProfile -ExecutionPolicy Bypass -File tests\run-tests.ps1 -Exe D:\path\lingo-cli.exe

# Test with an explicit model file
powershell -NoProfile -ExecutionPolicy Bypass -File tests\run-tests.ps1 -Model D:\path\icon_detect_v3.onnx

# Keep generated fixtures and temporary files for debugging
powershell -NoProfile -ExecutionPolicy Bypass -File tests\run-tests.ps1 -KeepTemp

# Skip live desktop capture tests (for headless / CI environments)
powershell -NoProfile -ExecutionPolicy Bypass -File tests\run-tests.ps1 -SkipScreenshot
```

- Agent 核心测试：`dotnet run --project tests\AgentTests\AgentTests.csproj`（覆盖 SQLite 配置 / 会话持久化、数据库备份与 JSON 导出 / 导入、任务轨迹压缩/快照与纠错要点学习、上下文压缩裁剪、DPAPI 加密、SQLite 动作链记忆 CRUD/检索、动作安全校验、敏感动作策略、语义校验、token 预算、MCP 不确定性标记等）。

- Exit code `0`: all non-skipped tests passed.
- Exit code `1`: at least one test failed.
- If the CLI executable is not found, the script runs `dotnet build src\Lingo.csproj -c Debug` automatically.
- The MCP test script similarly accepts `-Exe <path>` / `-KeepTemp` and builds `src\Mcp\Lingo.Mcp.csproj` if `lingo-mcp.exe` is missing.
- If `models\icon_detect_v3.onnx` and `LINGO_ICON_MODEL` are both unavailable, element-related positive tests are reported as `SKIP` instead of failing.
- OCR tests require the PP-OCRv5/PP-OCRv6 model pack (`small` / `mobile` / `server`) under `models\ocr` (or `LINGO_OCR_MODEL_DIR` pointing to it); CLI tests set `LINGO_OCR_MODEL_DIR` automatically when `models\ocr` exists.
- Screenshot tests require an interactive Windows desktop session.

## Coverage

- Unified CLI contract: `--help`/`--version`, single JSON file path input, no-argument stdin input, invalid positional arguments and unknown options rejected, invalid/missing JSON and root field validation.
- Action chain: JSON `dryRun` plans, delay ranges, `stopOnError`, unknown actions, `allowActions`/`denyActions`, dangerous key blocking, root defaults applied to steps.
- Visual actions: `ocr`/`find-text`/`elements`/`find-element` dry-run plans and validation; live OCR and element detection through action chains (skipped with `-SkipScreenshot` or when OCR/model unavailable); removed `screenshot` action is rejected and screenshot/savePath fields are absent.
- OCR: English fixture recognition, region cropping with absolute coordinates, `output` file and `compact`, disk cache hit.
- Element detection: `analyze` elements-only without fusion, default combined OCR + elements output, region detection coordinates, backend metadata, element box validity.
- Live capture: region OCR, `screen: "all"` OCR, `fullscreen` OCR, elements-only and default combined OCR/elements output (no screenshot files or screenshot metadata).
- Fixture comparisons: each fixture image under `tests/fixtures/screenshots/` is analyzed twice (OCR only, then OCR + elements) and the CLI JSON result is compared with the expectation in `tests/fixtures/expected/` (required OCR text fragments, minimum line/word counts, image bounds, element count range, required element labels/types, detection processing metadata).
- Environment: `info` action JSON fields.
- MCP server: `/health`, random token persistence, unauthorized rejection, Bearer auth, `initialize`/notification, `tools/list` schema contract, `lingo_run_chain` CLI-compatible JSON input/output, default cache settings, dry-run visual chain and JSON-RPC error mapping.

The script also generates small temporary OCR/UI fixtures at runtime for the basic capability tests.

## Screenshot fixtures

Saved fixtures:

- `tests/fixtures/screenshots/dashboard-en.png` (1280x800): English sales dashboard with sidebar, KPI cards, bar chart, progress bars and orders table.
- `tests/fixtures/screenshots/dashboard-zh.png` (1280x800): Chinese order-management dashboard with sidebar, KPI cards, chart, todo list and orders table.
- `tests/fixtures/screenshots/login-en.png` (900x700): English sign-in card with form fields, buttons and links.

Related files:

- `tests/fixtures/pages/*.html`: source HTML pages used to capture the screenshots (rendered in Edge at fixed viewports via a local HTTP server).
- `tests/fixtures/expected/*.json`: expected OCR fragments, counts, element count ranges, labels and types for each screenshot fixture.

To add a new screenshot case, save the PNG under `tests/fixtures/screenshots/` and add a corresponding `*.json` expectation file under `tests/fixtures/expected/`; the runner discovers it automatically.
