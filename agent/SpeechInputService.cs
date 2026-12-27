using System.Globalization;
using System.Speech.Recognition;
using Windows.Globalization;
using Windows.Media.SpeechRecognition;
using UwpSpeechRecognizer = Windows.Media.SpeechRecognition.SpeechRecognizer;

namespace LingoAgent;

public sealed record SpeechRecognitionOutcome(bool Success, string Text, string? Error);

/// <summary>Uses the built-in Windows speech recognition engine (no cloud STT API).</summary>
public static class SpeechInputService
{
    public static async Task<SpeechRecognitionOutcome> RecognizeOnceAsync(
        string? languageTag, CancellationToken cancellationToken = default)
    {
        try
        {
            UwpSpeechRecognizer recognizer;
            string tag = (languageTag ?? string.Empty).Trim();
            if (tag.Length > 0)
            {
                recognizer = new UwpSpeechRecognizer(new Language(tag));
            }
            else
            {
                recognizer = new UwpSpeechRecognizer();
            }

            using (recognizer)
            {
                var dictation = new SpeechRecognitionTopicConstraint(SpeechRecognitionScenario.Dictation, "dictation");
                recognizer.Constraints.Add(dictation);
                SpeechRecognitionCompilationResult compilation = await recognizer.CompileConstraintsAsync();
                if (compilation.Status != SpeechRecognitionResultStatus.Success)
                {
                    return new SpeechRecognitionOutcome(
                        false, string.Empty, DescribeStatus(compilation.Status));
                }

                cancellationToken.ThrowIfCancellationRequested();
                SpeechRecognitionResult result = await recognizer.RecognizeAsync();
                if (result.Status == SpeechRecognitionResultStatus.Success &&
                    !string.IsNullOrWhiteSpace(result.Text))
                {
                    return new SpeechRecognitionOutcome(true, result.Text.Trim(), null);
                }

                return new SpeechRecognitionOutcome(
                    false, string.Empty,
                    result.Status == SpeechRecognitionResultStatus.Success
                        ? "未识别到语音内容。"
                        : DescribeStatus(result.Status));
            }
        }
        catch (OperationCanceledException)
        {
            return new SpeechRecognitionOutcome(false, string.Empty, "语音识别已取消。");
        }
        catch (UnauthorizedAccessException ex) when (IsPrivacyPolicyError(ex))
        {
            return await RecognizeWithDesktopEngineAsync(languageTag, cancellationToken).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException)
        {
            return new SpeechRecognitionOutcome(
                false, string.Empty, "麦克风权限被拒绝，请在 Windows 隐私设置中允许麦克风访问。");
        }
        catch (Exception ex) when (IsPrivacyPolicyError(ex))
        {
            return await RecognizeWithDesktopEngineAsync(languageTag, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new SpeechRecognitionOutcome(false, string.Empty, "系统语音识别不可用：" + ex.Message);
        }
    }

    private static bool IsPrivacyPolicyError(Exception ex)
    {
        string text = ex.Message + " " + ex.InnerException?.Message;
        return text.Contains("privacy policy", StringComparison.OrdinalIgnoreCase) ||
               (text.Contains("privacy", StringComparison.OrdinalIgnoreCase) &&
                text.Contains("accepted", StringComparison.OrdinalIgnoreCase)) ||
               (text.Contains("隐私", StringComparison.Ordinal) &&
                text.Contains("语音", StringComparison.Ordinal));
    }

    private static Task<SpeechRecognitionOutcome> RecognizeWithDesktopEngineAsync(
        string? languageTag, CancellationToken cancellationToken)
    {
        return Task.Run(() => RecognizeWithDesktopEngine(languageTag, cancellationToken));
    }

    private static SpeechRecognitionOutcome RecognizeWithDesktopEngine(
        string? languageTag, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new SpeechRecognitionOutcome(false, string.Empty, "语音识别已取消。");
        }

        try
        {
            RecognizerInfo? info = SelectDesktopRecognizer(languageTag);
            if (info is null)
            {
                return new SpeechRecognitionOutcome(
                    false, string.Empty,
                    "Windows 桌面语音识别没有可用语言包，请在系统“语言”设置中安装语音识别支持。");
            }

            using var engine = new SpeechRecognitionEngine(info);
            engine.LoadGrammar(new DictationGrammar());
            engine.SetInputToDefaultAudioDevice();

            using var completed = new ManualResetEventSlim(false);
            RecognizeCompletedEventArgs? completedArgs = null;
            Exception? completionError = null;
            engine.RecognizeCompleted += (_, e) =>
            {
                completedArgs = e;
                completionError = e.Error;
                completed.Set();
            };

            engine.RecognizeAsync(RecognizeMode.Single);
            while (!completed.Wait(100))
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    try
                    {
                        engine.RecognizeAsyncCancel();
                    }
                    catch
                    {
                        // cancellation is best-effort
                    }

                    return new SpeechRecognitionOutcome(false, string.Empty, "语音识别已取消。");
                }
            }

            if (completionError is not null)
            {
                return new SpeechRecognitionOutcome(
                    false, string.Empty, "桌面语音识别失败：" + completionError.Message);
            }

            if (completedArgs?.Cancelled == true)
            {
                return new SpeechRecognitionOutcome(false, string.Empty, "语音识别已取消。");
            }

            string text = completedArgs?.Result?.Text?.Trim() ?? string.Empty;
            return text.Length > 0
                ? new SpeechRecognitionOutcome(true, text, null)
                : new SpeechRecognitionOutcome(false, string.Empty, "未识别到语音内容。");
        }
        catch (Exception ex)
        {
            return new SpeechRecognitionOutcome(false, string.Empty, "桌面语音识别不可用：" + ex.Message);
        }
    }

    private static RecognizerInfo? SelectDesktopRecognizer(string? languageTag)
    {
        var installed = SpeechRecognitionEngine.InstalledRecognizers();
        if (installed.Count == 0)
        {
            return null;
        }

        string tag = (languageTag ?? string.Empty).Trim();
        if (tag.Length > 0)
        {
            RecognizerInfo? exact = installed.FirstOrDefault(
                r => string.Equals(r.Culture.Name, tag, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }

            string language = tag.Split('-', '_')[0];
            RecognizerInfo? sameLanguage = installed.FirstOrDefault(
                r => string.Equals(r.Culture.TwoLetterISOLanguageName, language, StringComparison.OrdinalIgnoreCase));
            if (sameLanguage is not null)
            {
                return sameLanguage;
            }
        }

        CultureInfo uiCulture = CultureInfo.CurrentUICulture;
        RecognizerInfo? uiExact = installed.FirstOrDefault(
            r => string.Equals(r.Culture.Name, uiCulture.Name, StringComparison.OrdinalIgnoreCase));
        if (uiExact is not null)
        {
            return uiExact;
        }

        RecognizerInfo? uiLanguage = installed.FirstOrDefault(
            r => string.Equals(r.Culture.TwoLetterISOLanguageName, uiCulture.TwoLetterISOLanguageName,
                StringComparison.OrdinalIgnoreCase));
        return uiLanguage ?? installed[0];
    }

    private static string DescribeStatus(SpeechRecognitionResultStatus status)
    {
        return status switch
        {
            SpeechRecognitionResultStatus.Success => "识别成功",
            SpeechRecognitionResultStatus.UserCanceled => "语音识别已取消。",
            SpeechRecognitionResultStatus.MicrophoneUnavailable => "麦克风不可用，请检查录音设备。",
            SpeechRecognitionResultStatus.NetworkFailure => "系统语音识别网络不可用，请检查 Windows 语音识别设置。",
            SpeechRecognitionResultStatus.TopicLanguageNotSupported => "当前 Windows 语言包不支持该语音识别语言。",
            SpeechRecognitionResultStatus.GrammarLanguageMismatch => "语音识别语言与系统语言包不匹配。",
            SpeechRecognitionResultStatus.GrammarCompilationFailure => "语音识别约束编译失败，请检查系统语音语言包。",
            _ => $"系统语音识别失败（{status}）。",
        };
    }
}
