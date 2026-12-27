using Windows.Globalization;
using Windows.Media.SpeechRecognition;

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
            SpeechRecognizer recognizer;
            string tag = (languageTag ?? string.Empty).Trim();
            if (tag.Length > 0)
            {
                recognizer = new SpeechRecognizer(new Language(tag));
            }
            else
            {
                recognizer = new SpeechRecognizer();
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
        catch (UnauthorizedAccessException)
        {
            return new SpeechRecognitionOutcome(
                false, string.Empty, "麦克风权限被拒绝，请在 Windows 隐私设置中允许麦克风访问。");
        }
        catch (Exception ex)
        {
            return new SpeechRecognitionOutcome(false, string.Empty, "系统语音识别不可用：" + ex.Message);
        }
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
