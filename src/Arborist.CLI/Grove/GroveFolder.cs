namespace Arborist.CLI.Grove;

/// <summary>
/// Cleans up the folder of a fully removed grove: arb-owned files (.arborist metadata and
/// generated workspace files) are deleted, the folder itself goes when nothing else is left,
/// and anything the user left behind keeps the folder with a warning.
/// </summary>
internal static class GroveFolder
{
    public static void Cleanup(string grovePath, List<string> warnings)
    {
        if (!Directory.Exists(grovePath))
        {
            return;
        }

        try
        {
            string meta = Path.Combine(grovePath, ".arborist");
            if (Directory.Exists(meta))
            {
                Directory.Delete(meta, recursive: true);
            }

            foreach (string file in Directory.GetFiles(grovePath, "*.code-workspace"))
            {
                File.Delete(file);
            }

            if (!Directory.EnumerateFileSystemEntries(grovePath).Any())
            {
                Directory.Delete(grovePath);
            }
            else
            {
                warnings.Add($"Grove folder '{grovePath}' was kept: it still contains files.");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            warnings.Add($"Could not clean up grove folder '{grovePath}': {e.Message}");
        }
    }
}
