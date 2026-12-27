using System.Text;

namespace LingoAgent;

/// <summary>Lightweight multilingual token estimator used when a model-specific tokenizer is unavailable.</summary>
public static class TokenEstimator
{
    public static int EstimateTokens(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        int tokens = 0;
        int asciiRun = 0;

        void FlushAscii()
        {
            if (asciiRun > 0)
            {
                tokens += (asciiRun + 3) / 4;
                asciiRun = 0;
            }
        }

        foreach (char c in text)
        {
            if (c == '\n' || c == '\r')
            {
                FlushAscii();
                tokens += 1;
            }
            else if (c <= 0x7F)
            {
                if (char.IsWhiteSpace(c))
                {
                    FlushAscii();
                }
                else
                {
                    asciiRun++;
                }
            }
            else
            {
                FlushAscii();
                // CJK and other non-ASCII characters are roughly one token each.
                tokens += 1;
            }
        }

        FlushAscii();
        return tokens;
    }

    public static string TruncateToTokenBudget(string? text, int maxTokens, bool keepTail)
    {
        if (string.IsNullOrEmpty(text) || maxTokens <= 0)
        {
            return string.Empty;
        }

        if (EstimateTokens(text) <= maxTokens)
        {
            return text;
        }

        int low = 0;
        int high = text.Length;
        while (low < high)
        {
            int mid = (low + high + 1) / 2;
            string candidate = keepTail ? "…" + text[^mid..] : text[..mid] + "…";
            if (EstimateTokens(candidate) <= maxTokens)
            {
                low = mid;
            }
            else
            {
                high = mid - 1;
            }
        }

        if (low <= 0)
        {
            return string.Empty;
        }

        return keepTail ? "…" + text[^low..] : text[..low] + "…";
    }
}
