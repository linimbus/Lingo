namespace LingoAgent;

/// <summary>Cleans old screenshot artifacts according to the configured retention period.</summary>
public static class ArtifactCleanupService
{
    public static int Cleanup(int retentionDays)
    {
        try
        {
            string root = AgentPaths.ArtifactsDirectory;
            if (!Directory.Exists(root))
            {
                return 0;
            }

            DateTime cutoff = DateTime.Now.AddDays(-Math.Clamp(retentionDays, 1, 3650));
            int deleted = 0;
            foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                try
                {
                    if (File.GetLastWriteTime(file) < cutoff)
                    {
                        File.Delete(file);
                        deleted++;
                    }
                }
                catch
                {
                    // ignore individual file cleanup failures
                }
            }

            foreach (string dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                         .OrderByDescending(d => d.Length))
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        Directory.Delete(dir);
                    }
                }
                catch
                {
                    // ignore directory cleanup failures
                }
            }

            return deleted;
        }
        catch
        {
            return 0;
        }
    }
}
