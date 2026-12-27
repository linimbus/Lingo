using System.Text.Json.Nodes;
using LingoControl.App;
using LingoControl.Core;

namespace LingoCli;

/// <summary>Result of running a unified JSON action chain through the public API.</summary>
public sealed record ChainJsonResult(bool Ok, int ExitCode, string Json);

public static partial class Program
{
    /// <summary>Returns the CLI/MCP product version.</summary>
    public static string GetCliVersion()
    {
        return CliVersion();
    }

    /// <summary>
    /// Runs a unified JSON action chain with the exact same input/output contract as lingo-cli.
    /// Console output is never written; callers receive the serialized JSON result and exit code.
    /// </summary>
    public static async Task<ChainJsonResult> RunChainJsonAsync(
        string jsonText, CancellationToken cancellationToken = default,
        ElementDetectionService? sharedElementService = null)
    {
        try
        {
            ChainExecution execution = await ExecuteChainAsync(
                jsonText, cancellationToken, sharedElementService).ConfigureAwait(false);
            bool ok = execution.Result["ok"]?.GetValue<bool>() == true;
            string json = execution.Result.ToJsonString(
                execution.Compact ? JsonDefaults.Compact : JsonDefaults.Options);
            return new ChainJsonResult(ok, ok ? 0 : 1, json);
        }
        catch (CliUsageException ex)
        {
            return new ChainJsonResult(false, 2, BuildChainErrorJson(ex.Message, 2, usageError: true));
        }
        catch (Exception ex) when (ex is OcrException or ElementDetectionException or LingoException or
                                       IOException or UnauthorizedAccessException or FileNotFoundException or
                                       DirectoryNotFoundException or ArgumentException or NotSupportedException or
                                       System.Security.SecurityException)
        {
            return new ChainJsonResult(false, 1, BuildChainErrorJson(ex.Message, 1, usageError: false));
        }
        catch (Exception ex)
        {
            return new ChainJsonResult(false, 1, BuildChainErrorJson(ex.Message, 1, usageError: false));
        }
    }

    private static string BuildChainErrorJson(string message, int exitCode, bool usageError)
    {
        var error = new JsonObject
        {
            ["ok"] = false,
            ["action"] = "chain",
            ["error"] = message,
            ["exitCode"] = exitCode,
        };
        if (usageError)
        {
            error["usageError"] = true;
        }

        return error.ToJsonString(JsonDefaults.Options);
    }
}
