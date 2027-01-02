using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LingoControl.App;

namespace LingoMcp;

public sealed record UpdateAssetInfo(string Name, Uri DownloadUrl, long Size);

public sealed class ModelManifest
{
    public string Version { get; set; } = string.Empty;

    public string Archive { get; set; } = string.Empty;

    public string ArchiveSha256 { get; set; } = string.Empty;

    public Dictionary<string, string> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public static ModelManifest? Parse(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var manifest = new ModelManifest
            {
                Version = ReadString(root, "version"),
                Archive = ReadString(root, "archive"),
                ArchiveSha256 = NormalizeHash(ReadString(root, "archiveSha256")),
            };
            if (root.TryGetProperty("files", out JsonElement files) && files.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty prop in files.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        string hash = NormalizeHash(prop.Value.GetString());
                        if (hash.Length == 64)
                        {
                            manifest.Files[NormalizeRelativePath(prop.Name)] = hash;
                        }
                    }
                }
            }

            return manifest;
        }
        catch
        {
            return null;
        }
    }

    private static string ReadString(JsonElement root, string name)
    {
        return root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? (value.GetString() ?? string.Empty).Trim()
            : string.Empty;
    }

    public static string NormalizeRelativePath(string path)
    {
        return (path ?? string.Empty).Trim().Replace('\\', '/').TrimStart('/');
    }

    public static string NormalizeHash(string? value)
    {
        return (value ?? string.Empty).Trim().ToLowerInvariant();
    }
}

public sealed class UpdateCheckResult
{
    public string CurrentVersion { get; init; } = string.Empty;

    public string LatestVersion { get; init; } = string.Empty;

    public string ReleaseUrl { get; init; } = string.Empty;

    public bool SoftwareUpdateAvailable { get; init; }

    public bool ModelUpdateAvailable { get; init; }

    public bool ModelHashUnverified { get; init; }

    public UpdateAssetInfo? SoftwareAsset { get; init; }

    public UpdateAssetInfo? SoftwareShaAsset { get; init; }

    public UpdateAssetInfo? ModelAsset { get; init; }

    public UpdateAssetInfo? ModelShaAsset { get; init; }

    public UpdateAssetInfo? ModelManifestAsset { get; init; }

    public ModelManifest? ModelManifest { get; init; }

    public string LocalModelRoot { get; init; } = string.Empty;

    public bool HasUpdates => SoftwareUpdateAvailable || ModelUpdateAvailable;

    public string Describe()
    {
        if (!HasUpdates)
        {
            if (ModelHashUnverified)
            {
                return $"已是最新版本（{CurrentVersion}）；模型包缺少 SHA256 清单，已跳过模型更新。";
            }

            return $"已是最新版本（{CurrentVersion}），模型文件 SHA256 一致。";
        }

        var parts = new List<string>();
        if (SoftwareUpdateAvailable)
        {
            parts.Add($"软件 {CurrentVersion} → {LatestVersion}");
        }

        if (ModelUpdateAvailable)
        {
            parts.Add("模型文件 SHA256 不一致");
        }

        return "发现更新：" + string.Join("，", parts);
    }
}

public sealed record UpdateApplyResult(bool Changed, bool RestartRequired, string Message);

public sealed class McpUpdateService
{
    private const string DefaultApiBase = "https://api.github.com";
    private const string DefaultRepository = "linimbus/Lingo";
    private readonly McpChainBridge _bridge;
    private readonly object _httpSync = new();
    private HttpClient _http;
    private string _currentProxy = string.Empty;
    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private readonly object _statusSync = new();
    private string _status = "尚未检查更新";
    private volatile bool _updateAvailable;

    public McpUpdateService(McpChainBridge bridge)
    {
        _bridge = bridge;
        _http = CreateHttpClient(null);
    }

    private static HttpClient CreateHttpClient(string? proxy)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = !string.IsNullOrWhiteSpace(proxy),
            Proxy = ProxyConfig.CreateWebProxy(proxy),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ConnectTimeout = TimeSpan.FromSeconds(45),
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(20),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("lingo-mcp/" + McpVersion.Current);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    private static string ResolveProxy(McpSettings settings)
    {
        string configured = (settings.Proxy ?? string.Empty).Trim();
        if (configured.Length == 0)
        {
            configured = ProxyConfig.ReadAgentProxy();
        }

        return ProxyConfig.Normalize(configured);
    }

    /// <summary>Recreates the update HTTP client when the configured proxy changes.</summary>
    private void EnsureProxy(string? proxy)
    {
        string normalized = ProxyConfig.Normalize(proxy);
        lock (_httpSync)
        {
            if (string.Equals(normalized, _currentProxy, StringComparison.Ordinal))
            {
                return;
            }

            HttpClient next = CreateHttpClient(normalized);
            HttpClient previous = _http;
            _http = next;
            _currentProxy = normalized;
            previous.Dispose();
        }
    }

    private HttpClient Http
    {
        get
        {
            lock (_httpSync)
            {
                return _http;
            }
        }
    }

    public string Status
    {
        get
        {
            lock (_statusSync)
            {
                return _status;
            }
        }
    }

    public event Action<string>? StatusChanged;

    /// <summary>True only after a check finds a pending software/model update.</summary>
    public bool UpdateAvailable => _updateAvailable;

    public event Action<bool>? UpdateAvailableChanged;

    private void SetUpdateAvailable(bool available)
    {
        bool previous = _updateAvailable;
        _updateAvailable = available;
        if (previous == available)
        {
            return;
        }

        McpLog.Info(available ? "检测到可用更新，托盘图标显示更新标记。" : "当前无可用更新，托盘图标恢复普通样式。");
        try
        {
            UpdateAvailableChanged?.Invoke(available);
        }
        catch
        {
            // ignore subscriber failures
        }
    }

    private void SetStatus(string message)
    {
        lock (_statusSync)
        {
            _status = message;
        }

        McpLog.Info("update: " + message);
        try
        {
            StatusChanged?.Invoke(message);
        }
        catch
        {
            // ignore subscriber failures
        }
    }

    private static string ApiBase =>
        (Environment.GetEnvironmentVariable("LINGO_MCP_UPDATE_API_BASE") ?? DefaultApiBase).Trim().TrimEnd('/');

    private static string Repository =>
        (Environment.GetEnvironmentVariable("LINGO_MCP_UPDATE_REPOSITORY") ?? DefaultRepository).Trim();

    public async Task<UpdateCheckResult> CheckAsync(McpSettings settings, CancellationToken cancellationToken = default)
    {
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureProxy(ResolveProxy(settings));
            return await CheckCoreAsync(settings, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    private async Task<UpdateCheckResult> CheckCoreAsync(McpSettings settings, CancellationToken cancellationToken)
    {
        SetStatus("正在检查 GitHub Release…");
        string currentVersion = McpVersion.Current;
        string releaseUrl = $"{ApiBase}/repos/{Repository}/releases/latest";
        using JsonDocument document = await GetJsonAsync(releaseUrl, cancellationToken).ConfigureAwait(false);
        JsonElement root = document.RootElement;
        string tag = root.TryGetProperty("tag_name", out JsonElement tagElement) &&
                     tagElement.ValueKind == JsonValueKind.String
            ? (tagElement.GetString() ?? string.Empty).Trim()
            : string.Empty;
        string latestVersion = tag.TrimStart('v', 'V');
        string htmlUrl = root.TryGetProperty("html_url", out JsonElement urlElement) &&
                         urlElement.ValueKind == JsonValueKind.String
            ? (urlElement.GetString() ?? string.Empty)
            : $"https://github.com/{Repository}/releases/latest";

        List<UpdateAssetInfo> assets = ParseAssets(root);

        UpdateAssetInfo? softwareAsset = FindAsset(assets, $"lingo-mcp-{latestVersion}.zip", "lingo-mcp-", ".zip");
        UpdateAssetInfo? modelAsset = FindAsset(assets, $"lingo-models-{latestVersion}.zip", "lingo-models-", ".zip");
        UpdateAssetInfo? manifestAsset = FindAsset(
            assets, $"lingo-models-{latestVersion}.sha256.json", "lingo-models-", ".sha256.json");
        UpdateAssetInfo? softwareSha = softwareAsset is null ? null : FindAsset(assets, softwareAsset.Name + ".sha256", null, null);
        UpdateAssetInfo? modelSha = modelAsset is null ? null : FindAsset(assets, modelAsset.Name + ".sha256", null, null);

        ModelManifest? manifest = null;
        if (manifestAsset is not null)
        {
            try
            {
                string manifestText = await GetStringAsync(manifestAsset.DownloadUrl, cancellationToken).ConfigureAwait(false);
                manifest = ModelManifest.Parse(manifestText);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                McpLog.Warn("无法读取模型 SHA256 清单：" + ex.Message);
            }
        }

        bool softwareAvailable = latestVersion.Length > 0 &&
                                 McpVersion.IsNewerVersion(latestVersion, currentVersion) &&
                                 softwareAsset is not null;

        string modelRoot = ResolveModelRoot(settings);
        bool modelAvailable = false;
        bool modelUnverified = false;
        if (modelAsset is not null)
        {
            if (manifest is not null && manifest.Files.Count > 0)
            {
                foreach ((string relative, string expected) in manifest.Files)
                {
                    string local = Path.Combine(modelRoot, relative.Replace('/', Path.DirectorySeparatorChar));
                    string actual = File.Exists(local) ? ComputeFileSha256(local) : string.Empty;
                    if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                    {
                        modelAvailable = true;
                        break;
                    }
                }
            }
            else
            {
                string localModel = Path.Combine(modelRoot, "Models", "icon_detect_v3.onnx");
                if (!File.Exists(localModel))
                {
                    modelAvailable = true;
                }
                else
                {
                    modelUnverified = true;
                }
            }
        }

        var result = new UpdateCheckResult
        {
            CurrentVersion = currentVersion,
            LatestVersion = latestVersion,
            ReleaseUrl = htmlUrl,
            SoftwareUpdateAvailable = softwareAvailable,
            ModelUpdateAvailable = modelAvailable,
            ModelHashUnverified = modelUnverified,
            SoftwareAsset = softwareAsset,
            SoftwareShaAsset = softwareSha,
            ModelAsset = modelAsset,
            ModelShaAsset = modelSha,
            ModelManifestAsset = manifestAsset,
            ModelManifest = manifest,
            LocalModelRoot = Path.Combine(modelRoot, "Models"),
        };
        SetUpdateAvailable(result.HasUpdates);
        SetStatus(result.Describe());
        return result;
    }

    private static List<UpdateAssetInfo> ParseAssets(JsonElement root)
    {
        var assets = new List<UpdateAssetInfo>();
        if (root.TryGetProperty("assets", out JsonElement assetsElement) &&
            assetsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement asset in assetsElement.EnumerateArray())
            {
                string name = asset.TryGetProperty("name", out JsonElement nameElement) &&
                              nameElement.ValueKind == JsonValueKind.String
                    ? (nameElement.GetString() ?? string.Empty)
                    : string.Empty;
                string url = asset.TryGetProperty("browser_download_url", out JsonElement dlElement) &&
                             dlElement.ValueKind == JsonValueKind.String
                    ? (dlElement.GetString() ?? string.Empty)
                    : string.Empty;
                long size = asset.TryGetProperty("size", out JsonElement sizeElement) &&
                            sizeElement.TryGetInt64(out long parsedSize)
                    ? parsedSize
                    : 0;
                if (name.Length > 0 && Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
                {
                    assets.Add(new UpdateAssetInfo(name, uri, size));
                }
            }
        }

        return assets;
    }

    /// <summary>
    /// Downloads and installs model files from the GitHub Release matching the given version
    /// (defaults to the running version). Does not update the MCP executable or require a restart.
    /// </summary>
    public async Task<string> DownloadModelsForVersionAsync(
        McpSettings settings,
        string? version = null,
        string? targetModelRoot = null,
        CancellationToken cancellationToken = default)
    {
        string targetVersion = (version ?? McpVersion.Current).Trim().TrimStart('v', 'V');
        if (targetVersion.Length == 0)
        {
            throw new InvalidOperationException("无法读取当前版本号。");
        }

        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureProxy(ResolveProxy(settings));
            SetStatus($"正在查找 {targetVersion} 版本 Release 的模型文件…");
            JsonDocument? document = await TryGetReleaseJsonAsync(targetVersion, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException(
                    $"未找到与版本 {targetVersion} 对应的 GitHub Release（tag {targetVersion} 或 v{targetVersion}）。");
            using (document)
            {
                List<UpdateAssetInfo> assets = ParseAssets(document.RootElement);
                UpdateAssetInfo? modelAsset = FindAsset(
                    assets, $"lingo-models-{targetVersion}.zip", "lingo-models-", ".zip")
                    ?? throw new InvalidOperationException(
                        $"版本 {targetVersion} 的 Release 中未找到模型包 lingo-models-{targetVersion}.zip。");
                UpdateAssetInfo? modelSha = FindAsset(assets, modelAsset.Name + ".sha256", null, null);
                UpdateAssetInfo? manifestAsset = FindAsset(
                    assets, $"lingo-models-{targetVersion}.sha256.json", "lingo-models-", ".sha256.json");

                ModelManifest? manifest = null;
                if (manifestAsset is not null)
                {
                    try
                    {
                        manifest = ModelManifest.Parse(
                            await GetStringAsync(manifestAsset.DownloadUrl, cancellationToken).ConfigureAwait(false));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        McpLog.Warn("无法读取模型 SHA256 清单：" + ex.Message);
                    }
                }

                string tempRoot = Path.Combine(Path.GetTempPath(), "lingo-mcp-models-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempRoot);
                try
                {
                    SetStatus($"正在下载 {modelAsset.Name}…");
                    string zipPath = Path.Combine(tempRoot, "models.zip");
                    await DownloadFileAsync(modelAsset.DownloadUrl, zipPath, cancellationToken).ConfigureAwait(false);
                    await VerifyDownloadedArchiveAsync(
                        zipPath, modelSha, manifest?.ArchiveSha256, cancellationToken).ConfigureAwait(false);

                    string extractDir = Path.Combine(tempRoot, "extract");
                    ZipFile.ExtractToDirectory(zipPath, extractDir);
                    if (manifest is not null && manifest.Files.Count > 0)
                    {
                        VerifyExtractedModelHashes(extractDir, manifest);
                    }

                    string extractedModels = FindModelSourceDirectory(extractDir)
                        ?? throw new InvalidOperationException("模型包中未找到 Models\\icon_detect_v3.onnx。");
                    string destinationModels = targetModelRoot ?? Path.Combine(ResolveModelRoot(settings), "Models");
                    using (await _bridge.AcquireExclusiveAsync(cancellationToken).ConfigureAwait(false))
                    {
                        CopyDirectory(extractedModels, destinationModels);
                    }

                    int fileCount = Directory.EnumerateFiles(extractedModels, "*", SearchOption.AllDirectories).Count();
                    string message = $"已下载并安装 {targetVersion} 版本模型（{fileCount} 个文件）到 {destinationModels}。";
                    SetStatus(message);
                    AppDbLog.Info("system", message);
                    return message;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    string message = $"下载 {targetVersion} 版本模型失败：{ex.Message}";
                    AppDbLog.Error("system", message);
                    SetStatus(message);
                    throw;
                }
                finally
                {
                    TryDeleteDirectory(tempRoot);
                }
            }
        }
        finally
        {
            _operationLock.Release();
        }
    }

    private static UpdateAssetInfo? FindAsset(
        List<UpdateAssetInfo> assets, string? exactName, string? prefix, string? suffix)
    {
        if (!string.IsNullOrWhiteSpace(exactName))
        {
            UpdateAssetInfo? exact = assets.FirstOrDefault(a =>
                string.Equals(a.Name, exactName, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }
        }

        if (string.IsNullOrWhiteSpace(prefix) || string.IsNullOrWhiteSpace(suffix))
        {
            return null;
        }

        return assets.FirstOrDefault(a =>
            a.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            a.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<UpdateApplyResult> ApplyAsync(
        UpdateCheckResult check, McpSettings settings, Action? requestExit = null,
        CancellationToken cancellationToken = default)
    {
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureProxy(ResolveProxy(settings));
            if (!check.HasUpdates)
            {
                SetUpdateAvailable(false);
                return new UpdateApplyResult(false, false, check.Describe());
            }

            string tempRoot = Path.Combine(Path.GetTempPath(), "lingo-mcp-update-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            bool restartRequired = false;
            try
            {
                string? softwareSourceDir = null;
                if (check.SoftwareUpdateAvailable && check.SoftwareAsset is not null)
                {
                    SetStatus("正在下载软件更新…");
                    string zipPath = Path.Combine(tempRoot, "software.zip");
                    await DownloadFileAsync(check.SoftwareAsset.DownloadUrl, zipPath, cancellationToken).ConfigureAwait(false);
                    await VerifyDownloadedArchiveAsync(zipPath, check.SoftwareShaAsset, null, cancellationToken).ConfigureAwait(false);
                    string extractDir = Path.Combine(tempRoot, "software");
                    ZipFile.ExtractToDirectory(zipPath, extractDir);
                    softwareSourceDir = FindExecutableRoot(extractDir)
                        ?? throw new InvalidOperationException("软件更新包中未找到 lingo-mcp.exe。");
                }

                string? stagedModelDir = null;
                if (check.ModelUpdateAvailable && check.ModelAsset is not null)
                {
                    SetStatus("正在下载模型更新…");
                    string modelZip = Path.Combine(tempRoot, "models.zip");
                    await DownloadFileAsync(check.ModelAsset.DownloadUrl, modelZip, cancellationToken).ConfigureAwait(false);
                    await VerifyDownloadedArchiveAsync(
                        modelZip, check.ModelShaAsset, check.ModelManifest?.ArchiveSha256, cancellationToken).ConfigureAwait(false);
                    string modelExtractDir = Path.Combine(tempRoot, "models");
                    ZipFile.ExtractToDirectory(modelZip, modelExtractDir);
                    string extractedModels = FindModelSourceDirectory(modelExtractDir)
                        ?? throw new InvalidOperationException("模型更新包中未找到 Models\\icon_detect_v3.onnx。");
                    if (check.ModelManifest is not null && check.ModelManifest.Files.Count > 0)
                    {
                        VerifyExtractedModelHashes(modelExtractDir, check.ModelManifest);
                    }

                    string targetModels = check.LocalModelRoot;
                    if (check.ModelManifest is null && DirectoryHashEquals(extractedModels, targetModels))
                    {
                        McpLog.Info("模型文件 SHA256 与现有文件一致，跳过模型更新。");
                        stagedModelDir = null;
                    }
                    else
                    {
                        stagedModelDir = extractedModels;
                    }
                }

                if (softwareSourceDir is null && stagedModelDir is null)
                {
                    SetUpdateAvailable(false);
                    SetStatus("更新包与本地文件一致，无需更新。");
                    return new UpdateApplyResult(false, false, "更新包与本地文件一致，无需更新。");
                }

                using (await _bridge.AcquireExclusiveAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (softwareSourceDir is not null)
                    {
                        if (stagedModelDir is not null)
                        {
                            string destinationModels = Path.Combine(softwareSourceDir, "Models");
                            CopyDirectory(stagedModelDir, destinationModels);
                        }

                        string installDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        string restartExe = Path.Combine(installDir, "lingo-mcp.exe");
                        string restartArgs = string.Join(" ", Environment.GetCommandLineArgs().Skip(1).Select(QuoteArgument));
                        string scriptPath = Path.Combine(tempRoot, "apply-update.ps1");
                        WriteUpdaterScript(scriptPath, Environment.ProcessId, softwareSourceDir, installDir, restartExe, restartArgs, tempRoot);
                        SetStatus("正在应用软件更新并重启…");
                        var startInfo = new ProcessStartInfo
                        {
                            FileName = "powershell.exe",
                            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            WindowStyle = ProcessWindowStyle.Hidden,
                        };
                        Process.Start(startInfo);
                        restartRequired = true;
                        requestExit?.Invoke();
                        return new UpdateApplyResult(true, true, "软件更新已下载，程序即将重启完成更新。");
                    }

                    if (stagedModelDir is not null)
                    {
                        CopyDirectory(stagedModelDir, check.LocalModelRoot);
                        if (!check.SoftwareUpdateAvailable)
                        {
                            SetUpdateAvailable(false);
                        }

                        SetStatus("模型文件已更新。");
                        return new UpdateApplyResult(true, false, "模型文件已更新。");
                    }
                }

                return new UpdateApplyResult(false, false, "没有可应用的更新。");
            }
            finally
            {
                if (!restartRequired)
                {
                    TryDeleteDirectory(tempRoot);
                }
            }
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public async Task RunBackgroundLoopAsync(
        Func<McpSettings> settingsProvider, Action requestExit, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(8), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            McpSettings settings = settingsProvider().Clone();
            if (settings.AutoUpdate)
            {
                try
                {
                    UpdateCheckResult check = await CheckAsync(settings, cancellationToken).ConfigureAwait(false);
                    if (check.HasUpdates)
                    {
                        await ApplyAsync(check, settings, requestExit, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    McpLog.Warn("自动更新检查失败：" + ex.Message);
                    SetStatus("自动更新检查失败：" + ex.Message);
                }
            }

            try
            {
                await Task.Delay(TimeSpan.FromHours(6), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task<JsonDocument> GetJsonAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using HttpResponseMessage response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        string text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"GitHub Release 请求失败（HTTP {(int)response.StatusCode}）：{Truncate(text, 240)}");
        }

        return JsonDocument.Parse(text);
    }

    private async Task<JsonDocument?> TryGetReleaseJsonAsync(string version, CancellationToken cancellationToken)
    {
        foreach (string tag in new[] { version, "v" + version })
        {
            string url = $"{ApiBase}/repos/{Repository}/releases/tags/{Uri.EscapeDataString(tag)}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using HttpResponseMessage response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                continue;
            }

            string text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"GitHub Release 请求失败（HTTP {(int)response.StatusCode}）：{Truncate(text, 240)}");
            }

            return JsonDocument.Parse(text);
        }

        return null;
    }

    private async Task<string> GetStringAsync(Uri uri, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await Http.GetAsync(uri, cancellationToken).ConfigureAwait(false);
        string text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"下载失败（HTTP {(int)response.StatusCode}）。");
        }

        return text;
    }

    private async Task DownloadFileAsync(Uri uri, string path, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await Http.GetAsync(
            uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"下载失败（HTTP {(int)response.StatusCode}）。");
        }

        await using Stream remote = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using FileStream local = new(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
        await remote.CopyToAsync(local, cancellationToken).ConfigureAwait(false);
        await local.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task VerifyDownloadedArchiveAsync(
        string archivePath, UpdateAssetInfo? shaAsset, string? manifestArchiveSha, CancellationToken cancellationToken)
    {
        string? expected = null;
        if (shaAsset is not null)
        {
            string text = await GetStringAsync(shaAsset.DownloadUrl, cancellationToken).ConfigureAwait(false);
            Match match = Regex.Match(text, @"[0-9a-fA-F]{64}");
            if (match.Success)
            {
                expected = match.Value.ToLowerInvariant();
            }
        }

        if (string.IsNullOrWhiteSpace(expected) && !string.IsNullOrWhiteSpace(manifestArchiveSha))
        {
            expected = ModelManifest.NormalizeHash(manifestArchiveSha);
        }

        if (string.IsNullOrWhiteSpace(expected))
        {
            return;
        }

        string actual = ComputeFileSha256(archivePath);
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"更新包 SHA256 校验失败：期望 {expected}，实际 {actual}。");
        }
    }

    private static void VerifyExtractedModelHashes(string extractRoot, ModelManifest manifest)
    {
        foreach ((string relative, string expected) in manifest.Files)
        {
            string path = Path.Combine(extractRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path))
            {
                // Some archives may omit the top-level Models folder; try that layout as a fallback.
                string alternative = Path.Combine(extractRoot, "Models", relative.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(alternative))
                {
                    path = alternative;
                }
                else
                {
                    throw new InvalidOperationException($"模型更新包缺少文件：{relative}");
                }
            }

            string actual = ComputeFileSha256(path);
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"模型文件 SHA256 不一致：{relative}");
            }
        }
    }

    private static string? FindExecutableRoot(string extractDir)
    {
        string direct = Path.Combine(extractDir, "lingo-mcp.exe");
        if (File.Exists(direct))
        {
            return extractDir;
        }

        return Directory.EnumerateFiles(extractDir, "lingo-mcp.exe", SearchOption.AllDirectories)
            .Select(Path.GetDirectoryName)
            .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p));
    }

    private static string? FindModelSourceDirectory(string extractDir)
    {
        string? nested = Path.Combine(extractDir, "Models");
        if (File.Exists(Path.Combine(nested, "icon_detect_v3.onnx")))
        {
            return nested;
        }

        string? onnx = Directory.EnumerateFiles(extractDir, "icon_detect_v3.onnx", SearchOption.AllDirectories)
            .FirstOrDefault();
        return onnx is null ? null : Path.GetDirectoryName(onnx);
    }

    private static string ResolveModelRoot(McpSettings settings)
    {
        string baseDir = AppContext.BaseDirectory;
        string baseModel = Path.Combine(baseDir, "Models", "icon_detect_v3.onnx");
        if (File.Exists(baseModel))
        {
            return baseDir;
        }

        string dataDir = McpSettingsStore.EffectiveDataDirectory(settings);
        string dataModel = Path.Combine(dataDir, "Models", "icon_detect_v3.onnx");
        if (File.Exists(dataModel))
        {
            return dataDir;
        }

        return baseDir;
    }

    private static bool DirectoryHashEquals(string sourceDirectory, string targetDirectory)
    {
        if (!Directory.Exists(targetDirectory))
        {
            return false;
        }

        foreach (string sourceFile in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(sourceDirectory, sourceFile);
            string targetFile = Path.Combine(targetDirectory, relative);
            if (!File.Exists(targetFile))
            {
                return false;
            }

            if (!string.Equals(ComputeFileSha256(sourceFile), ComputeFileSha256(targetFile), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static void CopyDirectory(string sourceDirectory, string targetDirectory)
    {
        Directory.CreateDirectory(targetDirectory);
        foreach (string sourceFile in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(sourceDirectory, sourceFile);
            string targetFile = Path.Combine(targetDirectory, relative);
            string? parent = Path.GetDirectoryName(targetFile);
            if (!string.IsNullOrWhiteSpace(parent))
            {
                Directory.CreateDirectory(parent);
            }

            File.Copy(sourceFile, targetFile, true);
        }
    }

    private static string ComputeFileSha256(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static void WriteUpdaterScript(
        string scriptPath, int processId, string sourceDir, string installDir,
        string restartExe, string restartArgs, string cleanupDir)
    {
        string script = """
            $ErrorActionPreference = 'Stop'
            $deadline = (Get-Date).AddSeconds(45)
            while ((Get-Process -Id __PID__ -ErrorAction SilentlyContinue) -and ((Get-Date) -lt $deadline)) {
                Start-Sleep -Milliseconds 200
            }
            Start-Sleep -Milliseconds 400
            Copy-Item -Path (Join-Path '__SOURCE__' '*') -Destination '__TARGET__' -Recurse -Force
            Start-Process -FilePath '__EXE__' -ArgumentList '__ARGS__' -WorkingDirectory '__TARGET__'
            Start-Sleep -Milliseconds 500
            Remove-Item -LiteralPath '__CLEANUP__' -Recurse -Force -ErrorAction SilentlyContinue
            """;
        script = script
            .Replace("__PID__", processId.ToString())
            .Replace("__SOURCE__", EscapePsSingleQuoted(sourceDir))
            .Replace("__TARGET__", EscapePsSingleQuoted(installDir))
            .Replace("__EXE__", EscapePsSingleQuoted(restartExe))
            .Replace("__ARGS__", EscapePsSingleQuoted(restartArgs))
            .Replace("__CLEANUP__", EscapePsSingleQuoted(cleanupDir));
        File.WriteAllText(scriptPath, script, new UTF8Encoding(true));
    }

    private static string EscapePsSingleQuoted(string value)
    {
        return (value ?? string.Empty).Replace("'", "''");
    }

    private static string QuoteArgument(string arg)
    {
        if (arg.Length == 0)
        {
            return "\"\"";
        }

        if (!arg.Any(c => char.IsWhiteSpace(c) || c == '"'))
        {
            return arg;
        }

        return "\"" + arg.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }

    private static string Truncate(string text, int max)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= max)
        {
            return text;
        }

        return text[..max] + "…";
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }
        }
        catch
        {
            // ignore cleanup failures
        }
    }
}
