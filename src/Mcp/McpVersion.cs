using System.Reflection;

namespace LingoMcp;

public static class McpVersion
{
    public static string Current
    {
        get
        {
            try
            {
                Assembly assembly = typeof(McpVersion).Assembly;
                string? informational = assembly
                    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
                if (!string.IsNullOrWhiteSpace(informational))
                {
                    int plus = informational.IndexOf('+');
                    return (plus > 0 ? informational[..plus] : informational).Trim();
                }

                Version? version = assembly.GetName().Version;
                if (version is not null)
                {
                    return version.Revision > 0
                        ? $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}"
                        : $"{version.Major}.{version.Minor}.{version.Build}";
                }
            }
            catch
            {
                // fall through
            }

            return "0.0.0";
        }
    }

    public static bool IsNewerVersion(string candidate, string current)
    {
        return CompareVersions(candidate, current) > 0;
    }

    public static int CompareVersions(string left, string right)
    {
        (int[] leftParts, string leftSuffix) = Parse(left);
        (int[] rightParts, string rightSuffix) = Parse(right);
        for (int i = 0; i < 4; i++)
        {
            int a = i < leftParts.Length ? leftParts[i] : 0;
            int b = i < rightParts.Length ? rightParts[i] : 0;
            if (a != b)
            {
                return a < b ? -1 : 1;
            }
        }

        bool leftPre = leftSuffix.Length > 0;
        bool rightPre = rightSuffix.Length > 0;
        if (leftPre != rightPre)
        {
            // A stable release is newer than a pre-release of the same numeric version.
            return leftPre ? -1 : 1;
        }

        return string.Compare(leftSuffix, rightSuffix, StringComparison.OrdinalIgnoreCase);
    }

    private static (int[] Numeric, string Suffix) Parse(string? value)
    {
        string text = (value ?? string.Empty).Trim();
        if (text.StartsWith('v') || text.StartsWith('V'))
        {
            text = text[1..];
        }

        int suffixIndex = text.IndexOfAny(new[] { '-', '+' });
        string numeric = suffixIndex >= 0 ? text[..suffixIndex] : text;
        string suffix = suffixIndex >= 0 ? text[(suffixIndex + 1)..] : string.Empty;
        string[] parts = numeric.Split('.');
        var numbers = new int[Math.Min(4, parts.Length)];
        for (int i = 0; i < numbers.Length; i++)
        {
            if (!int.TryParse(parts[i], out int parsed))
            {
                parsed = 0;
            }

            numbers[i] = parsed;
        }

        return (numbers, suffix);
    }
}
