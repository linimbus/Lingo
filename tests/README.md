# lingo-mcp tests

Black-box MCP server tests live in `tests/run-mcp-tests.ps1`. The script starts `lingo-mcp.exe --headless` with a temporary `mcp.json`, verifies one-time import into SQLite (`lingo.db`), automatic token generation, Basic/Bearer auth, MCP initialize/tools/list/tools/call JSON-RPC flows, shared settings persisted in the `app_settings` table (no `settings.json` is written), and JSON error semantics. `tests/McpDbTool` is a small `Microsoft.Data.Sqlite` helper used by the script to query the temporary databases.

Action-chain capability tests live in `tests/run-chain-tests.ps1`. The script starts `lingo-mcp.exe --headless`, calls `lingo_run_chain` over HTTP for each JSON action chain, and validates chain output, OCR, element detection, coordinates and action behavior.

## Run

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tests\run-mcp-tests.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File tests\run-chain-tests.ps1
```

Options for `run-chain-tests.ps1`:

```powershell
# Test a specific MCP executable
powershell -NoProfile -ExecutionPolicy Bypass -File tests\run-chain-tests.ps1 -Exe D:\path\lingo-mcp.exe

# Test with an explicit model file
powershell -NoProfile -ExecutionPolicy Bypass -File tests\run-chain-tests.ps1 -Model D:\path\icon_detect_v3.onnx

# Keep generated fixtures and temporary files for debugging
powershell -NoProfile -ExecutionPolicy Bypass -File tests\run-chain-tests.ps1 -KeepTemp

# Skip live desktop capture tests (for headless / CI environments)
powershell -NoProfile -ExecutionPolicy Bypass -File tests\run-chain-tests.ps1 -SkipScreenshot
```

- Agent 核心测试：`dotnet run --project tests\AgentTests\AgentTests.csproj`（覆盖 SQLite 配置 / 会话持久化、数据库备份与 JSON 导出 / 导入、任务轨迹压缩/快照与纠错要点学习、上下文压缩裁剪、DPAPI 加密、SQLite 动作链记忆 CRUD/检索、动作安全校验、敏感动作策略、语义校验、token 预算、MCP 不确定性标记等）。

- Exit code `0`: all non-skipped tests passed.
- Exit code `1`: at least one test failed.
- If the MCP executable is not found, the scripts run `dotnet build src\Mcp\Lingo.Mcp.csproj -c Debug` automatically.
- Both scripts accept `-Exe <path>` / `-KeepTemp`.
- If `models\icon_detect_v3.onnx` and `LINGO_ICON_MODEL` are both unavailable, element-related positive tests are reported as `SKIP` instead of failing.
- OCR tests require the PP-OCRv5/PP-OCRv6 model pack (`small` / `mobile` / `server`) under `models\ocr` (or `LINGO_OCR_MODEL_DIR` pointing to it); the scripts set `LINGO_OCR_MODEL_DIR` automatically when `models\ocr` exists.
- Screenshot tests require an interactive Windows desktop session.

## Coverage

- Action chain contract: JSON input validation (missing/empty steps, unknown root field, old option names), `compact` output.
- Action chain behavior: JSON `dryRun` plans, delay ranges, `stopOnError`, unknown actions, `allowActions`/`denyActions`, dangerous key blocking, root defaults applied to steps.
- Visual actions: `ocr`/`find-text`/`elements`/`find-element` dry-run plans and validation; live OCR and element detection through action chains (skipped with `-SkipScreenshot` or when OCR/model unavailable); removed `screenshot` action is rejected and screenshot/savePath fields are absent.
- OCR: English fixture recognition, region cropping with absolute coordinates, compact output, SQLite cache hit.
- Element detection: `analyze` elements-only without fusion, default combined OCR + elements output, region detection coordinates, backend metadata, element box validity.
- Live capture: region OCR, `screen: "all"` OCR, `fullscreen` OCR, elements-only and default combined OCR/elements output (no screenshot files or screenshot metadata).
- Fixture comparisons: each fixture image under `tests/fixtures/screenshots/` is analyzed twice (OCR only, then OCR + elements) and the JSON result is compared with the expectation in `tests/fixtures/expected/` (required OCR text fragments, minimum line/word counts, image bounds, element count range, required element labels/types, detection processing metadata).
- Environment: `info` action JSON fields.
- MCP server: `/health`, random token persistence, unauthorized rejection, Bearer auth, `initialize`/notification, `tools/list` schema contract (5 tools: `lingo_run_chain`, `lingo_chain_save`/`lingo_chain_list`, `lingo_record_list`/`lingo_record_get`; removed record tools must not be listed), `lingo_run_chain` JSON input/output, default cache settings, dry-run visual chain and JSON-RPC error mapping.
- Action chain library (`action_chain_store`): `lingo_chain_save` stores a chain with `name`/`description` metadata and returns a unique `chain_<timestamp>_<hex>` id, generates a default name when omitted, rejects missing/empty `steps` with `invalid_arguments`, returns unique ids across saves; providing an existing `chainId` overwrites the stored chain under the same id (`overwritten: true`, updated name/description/step count visible via `lingo_chain_list`, no new row) while a missing `chainId` fails with `not_found`; `lingo_chain_list` returns stored ids, names, descriptions and step counts with `limit`/`offset`; a chain carrying `name`/`description` metadata still executes via `lingo_run_chain` (metadata ignored at runtime).
- Scheduled tasks and history logs (`scheduled_tasks_and_app_logs`): the data database contains the `scheduled_tasks` and `app_logs` tables; a `scheduled_tasks` row persists with its schedule fields and can be deleted; `app_logs` contains `chain` execution entries (written by the shared chain bridge) and `system` lifecycle entries, every row carries a valid `timestamp_ms` and a constrained `level` (INFO/WARN/ERROR).
- Operation recording (`operation_recording_query_contract`): recording start/stop is local-only (settings window), so MCP only exposes `lingo_record_list` and `lingo_record_get`. The test verifies `lingo_record_list` returns `ok/total/limit/offset/records`, `lingo_record_get` returns `not_found` for a missing id and for an empty database, the removed tools (`lingo_record_start`/`lingo_record_stop`/`lingo_record_status`/`lingo_record_download`) return JSON-RPC `-32602 Unknown tool`, and `GET /recordings/{id}/download` returns 404 (route removed).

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
