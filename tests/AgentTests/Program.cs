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

    Test("task_trajectory_compresses_verified_steps_and_keeps_lessons", () =>
    {
        var trajectory = new TaskTrajectory("打开记事本并输入 hello");
        trajectory.RecordFailedAttempt(
            new List<JsonObject>
            {
                new() { ["action"] = "click", ["x"] = 999, ["y"] = 1 },
            },
            "步骤1 click 失败：目标无效",
            "动作执行失败");
        trajectory.RecordSuccess(new List<JsonObject>
        {
            new() { ["action"] = "click", ["x"] = 100, ["y"] = 200 },
            new() { ["action"] = "wait", ["ms"] = 300 },
        });
        trajectory.RecordSuccess(new List<JsonObject>
        {
            new() { ["action"] = "wait", ["ms"] = 200 },
            new() { ["action"] = "type", ["text"] = "hello" },
        });
        trajectory.RecordFailedAttempt(
            null,
            "校验未通过：预期文本 “saved” 未出现",
            "动作后校验未通过");

        bool built = trajectory.TryBuildCandidate(out LearnedChainCandidate? candidate);
        Assert(built && candidate is not null, "candidate should be built from verified steps");
        Assert(candidate!.StepCount == 3, "wait steps should merge into one and failed steps should be excluded");
        Assert(candidate.FailedAttempts == 2, "failed attempts should be counted");
        Assert(candidate.Name.StartsWith("学习：", StringComparison.Ordinal), "candidate name prefix mismatch");
        Assert(candidate.Summary.Contains("已剔除 2 次失败/重试") &&
               candidate.Summary.Contains("纠错要点"), "candidate summary should include learned lessons");
        Assert(!candidate.ChainJson.Contains("999"), "failed action must not appear in compressed chain");
        Assert(candidate.ChainJson.Contains("\"ms\": 500"), "consecutive waits should be merged");
        Assert(ActionChainMemoryStore.ValidateChainJson(candidate.ChainJson, out _, out JsonObject? chain, out _),
            "candidate chain JSON should be valid");
        JsonArray steps = chain!["steps"]!.AsArray();
        Assert(steps.Count == 3 && JsonText.GetString(steps[2]!.AsObject(), "text") == "hello",
            "compressed chain should preserve successful action order");
    });

    Test("task_trajectory_offer_rules", () =>
    {
        var single = new TaskTrajectory("单步任务");
        single.RecordSuccess(new List<JsonObject> { new() { ["action"] = "click", ["x"] = 1, ["y"] = 2 } });
        Assert(!single.TryBuildCandidate(out _), "single step without retries should not trigger an offer");
        Assert(single.TryBuildCandidate(out LearnedChainCandidate? manualSingle, allowSingleStep: true) &&
               manualSingle!.StepCount == 1, "user-triggered creation should allow a single successful step");

        var saved = new TaskTrajectory("已用记忆的任务");
        saved.RecordSuccess(new List<JsonObject>
        {
            new() { ["action"] = "click", ["x"] = 1, ["y"] = 2 },
            new() { ["action"] = "type", ["text"] = "a" },
        });
        saved.MarkUsedExistingMemory();
        Assert(!saved.TryBuildCandidate(out _), "tasks that used an existing memory should not re-offer");

        var proposed = new TaskTrajectory("已提出记忆的任务");
        proposed.RecordSuccess(new List<JsonObject>
        {
            new() { ["action"] = "click", ["x"] = 1, ["y"] = 2 },
            new() { ["action"] = "type", ["text"] = "a" },
        });
        proposed.MarkMemorySaved();
        Assert(!proposed.TryBuildCandidate(out _), "tasks that already saved a memory should not offer again");

        var retried = new TaskTrajectory("重试任务");
        retried.RecordFailedAttempt(null, "模型输出校验失败");
        retried.RecordSuccess(new List<JsonObject> { new() { ["action"] = "click", ["x"] = 1, ["y"] = 2 } });
        Assert(retried.TryBuildCandidate(out LearnedChainCandidate? candidate) && candidate!.StepCount == 1,
            "retried task should offer even with a single successful step");
        string snapshot = retried.ToJson();
        TaskTrajectory restored = TaskTrajectory.FromJson(snapshot);
        Assert(restored.TryBuildCandidate(out LearnedChainCandidate? restoredCandidate, allowSingleStep: true) &&
               restoredCandidate!.StepCount == 1 && restoredCandidate.FailedAttempts == 1,
            "saved trajectory snapshot should rebuild the same candidate");
    });

    Test("database_v2_migrates_session_context_columns", () =>
    {
        string dbPath = Path.Combine(tempRoot, "v2-migrate.db");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
               {
                   DataSource = dbPath,
                   Mode = SqliteOpenMode.ReadWriteCreate,
                   Pooling = false,
               }.ToString()))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE sessions (
                    id TEXT PRIMARY KEY NOT NULL,
                    title TEXT NOT NULL,
                    llm_profile_id TEXT NOT NULL,
                    mcp_server_id TEXT NOT NULL,
                    archived INTEGER NOT NULL DEFAULT 0,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    context_summary TEXT NOT NULL DEFAULT '',
                    checkpoint_goal TEXT NOT NULL DEFAULT '',
                    checkpoint_task_id TEXT NOT NULL DEFAULT '',
                    checkpoint_step INTEGER NOT NULL DEFAULT 0,
                    checkpoint_updated_at TEXT NULL
                );
                CREATE TABLE session_messages (
                    id TEXT PRIMARY KEY NOT NULL,
                    session_id TEXT NOT NULL,
                    seq INTEGER NOT NULL,
                    timestamp TEXT NOT NULL,
                    role TEXT NOT NULL,
                    content TEXT NOT NULL,
                    screenshot_path TEXT NULL,
                    FOREIGN KEY (session_id) REFERENCES sessions(id) ON DELETE CASCADE
                );
                PRAGMA user_version = 2;
                """;
            command.ExecuteNonQuery();
        }

        var store = new SessionStore(dbPath);
        SessionRecord created = store.Create(new AgentConfig { DefaultLlmId = "l", DefaultMcpServerId = "m" }, "v2 会话");
        created.ContextCompressedCount = 0;
        created.LastTrajectoryJson = "{\"goal\":\"v2\"}";
        store.Save(created);
        SessionRecord? reloaded = new SessionStore(dbPath).Get(created.Id);
        Assert(reloaded is not null && reloaded.LastTrajectoryJson.Contains("v2") &&
               reloaded.ContextCompressedCount == 0, "v2 database should migrate session context columns");
        using SqliteConnection check = AgentDatabase.Open(dbPath);
        using SqliteCommand versionCommand = check.CreateCommand();
        versionCommand.CommandText = "PRAGMA user_version;";
        long version = Convert.ToInt64(versionCommand.ExecuteScalar() ?? 0L);
        Assert(version == AgentDatabase.CurrentSchemaVersion, "database schema version should be upgraded");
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
        reloadedCreated.ContextCompressedCount = 1;
        reloadedCreated.LastTrajectoryJson = "{\"goal\":\"test\"}";
        store.Save(reloadedCreated);
        SessionRecord? updated = new SessionStore(dbPath).Get(created.Id);
        Assert(updated is not null && updated.ContextSummary == "更新后的摘要" &&
               updated.ContextCompressedCount == 1 && updated.LastTrajectoryJson.Contains("test"),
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

        AgentDecision compact = validator.ParseAndValidate(
            "{\"decision\":\"act\",\"actions\":[{\"action\":\"observe\",\"mode\":\"all\",\"query\":\"保存\"},{\"action\":\"window\",\"operation\":\"move\",\"window\":{\"process\":\"notepad\"},\"x\":10,\"y\":20},{\"action\":\"type\",\"text\":\"hello\",\"submit\":\"Enter\"}]}",
            screen);
        Assert(compact.Actions.Count == 3 && compact.Actions[0]["action"]!.GetValue<string>() == "observe",
            "compact actions should be accepted");

        AgentDecision fileWrite = validator.ParseAndValidate(
            "{\"decision\":\"act\",\"actions\":[{\"action\":\"file\",\"operation\":\"write\",\"path\":\"D:\\\\work\\\\a.txt\",\"mode\":\"create\",\"content\":\"hello\"}]}",
            screen);
        Assert(fileWrite.Actions.Count == 1 && fileWrite.Actions[0]["action"]!.GetValue<string>() == "file",
            "file action should be accepted");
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

        var fileDecision = new AgentDecision { Decision = "act" };
        Assert(SensitiveActionPolicy.Detect(fileDecision,
                   "{\"steps\":[{\"action\":\"file\",\"operation\":\"delete\",\"path\":\"D:\\\\a.txt\"}]}") is not null,
            "file delete should require confirmation");
        Assert(SensitiveActionPolicy.Detect(fileDecision,
                   "{\"steps\":[{\"action\":\"file\",\"operation\":\"write\",\"mode\":\"overwrite\",\"path\":\"D:\\\\a.txt\",\"content\":\"x\"}]}") is not null,
            "file overwrite should require confirmation");
        Assert(SensitiveActionPolicy.Detect(fileDecision,
                   "{\"steps\":[{\"action\":\"file\",\"operation\":\"write\",\"mode\":\"create\",\"path\":\"D:\\\\a.txt\",\"content\":\"x\"}]}") is null,
            "file create should not require confirmation");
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
        var compressedSession = new SessionRecord { ContextSummary = "压缩摘要", ContextCompressedCount = 1 };
        compressedSession.Messages.Add(new ChatMessage { Role = "user", Content = "OLD_COMPRESSED_MESSAGE" });
        compressedSession.Messages.Add(new ChatMessage { Role = "assistant", Content = "NEW_KEPT_MESSAGE" });
        var compressedPrompt = ContextBuilder.BuildMessages(
            compressedSession, "测试任务", observation, string.Empty, 4096);
        Assert(compressedPrompt[1].Content.Contains("压缩摘要") &&
               compressedPrompt[1].Content.Contains("NEW_KEPT_MESSAGE") &&
               !compressedPrompt[1].Content.Contains("OLD_COMPRESSED_MESSAGE"),
            "compressed messages should be replaced by ContextSummary in prompt");
        int fullEstimate = ContextBuilder.EstimateUsedTokens(session, "测试任务");
        int compressedEstimate = ContextBuilder.EstimateUsedTokens(compressedSession, "测试任务");
        Assert(compressedEstimate < fullEstimate, "compressed context should reduce estimated tokens");

        var small = ContextBuilder.BuildMessages(session, "测试任务", observation, "反馈信息", 4096);
        var large = ContextBuilder.BuildMessages(session, "测试任务", observation, "反馈信息", 32768);
        Assert(small.Count == 2 && large.Count == 2, "message count");
        int smallTokens = TokenEstimator.EstimateTokens(small[0].Content) + TokenEstimator.EstimateTokens(small[1].Content);
        int largeTokens = TokenEstimator.EstimateTokens(large[0].Content) + TokenEstimator.EstimateTokens(large[1].Content);
        Assert(smallTokens <= 4096 + 64, "small context exceeds roughly its token budget");
        Assert(largeTokens > smallTokens, "larger context should retain more content");
    });

    Test("mcp_local_endpoint_detection", () =>
    {
        Assert(McpClient.IsLocalUrl("http://127.0.0.1:8002/mcp"), "loopback IPv4 should be local");
        Assert(McpClient.IsLocalUrl("http://localhost:8002/mcp"), "localhost should be local");
        Assert(McpClient.IsLocalUrl("http://[::1]:8002/mcp"), "loopback IPv6 should be local");
        Assert(!McpClient.IsLocalUrl("http://192.168.3.5:8002/mcp"), "LAN MCP endpoint must not use local lock state");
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
