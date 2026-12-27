using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LingoAgent;

public sealed record LlmMessage(string Role, string Content);

public sealed record LlmResponse(
    string Content,
    string RawJson,
    int? PromptTokens,
    int? CompletionTokens);

public sealed class LlmClient
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    public async Task<LlmResponse> ChatAsync(
        LlmProfile profile, IReadOnlyList<LlmMessage> messages, CancellationToken cancellationToken = default)
    {
        string baseUrl = (profile.BaseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new InvalidOperationException("LLM 模型未配置 Base URL。");
        }

        if (string.IsNullOrWhiteSpace(profile.Model))
        {
            throw new InvalidOperationException("LLM 模型未填写模型名称。");
        }

        string url = baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : baseUrl + "/chat/completions";

        var messageArray = new JsonArray();
        foreach (LlmMessage message in messages)
        {
            messageArray.Add(new JsonObject
            {
                ["role"] = message.Role,
                ["content"] = message.Content,
            });
        }

        var payload = new JsonObject
        {
            ["model"] = profile.Model,
            ["messages"] = messageArray,
            ["temperature"] = profile.Temperature,
            ["max_tokens"] = profile.MaxTokens,
            ["stream"] = false,
        };
        if (profile.JsonMode)
        {
            payload["response_format"] = new JsonObject { ["type"] = "json_object" };
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        if (!string.IsNullOrWhiteSpace(profile.ApiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", profile.ApiKey);
        }

        request.Content = new StringContent(payload.ToJsonString(AgentJson.Compact), Encoding.UTF8, "application/json");
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(Math.Clamp(profile.TimeoutMs, 1000, 3600000));

        HttpResponseMessage response;
        try
        {
            response = await Http.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException($"LLM 请求超时（{profile.TimeoutMs}ms）。");
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException("无法连接 LLM 服务：" + ex.Message, ex);
        }

        using (response)
        {
            string body = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"LLM 请求失败：HTTP {(int)response.StatusCode} {Truncate(body, 400)}");
            }

            JsonNode? root;
            try
            {
                root = JsonNode.Parse(body);
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException("LLM 响应不是有效 JSON：" + ex.Message, ex);
            }

            string content = ExtractContent(root);
            if (string.IsNullOrWhiteSpace(content))
            {
                throw new InvalidOperationException("LLM 返回了空内容。");
            }

            int? promptTokens = null;
            int? completionTokens = null;
            if (root?["usage"] is JsonObject usage)
            {
                if (usage["prompt_tokens"] is JsonValue pt && pt.TryGetValue(out int p)) promptTokens = p;
                if (usage["completion_tokens"] is JsonValue ct && ct.TryGetValue(out int c)) completionTokens = c;
            }

            return new LlmResponse(content, body, promptTokens, completionTokens);
        }
    }

    public async Task<List<string>> ListModelsAsync(LlmProfile profile, CancellationToken cancellationToken = default)
    {
        string baseUrl = (profile.BaseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new InvalidOperationException("LLM 模型未配置 Base URL。");
        }

        string url = baseUrl;
        if (url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            url = url[..^"/chat/completions".Length];
        }

        if (!url.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
        {
            url += "/models";
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(profile.ApiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", profile.ApiKey);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(Math.Clamp(profile.TimeoutMs, 1000, 60000));
        HttpResponseMessage response;
        try
        {
            response = await Http.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("获取模型列表超时。");
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException("无法连接 LLM 服务：" + ex.Message, ex);
        }

        using (response)
        {
            string body = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"获取模型列表失败：HTTP {(int)response.StatusCode} {Truncate(body, 300)}");
            }

            JsonNode? root;
            try
            {
                root = JsonNode.Parse(body);
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException("模型列表响应不是有效 JSON：" + ex.Message, ex);
            }

            var models = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Collect(JsonArray? array)
            {
                if (array is null)
                {
                    return;
                }

                foreach (JsonNode? item in array)
                {
                    if (item is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text))
                    {
                        models.Add(text.Trim());
                    }
                    else if (item is JsonObject obj)
                    {
                        string? id = obj["id"]?.GetValue<string>()
                                     ?? obj["name"]?.GetValue<string>()
                                     ?? obj["model"]?.GetValue<string>();
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            models.Add(id.Trim());
                        }
                    }
                }
            }

            if (root is JsonArray rootArray)
            {
                Collect(rootArray);
            }
            else if (root is JsonObject rootObject)
            {
                Collect(rootObject["data"] as JsonArray);
                Collect(rootObject["models"] as JsonArray);
            }

            List<string> result = models.OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToList();
            if (result.Count == 0)
            {
                throw new InvalidOperationException("服务返回的模型列表为空。");
            }

            return result;
        }
    }

    public async Task<string> TestConnectionAsync(LlmProfile profile, CancellationToken cancellationToken = default)
    {
        LlmProfile testProfile = profile.Clone();
        testProfile.MaxTokens = Math.Min(testProfile.MaxTokens, 16);
        testProfile.Temperature = 0;
        testProfile.JsonMode = false;
        testProfile.TimeoutMs = Math.Min(testProfile.TimeoutMs, 30000);
        LlmResponse response = await ChatAsync(
            testProfile,
            new[] { new LlmMessage("user", "Reply with OK only.") },
            cancellationToken).ConfigureAwait(false);
        string preview = response.Content.Replace("\r", " ").Replace("\n", " ").Trim();
        if (preview.Length > 80)
        {
            preview = preview[..80] + "…";
        }

        return $"连接成功：{profile.Model} 返回 \"{preview}\"";
    }

    private static string ExtractContent(JsonNode? root)
    {
        if (root?["choices"] is not JsonArray choices || choices.Count == 0)
        {
            throw new InvalidOperationException("LLM 响应缺少 choices。");
        }

        JsonNode? message = choices[0]?["message"];
        JsonNode? contentNode = message?["content"];
        if (contentNode is JsonValue value && value.TryGetValue(out string? text))
        {
            return text ?? string.Empty;
        }

        if (contentNode is JsonArray parts)
        {
            var sb = new StringBuilder();
            foreach (JsonNode? part in parts)
            {
                if (part is JsonObject partObject)
                {
                    if (partObject["text"] is JsonValue textValue &&
                        textValue.TryGetValue(out string? partText) &&
                        partText is not null)
                    {
                        sb.Append(partText);
                    }
                }
                else if (part is JsonValue partValue && partValue.TryGetValue(out string? raw) && raw is not null)
                {
                    sb.Append(raw);
                }
            }

            return sb.ToString();
        }

        return string.Empty;
    }

    private static string Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= max)
        {
            return text ?? string.Empty;
        }

        return text[..max] + "…";
    }
}
