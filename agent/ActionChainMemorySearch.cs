namespace LingoAgent;

/// <summary>Ranks action-chain memories for prompt injection using task/observation keyword overlap.</summary>
public static class ActionChainMemorySearch
{
    public static List<ActionChainMemory> RankForContext(
        IEnumerable<ActionChainMemory> memories, string? query, int limit = 8)
    {
        var list = memories.ToList();
        if (string.IsNullOrWhiteSpace(query))
        {
            return list.OrderByDescending(m => m.UsageCount).ThenByDescending(m => m.UpdatedAt).Take(limit).ToList();
        }

        string normalized = query.Trim();
        return list
            .Select(m => new { Memory = m, Score = Score(m, normalized) })
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Memory.UsageCount)
            .ThenByDescending(x => x.Memory.UpdatedAt)
            .Take(limit)
            .Select(x => x.Memory)
            .ToList();
    }

    private static int Score(ActionChainMemory memory, string query)
    {
        int score = 0;
        if (memory.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) score += 8;
        if (memory.Summary.Contains(query, StringComparison.OrdinalIgnoreCase)) score += 4;
        if (memory.ChainJson.Contains(query, StringComparison.OrdinalIgnoreCase)) score += 1;
        string[] terms = query.Split(new[] { ' ', '\t', '\r', '\n', '，', ',', '。', '.', '：', ':' },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string term in terms)
        {
            if (term.Length < 2)
            {
                continue;
            }

            if (memory.Name.Contains(term, StringComparison.OrdinalIgnoreCase)) score += 3;
            if (memory.Summary.Contains(term, StringComparison.OrdinalIgnoreCase)) score += 2;
            if (memory.ChainJson.Contains(term, StringComparison.OrdinalIgnoreCase)) score += 1;

            if (term.Length > 2 && term.Any(c => c > 0x7F))
            {
                for (int i = 0; i <= term.Length - 2; i++)
                {
                    string gram = term.Substring(i, 2);
                    if (memory.Name.Contains(gram, StringComparison.OrdinalIgnoreCase)) score += 1;
                    if (memory.Summary.Contains(gram, StringComparison.OrdinalIgnoreCase)) score += 1;
                }
            }
        }

        return score;
    }
}
