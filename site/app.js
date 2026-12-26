(function () {
  "use strict";

  const translations = {
    zh: {
      "meta.title": "lingo-cli · 本地视觉 GUI 自动化 CLI",
      "meta.description": "lingo-cli：面向 AI Agent 的 Windows 本地视觉 GUI 自动化命令行工具，以统一 JSON 动作链连接屏幕感知与桌面操作。",
      "a11y.skip": "跳到主要内容",
      "a11y.nav": "主导航",
      "a11y.home": "lingo-cli 首页",
      "a11y.lang": "语言切换",
      "nav.strengths": "项目特点",
      "nav.workflow": "工作方式",
      "nav.download": "下载",
      "hero.eyebrow": "Windows · 本地优先 · 为 AI Agent 而生",
      "hero.sub": "面向 AI Agent 的 Windows 本地视觉 GUI 自动化命令行工具。",
      "hero.desc": "把屏幕感知、界面理解与鼠标键盘操作收进同一条 JSON 动作链，在本地完成从看见到执行的闭环。",
      "hero.download": "下载最新发布",
      "hero.learn": "了解工作方式",
      "hero.badge1": "完全本地运行",
      "hero.badge2": "无需云端 API",
      "hero.badge3": "统一 JSON 输入",
      "hero.visualLabel": "JSON 动作链示意",
      "flow.perceive": "感知",
      "flow.understand": "理解",
      "flow.act": "执行",
      "strengths.kicker": "项目特点",
      "strengths.title": "为真实桌面自动化而设计",
      "strengths.lead": "以本地视觉和结构化动作链为核心，让 AI Agent 在 Windows 桌面上看得见、点得准、可验证。",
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
      "feature.light.title": "轻量接入",
      "feature.light.desc": "单个命令即可运行，支持文件或标准输入，结果输出到标准输出或文件，轻松嵌入脚本与桌面 Agent。",
      "workflow.kicker": "工作方式",
      "workflow.title": "看见、理解、执行，一次完成",
      "workflow.lead": "把识别结果直接变成下一步动作的坐标与输入，让一条动作链完成完整任务。",
      "workflow.one.title": "感知界面",
      "workflow.one.desc": "截取屏幕或窗口，读取文字，并识别按钮、图标等可交互元素。",
      "workflow.one.tag": "截屏 · OCR · 元素识别",
      "workflow.two.title": "理解与定位",
      "workflow.two.desc": "在统一的结果中查找目标文字或元素，直接获得可用的屏幕坐标。",
      "workflow.two.tag": "文本定位 · 元素定位",
      "workflow.three.title": "执行操作",
      "workflow.three.desc": "将点击、拖拽、滚动、输入与等待组合起来，完成稳定的 GUI 自动化。",
      "workflow.three.tag": "鼠标 · 键盘 · 窗口",
      "chain.input": "统一 JSON 入口",
      "chain.inputSub": "actions.json 或 stdin",
      "chain.engine": "本地执行",
      "chain.engineSub": "lingo-cli",
      "chain.output": "结构化结果",
      "chain.outputSub": "JSON 输出",
      "download.kicker": "获取项目",
      "download.title": "开始本地 GUI 自动化",
      "download.lead": "前往 GitHub Releases 获取最新发布的 CLI 与离线模型包。",
      "download.primary": "前往下载",
      "download.source": "查看源码",
      "download.note": "下载链接始终指向最新 Release。",
      "download.cli.title": "lingo-cli 运行时",
      "download.cli.desc": "命令行程序压缩包，解压即可使用",
      "download.models.title": "离线模型包",
      "download.models.desc": "图标与 UI 元素检测模型，与 CLI 搭配使用",
      "download.docs.title": "源码与文档",
      "download.docs.desc": "README、Agent Skill 与 JSON Schema",
      "footer.tagline": "本地视觉 GUI 自动化，为 AI Agent 而生。"
    },
    en: {
      "meta.title": "lingo-cli · Local visual GUI automation CLI",
      "meta.description": "lingo-cli: a local visual GUI automation CLI for AI agents on Windows, connecting screen perception and desktop control through one JSON action chain.",
      "a11y.skip": "Skip to main content",
      "a11y.nav": "Main navigation",
      "a11y.home": "lingo-cli home",
      "a11y.lang": "Language switcher",
      "nav.strengths": "Highlights",
      "nav.workflow": "How it works",
      "nav.download": "Download",
      "hero.eyebrow": "Windows · Local-first · Built for AI agents",
      "hero.sub": "A local visual GUI automation CLI for AI agents on Windows.",
      "hero.desc": "Bring screen perception, interface understanding, and mouse-and-keyboard control into a single JSON action chain — closing the loop from seeing to acting, locally.",
      "hero.download": "Download latest release",
      "hero.learn": "See how it works",
      "hero.badge1": "Fully local",
      "hero.badge2": "No cloud API",
      "hero.badge3": "Unified JSON input",
      "hero.visualLabel": "Example JSON action chain",
      "flow.perceive": "Perceive",
      "flow.understand": "Understand",
      "flow.act": "Act",
      "strengths.kicker": "Highlights",
      "strengths.title": "Designed for real-world desktop automation",
      "strengths.lead": "Local vision and a structured action chain help AI agents see the screen, act precisely, and verify results on Windows.",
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
      "feature.light.title": "Lightweight integration",
      "feature.light.desc": "Run from a single command, take input from files or stdin, and write JSON to stdout or a file — easy to embed in scripts and desktop agents.",
      "workflow.kicker": "How it works",
      "workflow.title": "See, understand, act — in one run",
      "workflow.lead": "Turn recognition results directly into coordinates and input for the next action, letting one chain finish the whole task.",
      "workflow.one.title": "Perceive",
      "workflow.one.desc": "Capture the screen or a window, read text, and detect interactive elements such as buttons and icons.",
      "workflow.one.tag": "Screenshot · OCR · Elements",
      "workflow.two.title": "Understand & locate",
      "workflow.two.desc": "Find target text or elements in a unified result and get ready-to-use screen coordinates.",
      "workflow.two.tag": "Text lookup · Element lookup",
      "workflow.three.title": "Act",
      "workflow.three.desc": "Combine clicks, drags, scrolling, typing, and waits to complete reliable GUI automation.",
      "workflow.three.tag": "Mouse · Keyboard · Window",
      "chain.input": "One JSON input",
      "chain.inputSub": "actions.json or stdin",
      "chain.engine": "Local runtime",
      "chain.engineSub": "lingo-cli",
      "chain.output": "Structured result",
      "chain.outputSub": "JSON output",
      "download.kicker": "Get the project",
      "download.title": "Start local GUI automation",
      "download.lead": "Head to GitHub Releases for the latest CLI and offline model package.",
      "download.primary": "Go to downloads",
      "download.source": "View source",
      "download.note": "Download links always point to the latest release.",
      "download.cli.title": "lingo-cli runtime",
      "download.cli.desc": "Command-line package, ready to use after unzipping",
      "download.models.title": "Offline model package",
      "download.models.desc": "Icon and UI element detection model, used with the CLI",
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
