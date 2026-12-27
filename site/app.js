(function () {
  "use strict";

  const translations = {
    zh: {
      "meta.title": "LinGo · 本地视觉 GUI 自动化 CLI、MCP 与桌面 Agent",
      "meta.description": "LinGo：面向 AI Agent 的 Windows 本地视觉 GUI 自动化工具，提供 CLI、MCP 服务与独立桌面 Agent，以统一 JSON 动作链连接屏幕感知与桌面操作。",
      "a11y.skip": "跳到主要内容",
      "a11y.nav": "主导航",
      "a11y.home": "LinGo 首页",
      "a11y.lang": "语言切换",
      "nav.strengths": "项目特点",
      "nav.workflow": "工作方式",
      "nav.mcp": "MCP 服务",
      "nav.agent": "Agent",
      "nav.download": "下载",
      "hero.eyebrow": "Windows · 本地优先 · 为 AI Agent 而生",
      "hero.sub": "面向 AI Agent 的 Windows 本地视觉 GUI 自动化 CLI、MCP 服务与独立桌面 Agent。",
      "hero.desc": "既可命令行调用，也能作为常驻 MCP 服务接入 AI 客户端，或使用独立桌面 Agent 以自然语言和语音驱动桌面任务；把屏幕感知、界面理解与鼠标键盘操作收进同一条 JSON 动作链，在本地完成从看见到执行的闭环。",
      "hero.download": "下载最新发布",
      "hero.learn": "了解工作方式",
      "hero.badge1": "完全本地运行",
      "hero.badge2": "无需云端 API",
      "hero.badge3": "统一 JSON 输入",
      "hero.badge4": "CLI / MCP / Agent",
      "hero.visualLabel": "JSON 动作链示意",
      "flow.perceive": "感知",
      "flow.understand": "理解",
      "flow.act": "执行",
      "strengths.kicker": "项目特点",
      "strengths.title": "为真实桌面自动化而设计",
      "strengths.lead": "一个本地视觉与动作链内核，同时服务 CLI、MCP 与桌面 Agent，让 AI Agent 在 Windows 桌面上看得见、点得准、可验证。",
      "modes.kicker": "一个内核，三种使用方式",
      "modes.lead": "CLI 面向脚本与自动化流水线，MCP 面向任意 AI 客户端，Agent 面向直接使用桌面界面；三者共享同一套本地视觉、JSON 动作链与 lingo-mcp 执行能力。",
      "modes.cli.tag": "使用方式 01",
      "modes.cli.title": "CLI 命令行模式",
      "modes.cli.desc": "面向终端与脚本的轻量调用方式：传入单个 JSON 文件或从 stdin 读取动作链，执行后返回结构化 JSON。",
      "modes.cli.point1": "JSON 文件或 stdin 输入，一次调用串联多步动作",
      "modes.cli.point2": "适合脚本、批量任务与自动化流水线",
      "modes.cli.point3": "结果输出到标准输出，或通过 output 写入文件",
      "modes.mcp.tag": "使用方式 02",
      "modes.mcp.title": "MCP 服务模式",
      "modes.mcp.desc": "面向 AI 客户端的常驻接入方式：通过 Streamable HTTP 暴露统一工具，CLI 与 Agent 都复用同一套动作链和结果结构。",
      "modes.mcp.point1": "POST /mcp 提供 JSON-RPC 2.0 与 tools/call",
      "modes.mcp.point2": "工具 lingo_run_chain 与 CLI 输入输出完全一致",
      "modes.mcp.point3": "支持 Basic Token 认证、托盘运行、开机自启与自动更新",
      "modes.agent.tag": "使用方式 03",
      "modes.agent.title": "Agent 桌面模式",
      "modes.agent.desc": "独立 WPF 桌面应用：用自然语言和语音下达任务，由 LLM 规划并通过 lingo-mcp 调用与 CLI 相同的动作链。",
      "modes.agent.point1": "多 LLM / 多 MCP / 多会话，按会话选择模型与服务",
      "modes.agent.point2": "Windows 系统语音、任务时间线、截图回放与人工接管",
      "modes.agent.point3": "SQLite 统一保存配置、会话、检查点与动作链长期记忆",
      "feature.local.title": "本地优先，隐私可控",
      "feature.local.desc": "文字识别与元素检测在设备端完成，不依赖云端视觉 API，敏感屏幕内容不出本机。",
      "feature.chain.title": "一条 JSON，串起感知与操作",
      "feature.chain.desc": "截屏、识别、定位、点击与输入在同一条动作链中连续完成，减少往返调用。",
      "feature.agent.title": "为 AI Agent 打造",
      "feature.agent.desc": "结构化 JSON 输入输出与清晰的步骤结果，方便模型规划、执行与校验。",
      "feature.windows.title": "扎根 Windows 桌面",
      "feature.windows.desc": "结合系统 OCR、窗口管理与 DirectML 加速，并支持 CPU 回退，适应不同硬件环境。",
      "feature.control.title": "可组合，更可控",
      "feature.control.desc": "步骤级延迟、超时与失败控制，让自动化流程更稳定、更易复现。",
      "feature.light.title": "三种入口，同一内核",
      "feature.light.desc": "CLI、MCP 与 Agent 共用同一套本地视觉、JSON 动作链与 lingo-mcp 执行能力，按场景选择脚本调用、客户端接入或桌面直接操作。",
      "workflow.kicker": "工作方式",
      "workflow.title": "看见、理解、执行，一次完成",
      "workflow.lead": "无论是 CLI 的单次动作链、MCP 客户端的工具调用，还是 Agent 的自然语言任务，都走同一条“感知 → 理解 → 执行”路径。",
      "workflow.one.title": "感知界面",
      "workflow.one.desc": "截取屏幕或窗口，读取文字，并识别按钮、图标等可交互元素。",
      "workflow.one.tag": "截屏 · OCR · 元素识别",
      "workflow.two.title": "理解与定位",
      "workflow.two.desc": "在统一的结果中查找目标文字或元素，直接获得可用的屏幕坐标。",
      "workflow.two.tag": "文本定位 · 元素定位",
      "workflow.three.title": "执行操作",
      "workflow.three.desc": "将点击、拖拽、滚动、输入与等待组合起来，完成稳定的 GUI 自动化。",
      "workflow.three.tag": "鼠标 · 键盘 · 窗口",
      "chain.input": "统一入口",
      "chain.inputSub": "CLI · MCP · Agent",
      "chain.engine": "统一动作链内核",
      "chain.engineSub": "本地视觉 · lingo-mcp",
      "chain.output": "结构化结果与桌面动作",
      "chain.outputSub": "JSON 结果 · GUI 操作",
      "mcp.kicker": "MCP 服务",
      "mcp.title": "CLI、Agent 与 AI 客户端共用的本地执行服务",
      "mcp.lead": "lingo-mcp 把本地视觉与 GUI 自动化封装成常驻 Streamable HTTP 服务：CLI 可单次调用，Agent 与任意支持 MCP 的 AI 客户端通过同一个 lingo_run_chain 工具接入，输入输出完全一致。",
      "mcp.f1.title": "与 CLI / Agent 完全一致的 JSON",
      "mcp.f1.desc": "工具 lingo_run_chain 接收与 CLI 相同的动作链根对象，Agent 也通过该工具执行动作并返回相同的结果与步骤状态。",
      "mcp.f2.title": "常驻 Streamable HTTP",
      "mcp.f2.desc": "提供 POST /mcp 的 JSON-RPC 2.0 接口，支持 initialize、tools/list 与 tools/call，服务可长期运行。",
      "mcp.f3.title": "Basic / Token 认证",
      "mcp.f3.desc": "支持用户名 + 随机生成 Token，也兼容 Bearer Token；可绑定本地、0.0.0.0 / :: 或系统 IPv4/IPv6 地址。",
      "mcp.f4.title": "简单设置界面，DPI 自适应",
      "mcp.f4.desc": "界面配置端口、认证、数据目录、缓存与更新；在 100%–250% 缩放下保持清晰可用。",
      "mcp.f5.title": "托盘常驻与开机自启",
      "mcp.f5.desc": "运行时只显示托盘图标、不占用任务栏；关闭设置窗口后继续在后台提供 MCP 服务。",
      "mcp.f6.title": "自动更新与模型校验",
      "mcp.f6.desc": "从 GitHub Release 按版本号更新软件，按逐文件 SHA256 比对模型；检测到更新时托盘图标才显示绿色升级箭头。",
      "mcp.strip1": "设置界面",
      "mcp.strip2": "托盘常驻",
      "mcp.strip3": "MCP 服务",
      "mcp.tag.ip": "IPv4 / IPv6",
      "mcp.tag.autostart": "开机自启",
      "mcp.tag.update": "自动更新",
      "agent.kicker": "Agent 桌面端",
      "agent.title": "Agent：基于同一套 MCP 能力直接使用",
      "agent.lead": "LinGo Agent 是 LinGo 的桌面入口，而不是另一套引擎：它连接 lingo-mcp，复用与 CLI、MCP 相同的动作链和校验结果，并在此基础上提供模型规划、语音、会话、长期记忆与安全确认。",
      "agent.point1.title": "多模型 · 多 MCP · 多会话",
      "agent.point1.desc": "支持 OpenAI Compatible 模型、从 /models 加载模型列表和 4K–1M 上下文档位；每个会话独立选择 LLM 与 MCP 服务器。",
      "agent.point2.title": "文字 + Windows 系统语音",
      "agent.point2.desc": "支持文字输入与 Windows 系统 STT 语音识别，实时查看思考、动作、观察、校验与截图回放。",
      "agent.point3.title": "SQLite 长期记忆",
      "agent.point3.desc": "统一保存配置、会话、任务检查点与已验证动作链；模型可通过 memory / remember 决策复用或提议保存动作链，确认后写入数据库。",
      "agent.point4.title": "安全可控",
      "agent.point4.desc": "API Key 与 MCP Token 使用 DPAPI 加密；敏感动作执行前确认，支持人工接管、循环保护、超时幂等保护与任务恢复。",
      "agent.download": "下载 Agent",
      "agent.docs": "查看 Agent 说明",
      "agent.alt": "LinGo Agent 桌面界面截图",
      "agent.caption": "LinGo Agent 主界面：模型 / MCP 选择、会话列表、任务时间线与语音输入。",
      "download.kicker": "获取项目",
      "download.title": "选择适合你的使用方式",
      "download.lead": "前往 GitHub Releases 获取最新发布的 CLI、MCP 服务、Agent 桌面版与离线模型包。",
      "download.primary": "前往下载",
      "download.source": "查看源码",
      "download.note": "下载链接始终指向最新 Release。",
      "download.cli.title": "CLI 命令行版",
      "download.cli.desc": "命令行程序压缩包，解压即可使用",
      "download.mcp.title": "MCP 服务版",
      "download.mcp.desc": "常驻 MCP 服务，带设置界面与托盘运行",
      "download.agent.title": "Agent 桌面版",
      "download.agent.desc": "独立 WPF 桌面 Agent，内置多模型、语音与 SQLite 长期记忆",
      "download.models.title": "离线模型包",
      "download.models.desc": "图标与 UI 元素检测模型，与 CLI 或 MCP 搭配使用",
      "download.docs.title": "源码与文档",
      "download.docs.desc": "README、Agent Skill 与 JSON Schema",
      "footer.tagline": "本地视觉 GUI 自动化，为 AI Agent 而生。"
    },
    en: {
      "meta.title": "LinGo · Local visual GUI automation CLI, MCP & desktop agent",
      "meta.description": "LinGo: a local visual GUI automation tool for AI agents on Windows with CLI, MCP server, and a standalone desktop agent, connecting screen perception and desktop control through one JSON action chain.",
      "a11y.skip": "Skip to main content",
      "a11y.nav": "Main navigation",
      "a11y.home": "LinGo home",
      "a11y.lang": "Language switcher",
      "nav.strengths": "Highlights",
      "nav.workflow": "How it works",
      "nav.mcp": "MCP",
      "nav.agent": "Agent",
      "nav.download": "Download",
      "hero.eyebrow": "Windows · Local-first · Built for AI agents",
      "hero.sub": "A local visual GUI automation CLI, MCP server, and standalone desktop agent for AI agents on Windows.",
      "hero.desc": "Run it from the command line, connect it to MCP-capable AI clients as a persistent service, or let the standalone desktop agent drive tasks with natural language and voice. Bring screen perception, interface understanding, and mouse-and-keyboard control into a single JSON action chain — closing the loop from seeing to acting, locally.",
      "hero.download": "Download latest release",
      "hero.learn": "See how it works",
      "hero.badge1": "Fully local",
      "hero.badge2": "No cloud API",
      "hero.badge3": "Unified JSON input",
      "hero.badge4": "CLI / MCP / Agent",
      "hero.visualLabel": "Example JSON action chain",
      "flow.perceive": "Perceive",
      "flow.understand": "Understand",
      "flow.act": "Act",
      "strengths.kicker": "Highlights",
      "strengths.title": "Designed for real-world desktop automation",
      "strengths.lead": "One local vision and action-chain core powers CLI, MCP, and the desktop Agent, helping AI agents see the screen, act precisely, and verify results on Windows.",
      "modes.kicker": "One core, three ways to use it",
      "modes.lead": "CLI serves scripts and automation pipelines, MCP serves any AI client, and Agent is the ready-to-use desktop UI. All three share the same local vision, JSON action chain, and lingo-mcp execution core.",
      "modes.cli.tag": "Way 01",
      "modes.cli.title": "CLI mode",
      "modes.cli.desc": "A lightweight mode for terminals and scripts: pass one JSON file or read the action chain from stdin, then get structured JSON back.",
      "modes.cli.point1": "JSON file or stdin input; chain multiple actions in one call",
      "modes.cli.point2": "Great for scripts, batch tasks, and automation pipelines",
      "modes.cli.point3": "Write results to stdout or to a file with output",
      "modes.mcp.tag": "Way 02",
      "modes.mcp.title": "MCP server mode",
      "modes.mcp.desc": "A persistent mode for AI clients: expose one unified tool over Streamable HTTP, reused by both CLI and Agent with the same action chain and result structure.",
      "modes.mcp.point1": "JSON-RPC 2.0 and tools/call over POST /mcp",
      "modes.mcp.point2": "The lingo_run_chain tool matches CLI input and output exactly",
      "modes.mcp.point3": "Basic token auth, tray mode, autostart, and auto-update",
      "modes.agent.tag": "Way 03",
      "modes.agent.title": "Agent desktop mode",
      "modes.agent.desc": "A standalone WPF desktop app: give tasks in natural language or voice, let the LLM plan, and execute through lingo-mcp using the same action chain as the CLI.",
      "modes.agent.point1": "Multi-LLM, multi-MCP, multi-session; choose model and server per session",
      "modes.agent.point2": "Windows system voice, task timeline, screenshot replay, and human takeover",
      "modes.agent.point3": "SQLite stores settings, sessions, checkpoints, and long-term action-chain memory",
      "feature.local.title": "Local-first, privacy by design",
      "feature.local.desc": "Text recognition and element detection run on-device without cloud vision APIs, so sensitive screen content never leaves your machine.",
      "feature.chain.title": "One JSON chain, from perception to action",
      "feature.chain.desc": "Capture, recognize, locate, click, and type in one continuous chain — with fewer round trips.",
      "feature.agent.title": "Built for AI agents",
      "feature.agent.desc": "Structured JSON input and output with clear per-step results make planning, execution, and verification easy for models.",
      "feature.windows.title": "Native to Windows",
      "feature.windows.desc": "Combines system OCR, window management, and DirectML acceleration with CPU fallback for different hardware.",
      "feature.control.title": "Composable and predictable",
      "feature.control.desc": "Step-level delays, timeouts, and failure controls keep automation stable and reproducible.",
      "feature.light.title": "Three entry points, one core",
      "feature.light.desc": "CLI, MCP, and Agent share the same local vision, JSON action chain, and lingo-mcp execution core — choose scripted calls, AI client integration, or direct desktop use.",
      "workflow.kicker": "How it works",
      "workflow.title": "See, understand, act — in one run",
      "workflow.lead": "Whether it is a one-shot CLI chain, a tool call from an MCP client, or a natural-language task in Agent, everything follows the same perceive → understand → act path.",
      "workflow.one.title": "Perceive",
      "workflow.one.desc": "Capture the screen or a window, read text, and detect interactive elements such as buttons and icons.",
      "workflow.one.tag": "Screenshot · OCR · Elements",
      "workflow.two.title": "Understand & locate",
      "workflow.two.desc": "Find target text or elements in a unified result and get ready-to-use screen coordinates.",
      "workflow.two.tag": "Text lookup · Element lookup",
      "workflow.three.title": "Act",
      "workflow.three.desc": "Combine clicks, drags, scrolling, typing, and waits to complete reliable GUI automation.",
      "workflow.three.tag": "Mouse · Keyboard · Window",
      "chain.input": "One entry layer",
      "chain.inputSub": "CLI · MCP · Agent",
      "chain.engine": "One action-chain core",
      "chain.engineSub": "Local vision · lingo-mcp",
      "chain.output": "Structured results & desktop actions",
      "chain.outputSub": "JSON results · GUI operations",
      "mcp.kicker": "MCP Server",
      "mcp.title": "The shared local execution service for CLI, Agent, and AI clients",
      "mcp.lead": "lingo-mcp wraps local vision and GUI automation as a persistent Streamable HTTP service: the CLI can call it directly, while Agent and any MCP-capable AI client connect through the same lingo_run_chain tool with identical input and output.",
      "mcp.f1.title": "JSON identical across CLI and Agent",
      "mcp.f1.desc": "The lingo_run_chain tool takes the same action-chain root object as the CLI; Agent also executes actions through this tool and gets the same results and per-step status.",
      "mcp.f2.title": "Persistent Streamable HTTP",
      "mcp.f2.desc": "JSON-RPC 2.0 over POST /mcp with initialize, tools/list, and tools/call — built for long-running service use.",
      "mcp.f3.title": "Basic / token authentication",
      "mcp.f3.desc": "Username plus a randomly generated token, with Bearer support. Bind to localhost, 0.0.0.0 / ::, or current IPv4/IPv6 addresses.",
      "mcp.f4.title": "Simple settings UI, DPI-aware",
      "mcp.f4.desc": "Configure port, auth, data directory, caches, and updates in a UI that stays clear and usable from 100% to 250% scaling.",
      "mcp.f5.title": "Tray resident & autostart",
      "mcp.f5.desc": "Runs from the tray without a taskbar button; closing the settings window keeps the MCP service running in the background.",
      "mcp.f6.title": "Auto-update & model verification",
      "mcp.f6.desc": "Updates software by GitHub Release version and compares model files by SHA256; the green tray arrow appears only when an update is detected.",
      "mcp.strip1": "Settings UI",
      "mcp.strip2": "Tray service",
      "mcp.strip3": "MCP server",
      "mcp.tag.ip": "IPv4 / IPv6",
      "mcp.tag.autostart": "Autostart",
      "mcp.tag.update": "Auto-update",
      "agent.kicker": "Agent desktop front-end",
      "agent.title": "Agent: use the same MCP capabilities directly",
      "agent.lead": "LinGo Agent is the desktop entry point of LinGo, not a separate engine: it connects to lingo-mcp and reuses the same action chains and verification results as CLI and MCP, adding model planning, voice, sessions, long-term memory, and safety confirmations on top.",
      "agent.point1.title": "Multi-LLM · Multi-MCP · Multi-session",
      "agent.point1.desc": "OpenAI-compatible models, /models discovery, and 4K–1M context options; each session picks its own LLM and MCP server.",
      "agent.point2.title": "Text + Windows system STT",
      "agent.point2.desc": "Type or speak with Windows system speech recognition, while watching reasoning, actions, observations, verification, and screenshot replay in real time.",
      "agent.point3.title": "SQLite long-term memory",
      "agent.point3.desc": "One database stores settings, sessions, task checkpoints, and verified action chains. Models can reuse chains via memory decisions or propose new ones via remember, written only after user confirmation.",
      "agent.point4.title": "Safe and controllable",
      "agent.point4.desc": "API keys and MCP tokens are DPAPI-encrypted; sensitive actions require confirmation, with human takeover, loop guards, timeout idempotency, and task resume.",
      "agent.download": "Download Agent",
      "agent.docs": "Agent documentation",
      "agent.alt": "LinGo Agent desktop interface screenshot",
      "agent.caption": "LinGo Agent main window: LLM / MCP selectors, session list, task timeline, and voice input.",
      "download.kicker": "Get the project",
      "download.title": "Choose the way that fits your workflow",
      "download.lead": "Head to GitHub Releases for the latest CLI, MCP server, Agent desktop edition, and offline model package.",
      "download.primary": "Go to downloads",
      "download.source": "View source",
      "download.note": "Download links always point to the latest release.",
      "download.cli.title": "CLI edition",
      "download.cli.desc": "Command-line package, ready to use after unzipping",
      "download.mcp.title": "MCP server edition",
      "download.mcp.desc": "Persistent MCP server with settings UI and tray mode",
      "download.agent.title": "Agent desktop edition",
      "download.agent.desc": "Standalone WPF desktop agent with multi-LLM, voice, and SQLite long-term memory",
      "download.models.title": "Offline model package",
      "download.models.desc": "Icon and UI element detection model, used with the CLI or MCP server",
      "download.docs.title": "Source & docs",
      "download.docs.desc": "README, Agent Skill, and JSON Schema",
      "footer.tagline": "Local visual GUI automation, built for AI agents."
    }
  };

  const storageKey = "lingo-site-lang";
  const metaDescription = document.querySelector('meta[name="description"]');

  function applyLanguage(language) {
    const lang = language === "en" ? "en" : "zh";
    const dict = translations[lang];

    document.documentElement.lang = lang === "en" ? "en" : "zh-CN";
    document.title = dict["meta.title"];
    if (metaDescription) {
      metaDescription.setAttribute("content", dict["meta.description"]);
    }

    document.querySelectorAll("[data-i18n]").forEach(function (element) {
      const key = element.getAttribute("data-i18n");
      if (Object.prototype.hasOwnProperty.call(dict, key)) {
        element.textContent = dict[key];
      }
    });

    document.querySelectorAll("[data-i18n-aria-label]").forEach(function (element) {
      const key = element.getAttribute("data-i18n-aria-label");
      if (Object.prototype.hasOwnProperty.call(dict, key)) {
        element.setAttribute("aria-label", dict[key]);
      }
    });

    document.querySelectorAll("[data-i18n-alt]").forEach(function (element) {
      const key = element.getAttribute("data-i18n-alt");
      if (Object.prototype.hasOwnProperty.call(dict, key)) {
        element.setAttribute("alt", dict[key]);
      }
    });

    document.querySelectorAll("[data-set-lang]").forEach(function (button) {
      const isActive = button.getAttribute("data-set-lang") === lang;
      button.classList.toggle("is-active", isActive);
      button.setAttribute("aria-pressed", isActive ? "true" : "false");
    });

    try {
      localStorage.setItem(storageKey, lang);
    } catch (error) {
      /* Storage can be unavailable; language switching still works for this view. */
    }
  }

  function initialLanguage() {
    try {
      const saved = localStorage.getItem(storageKey);
      if (saved === "zh" || saved === "en") {
        return saved;
      }
    } catch (error) {
      /* Ignore unavailable storage. */
    }
    return "zh";
  }

  document.querySelectorAll("[data-set-lang]").forEach(function (button) {
    button.addEventListener("click", function () {
      applyLanguage(button.getAttribute("data-set-lang"));
    });
  });

  applyLanguage(initialLanguage());
})();
