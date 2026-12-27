using System.Text.Json.Nodes;
using LingoAgent;
using Microsoft.Data.Sqlite;

int passed = 0;
int failed = 0;

void Test(string name, Action action)
{
    try
    {
        action();
        passed++;
        Console.WriteLine("[PASS] " + name);
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine("[FAIL] " + name + " - " + ex.Message);
    }
}

void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new Exception(message);
    }
}

string tempRoot = Path.Combine(Path.GetTempPath(), "lingo-agent-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempRoot);
try
{
    Test("secret_protector_dpapi_roundtrip", () =>
    {
        string secret = "sk-test-1234567890-中文";
        string encrypted = SecretProtector.Protect(secret);
        Assert(encrypted.StartsWith("enc:"), "should have enc: prefix");
        Assert(!encrypted.Contains(secret), "encrypted value should not contain plaintext");
        Assert(SecretProtector.Unprotect(encrypted) == secret, "roundtrip mismatch");
        Assert(SecretProtector.Unprotect("legacy-plain") == "legacy-plain", "legacy plaintext compatibility");
    });

    Test("config_store_in_sqlite_encrypts_secrets_at_rest", () =>
    {
        string dbPath = Path.Combine(tempRoot, "config-store.db");
        var store = new ConfigStore(dbPath);
        var config = new AgentConfig
        {
            VoiceLanguage = "zh-CN",
            MaxSteps = 42,
            ConfirmSensitiveActions = false,
            LlmProfiles = new List<LlmProfile>
            {
                new() { Id = "llm1", Name = "Test", BaseUrl = "http://127.0.0.1:11434/v1", ApiKey = "sk-secret-key", Model = "m", ContextWindow = 32768 }
            },
            McpServers = new List<McpServerProfile>
            {
                new() { Id = "mcp1", Name = "MCP", Url = "http://127.0.0.1:8765/mcp", Token = "mcp-secret-token", AuthMode = "basic" }
            },
            DefaultLlmId = "llm1",
            DefaultMcpServerId = "mcp1",
        };
        store.Save(config);
        Assert(File.Exists(dbPath), "database file should exist");

        using (SqliteConnection connection = AgentDatabase.Open(dbPath))
        {
            using SqliteCommand llm = connection.CreateCommand();
            llm.CommandText = "SELECT api_key FROM llm_profiles WHERE id = 'llm1';";
            string storedKey = Convert.ToString(llm.ExecuteScalar()) ?? string.Empty;
            Assert(storedKey.StartsWith("enc:"), "api key must be DPAPI encrypted in database");
            Assert(!storedKey.Contains("sk-secret-key"), "api key must not be plaintext in database");

            using SqliteCommand mcp = connection.CreateCommand();
            mcp.CommandText = "SELECT token FROM mcp_servers WHERE id = 'mcp1';";
            string storedToken = Convert.ToString(mcp.ExecuteScalar()) ?? string.Empty;
            Assert(storedToken.StartsWith("enc:"), "mcp token must be DPAPI encrypted in database");
            Assert(!storedToken.Contains("mcp-secret-token"), "mcp token must not be plaintext in database");

            using SqliteCommand configQuery = connection.CreateCommand();
            configQuery.CommandText = "SELECT config_json FROM app_config WHERE id = 1;";
            string configJson = Convert.ToString(configQuery.ExecuteScalar()) ?? string.Empty;
            Assert(!configJson.Contains("sk-secret-key") && !configJson.Contains("mcp-secret-token"),
                "config JSON must not contain secrets");
        }

        var reloadedStore = new ConfigStore(dbPath);
        AgentConfig loaded = reloadedStore.Load();
        Assert(loaded.LlmProfiles[0].ApiKey == "sk-secret-key", "api key decrypt mismatch");
        Assert(loaded.LlmProfiles[0].ContextWindow == 32768, "llm profile field mismatch");
        Assert(loaded.McpServers[0].Token == "mcp-secret-token", "mcp token decrypt mismatch");
        Assert(loaded.VoiceLanguage == "zh-CN" && loaded.MaxSteps == 42 && !loaded.ConfirmSensitiveActions,
            "general settings mismatch");
    });

    Test("session_store_sqlite_persistence", () =>
    {
        string dbPath = Path.Combine(tempRoot, "sessions.db");
        var config = new AgentConfig
        {
            DefaultLlmId = "llm1",
            DefaultMcpServerId = "mcp1",
        };

        var store = new SessionStore(dbPath);
        Assert(store.LoadAll().Count == 0, "fresh database should have no sessions");

        SessionRecord created = store.Create(config, "新会话");
        created.Messages.Add(new ChatMessage { Role = "user", Content = "第一条" });
        created.CheckpointGoal = "继续任务";
        created.CheckpointTaskId = "task-1";
        created.CheckpointStep = 3;
        created.CheckpointUpdatedAt = new DateTime(2026, 12, 27, 10, 0, 0, DateTimeKind.Local);
        store.Save(created);
        store.AddMessage(created.Id, "assistant", "第二条");

        var reloadedStore = new SessionStore(dbPath);
        IReadOnlyList<SessionRecord> reloaded = reloadedStore.LoadAll();
        Assert(reloaded.Count == 1, "sessions should persist in database");
        SessionRecord? reloadedCreated = reloadedStore.Get(created.Id);
        Assert(reloadedCreated is not null && reloadedCreated.Messages.Count == 2 &&
               reloadedCreated.Messages[1].Content == "第二条", "messages should persist in database");
        Assert(reloadedCreated!.CheckpointGoal == "继续任务" && reloadedCreated.CheckpointStep == 3 &&
               reloadedCreated.CheckpointUpdatedAt.HasValue, "checkpoint should persist in database");

        reloadedCreated.ContextSummary = "更新后的摘要";
        store.Save(reloadedCreated);
        Assert(store.Get(created.Id)!.ContextSummary == "更新后的摘要",
            "session updates should persist in database");

        store.Delete(created.Id);
        Assert(store.Get(created.Id) is null, "deleted session still cached");
        using (SqliteConnection connection = AgentDatabase.Open(dbPath))
        {
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM session_messages WHERE session_id = @id;";
            command.Parameters.AddWithValue("@id", created.Id);
            long count = Convert.ToInt64(command.ExecuteScalar() ?? 0L);
            Assert(count == 0, "messages should be deleted with session");
        }
    });

    Test("database_backup_and_json_export_import", () =>
    {
        string sourceDb = Path.Combine(tempRoot, "portable-source.db");
        var configStore = new ConfigStore(sourceDb);
        var config = new AgentConfig
        {
            MaxSteps = 77,
            LlmProfiles = new List<LlmProfile>
            {
                new() { Id = "portable-llm", Name = "Portable", BaseUrl = "http://127.0.0.1:11434/v1", ApiKey = "sk-portable-secret", Model = "pm" }
            },
            McpServers = new List<McpServerProfile>
            {
                new() { Id = "portable-mcp", Name = "Portable MCP", Url = "http://127.0.0.1:8765/mcp", Token = "portable-token", AuthMode = "basic" }
            },
            DefaultLlmId = "portable-llm",
            DefaultMcpServerId = "portable-mcp",
        };
        configStore.Save(config);
        var sessionStore = new SessionStore(sourceDb);
        sessionStore.LoadAll();
        SessionRecord session = sessionStore.Create(config, "可移植会话");
        sessionStore.AddMessage(session.Id, "user", "导出测试消息");
        var memoryStore = new ActionChainMemoryStore(sourceDb);
        memoryStore.Save(new ActionChainMemory
        {
            Name = "可移植动作链",
            Summary = "导出导入测试",
            ChainJson = "{\"steps\":[{\"action\":\"wait\",\"ms\":20}]}",
        });

        string backupPath = Path.Combine(tempRoot, "backup.db");
        AgentDataPortability.BackupDatabase(backupPath, sourceDb);
        Assert(File.Exists(backupPath) && new FileInfo(backupPath).Length > 0, "database backup not created");
        var backupConfigStore = new ConfigStore(backupPath);
        AgentConfig backupConfig = backupConfigStore.Load();
        Assert(backupConfig.LlmProfiles[0].ApiKey == "sk-portable-secret", "backup should preserve encrypted secrets");
        Assert(backupConfig.LlmProfiles[0].Model == "pm", "backup should preserve profiles");

        string exportPath = Path.Combine(tempRoot, "export.json");
        AgentDataPortability.ExportJson(exportPath, sourceDb);
        string exportedJson = File.ReadAllText(exportPath);
        Assert(!exportedJson.Contains("sk-portable-secret"), "export must not contain API key");
        Assert(!exportedJson.Contains("portable-token"), "export must not contain MCP token");
        Assert(exportedJson.Contains("导出测试消息") && exportedJson.Contains("可移植动作链"),
            "export should contain sessions and action chains");

        string targetDb = Path.Combine(tempRoot, "portable-target.db");
        AgentImportResult imported = AgentDataPortability.ImportJson(exportPath, targetDb);
        Assert(imported.Sessions >= 1 && imported.Messages >= 1, "sessions not imported");
        Assert(imported.ActionChains >= 1, "action chains not imported");
        AgentConfig targetConfig = new ConfigStore(targetDb).Load();
        Assert(targetConfig.MaxSteps == 77, "config not imported");
        Assert(targetConfig.LlmProfiles.Any(p => p.Id == "portable-llm" && p.ApiKey.Length == 0),
            "imported LLM profile should have empty secret on a fresh machine");
        var targetSessions = new SessionStore(targetDb);
        Assert(targetSessions.LoadAll().Any(s => s.Title == "可移植会话" && s.Messages.Any(m => m.Content == "导出测试消息")),
            "imported session/messages not readable");
        Assert(new ActionChainMemoryStore(targetDb).GetByName("可移植动作链") is not null,
            "imported action chain not readable");
    });

    Test("action_chain_memory_crud_and_search", () =>
    {
        string dbPath = Path.Combine(tempRoot, "memory.db");
        var store = new ActionChainMemoryStore(dbPath);
        Assert(store.GetAll().Count >= 3, "should seed default memories");

        var memory = new ActionChainMemory
        {
            Name = "打开设置并等待",
            Summary = "打开设置窗口并等待 1 秒",
            ChainJson = "[{\"action\":\"wait\",\"ms\":1000}]",
        };
        store.Save(memory);
        ActionChainMemory? loaded = store.GetByName("打开设置并等待");
        Assert(loaded is not null, "insert failed");
        Assert(loaded!.ChainJson.Contains("\"steps\""), "chain array should be normalized to steps object");

        loaded.Summary = "修改后的概要";
        store.Save(loaded);
        Assert(store.GetByName("打开设置并等待")!.Summary == "修改后的概要", "update failed");

        bool duplicateRejected = false;
        try
        {
            store.Save(new ActionChainMemory
            {
                Name = "打开设置并等待",
                Summary = "dup",
                ChainJson = "{\"steps\":[{\"action\":\"wait\",\"ms\":1}]}",
            });
        }
        catch (InvalidOperationException)
        {
            duplicateRejected = true;
        }

        Assert(duplicateRejected, "duplicate name must be rejected");
        Assert(!ActionChainMemoryStore.ValidateChainJson("{\"steps\":[]}", out _, out _, out _), "empty steps must fail");
        Assert(ActionChainMemoryStore.ValidateChainJson("{\"steps\":[{\"action\":\"wait\",\"ms\":1}]}", out _, out _, out _), "valid chain failed");

        store.RecordUsage(loaded.Id);
        Assert(store.Get(loaded.Id)!.UsageCount == 1, "usage count failed");
        Assert(store.Delete(loaded.Id), "delete failed");
        Assert(store.Get(loaded.Id) is null, "deleted memory still present");

        var ranked = ActionChainMemorySearch.RankForContext(store.GetAll(), "读取环境信息");
        Assert(ranked.Count > 0 && ranked[0].Name.Contains("环境"), "memory ranking should prefer relevant item");
    });

    Test("action_validator_safety", () =>
    {
        var validator = new ActionValidator();
        var screen = new ScreenBounds(0, 0, 1920, 1080);

        AgentDecision act = validator.ParseAndValidate(
            "{\"decision\":\"act\",\"actions\":[{\"action\":\"click\",\"x\":10,\"y\":20}]}", screen);
        Assert(act.Decision == "act" && act.Actions.Count == 1, "valid click rejected");

        bool oobRejected = false;
        try
        {
            validator.ParseAndValidate(
                "{\"decision\":\"act\",\"actions\":[{\"action\":\"click\",\"x\":9999,\"y\":20}]}", screen);
        }
        catch (AgentValidationException)
        {
            oobRejected = true;
        }

        Assert(oobRejected, "out of bounds click must fail");

        bool keyRejected = false;
        try
        {
            validator.ParseAndValidate(
                "{\"decision\":\"act\",\"actions\":[{\"action\":\"key\",\"keys\":\"Alt+F4\"}]}", screen);
        }
        catch (AgentValidationException)
        {
            keyRejected = true;
        }

        Assert(keyRejected, "dangerous key must fail");

        AgentDecision remember = validator.ParseAndValidate(
            "{\"decision\":\"remember\",\"memoryName\":\"测试\",\"memorySummary\":\"说明\",\"actions\":[{\"action\":\"wait\",\"ms\":10}]}",
            screen);
        Assert(remember.Decision == "remember" && remember.Actions.Count == 1, "remember decision failed");

        bool missingSummaryRejected = false;
        try
        {
            validator.ParseAndValidate(
                "{\"decision\":\"remember\",\"memoryName\":\"测试\",\"actions\":[{\"action\":\"wait\",\"ms\":10}]}",
                screen);
        }
        catch (AgentValidationException)
        {
            missingSummaryRejected = true;
        }

        Assert(missingSummaryRejected, "remember without summary must fail");

        AgentDecision memory = validator.ParseAndValidate(
            "{\"decision\":\"memory\",\"memoryName\":\"读取当前环境信息\"}", screen);
        Assert(memory.MemoryName == "读取当前环境信息", "memory decision failed");
    });

    Test("sensitive_action_policy", () =>
    {
        var decision = new AgentDecision { Decision = "act", Thought = "点击删除按钮" };
        Assert(SensitiveActionPolicy.Detect(decision, "{\"steps\":[{\"action\":\"click\",\"x\":1,\"y\":1}]}") is not null,
            "keyword delete should be detected");
        var closeDecision = new AgentDecision { Decision = "act" };
        Assert(SensitiveActionPolicy.Detect(closeDecision, "{\"steps\":[{\"action\":\"close\",\"title\":\"x\"}]}") is not null,
            "close action should be detected");
        var safeDecision = new AgentDecision { Decision = "act", Thought = "点击保存" };
        Assert(SensitiveActionPolicy.Detect(safeDecision, "{\"steps\":[{\"action\":\"click\",\"x\":1,\"y\":1}]}") is null,
            "safe action should not trigger");
    });

    Test("verification_service_semantic_checks", () =>
    {
        var observation = new Observation
        {
            ForegroundTitle = "Notepad",
            OcrText = "hello world",
            ElementsSummary = "- [button] OK @ (10,20)",
            StateHash = "abc",
        };
        JsonObject readOnly = new() { ["steps"] = new JsonArray(new JsonObject { ["action"] = "info" }) };
        var passed = VerificationService.Verify(new AgentDecision(), readOnly, observation, observation);
        Assert(passed.Passed, "read-only chain should pass");

        JsonObject mutating = new() { ["steps"] = new JsonArray(new JsonObject { ["action"] = "click" }) };
        var unchanged = VerificationService.Verify(
            new AgentDecision { Expected = "" }, mutating, observation, observation);
        Assert(!unchanged.Passed, "unchanged state should fail");

        var after = new Observation
        {
            ForegroundTitle = "Notepad",
            OcrText = "hello world saved",
            ElementsSummary = "- [button] OK @ (10,20)",
            StateHash = "def",
        };
        var semantic = VerificationService.Verify(
            new AgentDecision { Expected = "界面应该出现 “saved”" }, mutating, observation, after);
        Assert(semantic.Passed, "semantic expected text should pass");

        var semanticFail = VerificationService.Verify(
            new AgentDecision { Expected = "出现 “missing-text”" }, mutating, observation, after);
        Assert(!semanticFail.Passed, "missing expected text should fail");

        var popupAfter = new Observation
        {
            ForegroundTitle = "Notepad",
            OcrText = "error dialog",
            ElementsSummary = "",
            PopupSummary = "OCR: 错误",
            StateHash = "ghi",
        };
        var popupFail = VerificationService.Verify(new AgentDecision(), mutating, observation, popupAfter);
        Assert(!popupFail.Passed, "new popup should fail verification");
    });

    Test("token_estimator_and_context_budget", () =>
    {
        Assert(TokenEstimator.EstimateTokens("") == 0, "empty token count");
        Assert(TokenEstimator.EstimateTokens("hello world") > 0, "ascii tokens");
        Assert(TokenEstimator.EstimateTokens("你好世界") >= 4, "cjk tokens");
        string longText = new string('测', 5000);
        string truncated = TokenEstimator.TruncateToTokenBudget(longText, 200, keepTail: false);
        Assert(TokenEstimator.EstimateTokens(truncated) <= 200, "truncated text exceeds token budget");

        var session = new SessionRecord { ContextSummary = new string('旧', 3000) };
        session.Messages.Add(new ChatMessage { Role = "user", Content = longText });
        var observation = new Observation
        {
            ForegroundTitle = "Test Window",
            OcrText = new string('文', 2000),
            StateHash = "h",
            VirtualScreen = new ScreenBounds(0, 0, 1920, 1080),
        };
        var small = ContextBuilder.BuildMessages(session, "测试任务", observation, "反馈信息", 4096);
        var large = ContextBuilder.BuildMessages(session, "测试任务", observation, "反馈信息", 32768);
        Assert(small.Count == 2 && large.Count == 2, "message count");
        int smallTokens = TokenEstimator.EstimateTokens(small[0].Content) + TokenEstimator.EstimateTokens(small[1].Content);
        int largeTokens = TokenEstimator.EstimateTokens(large[0].Content) + TokenEstimator.EstimateTokens(large[1].Content);
        Assert(smallTokens <= 4096 + 64, "small context exceeds roughly its token budget");
        Assert(largeTokens > smallTokens, "larger context should retain more content");
    });

    Test("mcp_exception_uncertain_flag", () =>
    {
        var timeout = new McpException("MCP 请求超时。", uncertain: true);
        Assert(timeout.IsUncertain, "timeout should be uncertain");
        var auth = new McpException("MCP 认证失败（HTTP 401）");
        Assert(!auth.IsUncertain, "auth failure should be certain");
    });

    Test("desktop_lock_detector_callable", () =>
    {
        _ = DesktopLockDetector.IsLocked();
    });
}
finally
{
    try { Directory.Delete(tempRoot, true); } catch { }
}

Console.WriteLine($"Agent tests: {passed} passed, {failed} failed");
return failed > 0 ? 1 : 0;
