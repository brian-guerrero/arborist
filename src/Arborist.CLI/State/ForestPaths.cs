using System.Runtime.InteropServices;
using System.Text;
using Arborist.CLI.Config;
using Arborist.CLI.Errors;

namespace Arborist.CLI.State;

internal sealed record GroveResolution(GroveEntry Grove, string? RepoName = null, string? TreePath = null);

internal static class ForestPaths
{
    public static bool IsValidKey(string key)
    {
        if (string.IsNullOrEmpty(key) || key is "." or "..")
        {
            return false;
        }

        foreach (char c in key)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>AC-N7: case-insensitive, ignores '-' and '_', strips leading zeros in digit runs.</summary>
    public static string NormalizeKey(string key)
    {
        StringBuilder result = new(key.Length);
        bool inDigitRun = false;
        bool leadingZeros = false;

        foreach (char c in key)
        {
            if (c is '-' or '_')
            {
                continue;
            }

            if (char.IsAsciiDigit(c))
            {
                if (!inDigitRun)
                {
                    inDigitRun = true;
                    leadingZeros = true;
                }

                if (leadingZeros && c == '0')
                {
                    continue;
                }

                leadingZeros = false;
                result.Append(char.ToLowerInvariant(c));
                continue;
            }

            inDigitRun = false;
            leadingZeros = false;
            result.Append(char.ToLowerInvariant(c));
        }

        return result.ToString();
    }

    public static string FolderName(GroveEntry grove, bool folderSlug)
    {
        if (!folderSlug || string.IsNullOrWhiteSpace(grove.Slug))
        {
            return grove.Name;
        }

        string slugPart = SlugToFolderPart(grove.Slug);
        return string.IsNullOrEmpty(slugPart) ? grove.Name : $"{grove.Name}-{slugPart}";
    }

    public static string SlugToFolderPart(string slug)
    {
        StringBuilder result = new(slug.Length);
        bool lastDash = false;
        foreach (char c in slug)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')
            {
                result.Append(c);
                lastDash = false;
            }
            else if (!lastDash)
            {
                result.Append('-');
                lastDash = true;
            }
        }

        return result.ToString().Trim('-');
    }

    public static string ForestRoot(ForestDocument document, ArboristConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.Forest.Root))
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(StateStore.ExpandHome(config.Forest.Root)));
        }

        string root = string.IsNullOrWhiteSpace(document.Root)
            ? Path.Combine(StateStore.ExpandHome("~"), "forest")
            : StateStore.ExpandHome(document.Root);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    }

    public static string GrovePath(ForestDocument document, ArboristConfig config, GroveEntry grove)
        => Path.Combine(ForestRoot(document, config), FolderName(grove, config.Groves.FolderSlug));

    public static string TreePath(ForestDocument document, ArboristConfig config, GroveEntry grove, string repoName)
        => Path.Combine(GrovePath(document, config, grove), repoName);

    /// <summary>AC-N10: the branch from branch_pattern; {slug} uses the folder-safe form
    /// (spaces become dashes) because git forbids spaces in ref names.</summary>
    public static string BranchName(ArboristConfig config, GroveEntry grove)
    {
        string pattern = string.IsNullOrWhiteSpace(config.Groves.BranchPattern) ? "{key}" : config.Groves.BranchPattern;
        string slugPart = grove.Slug is null ? string.Empty : SlugToFolderPart(grove.Slug);
        return pattern.Replace("{key}", grove.Name, StringComparison.Ordinal)
            .Replace("{slug}", slugPart, StringComparison.Ordinal);
    }

    public static GroveResolution Resolve(
        ForestDocument document,
        ArboristConfig config,
        string input,
        string? currentDirectory = null)
    {
        if (document.Groves.Count == 0)
        {
            throw NotFound($"No groves are registered. Run arb new <key> --repos <a,b> to create one.");
        }

        bool looksLikePath = Path.IsPathRooted(input)
            || input.Contains('/')
            || input.Contains('\\')
            || input is "." or "..";

        if (looksLikePath)
        {
            GroveResolution? fromPath = ResolveByPath(document, config, input, currentDirectory);
            if (fromPath is not null)
            {
                return fromPath;
            }
        }

        List<GroveEntry> exact = document.Groves
            .Where(g => string.Equals(g.Name, input, StringComparison.Ordinal))
            .ToList();
        if (exact.Count == 1)
        {
            return new GroveResolution(exact[0]);
        }

        List<GroveEntry> exactIgnoreCase = document.Groves
            .Where(g => string.Equals(g.Name, input, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (exactIgnoreCase.Count == 1)
        {
            return new GroveResolution(exactIgnoreCase[0]);
        }

        string normalizedInput = NormalizeKey(input);
        if (normalizedInput.Length > 0)
        {
            List<GroveEntry> normalized = document.Groves
                .Where(g => string.Equals(NormalizeKey(g.Name), normalizedInput, StringComparison.Ordinal))
                .ToList();
            if (normalized.Count == 1)
            {
                return new GroveResolution(normalized[0]);
            }
        }

        List<GroveEntry> folders = document.Groves
            .Where(g => string.Equals(FolderName(g, config.Groves.FolderSlug), input, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (folders.Count == 1)
        {
            return new GroveResolution(folders[0]);
        }

        if (normalizedInput.Length > 0)
        {
            List<GroveEntry> prefixes = document.Groves
                .Where(g => IsDigitSafePrefix(normalizedInput, NormalizeKey(g.Name)))
                .ToList();
            if (prefixes.Count == 1)
            {
                return new GroveResolution(prefixes[0]);
            }

            if (prefixes.Count > 1)
            {
                throw Ambiguous(prefixes.Select(g => g.Name));
            }
        }

        List<GroveEntry> slugs = document.Groves
            .Where(g => !string.IsNullOrWhiteSpace(g.Slug)
                && g.Slug.Contains(input, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (slugs.Count == 1)
        {
            return new GroveResolution(slugs[0]);
        }

        if (slugs.Count > 1)
        {
            throw Ambiguous(slugs.Select(g => g.Name));
        }

        throw NotFound($"Grove '{input}' was not found. Run arb status to list groves.");
    }

    public static string ResolveRepo(GroveEntry grove, string input)
    {
        List<string> exact = grove.Repos
            .Where(r => string.Equals(r, input, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (exact.Count == 1)
        {
            return exact[0];
        }

        List<string> prefixes = grove.Repos
            .Where(r => r.StartsWith(input, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (prefixes.Count == 1)
        {
            return prefixes[0];
        }

        if (prefixes.Count > 1)
        {
            throw Ambiguous(prefixes);
        }

        List<string> fuzzy = grove.Repos
            .Where(r => r.Contains(input, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (fuzzy.Count == 1)
        {
            return fuzzy[0];
        }

        if (fuzzy.Count > 1)
        {
            throw Ambiguous(fuzzy);
        }

        throw new ArbException(
            "repo-missing",
            $"Repository '{input}' is not part of grove '{grove.Name}'.",
            $"Run arb status {grove.Name} to see its trees, or arb grove add {grove.Name} <repo>.",
            7);
    }

    /// <summary>AC-N8: a digit run in the input must match the whole digit run in the key.</summary>
    private static bool IsDigitSafePrefix(string prefix, string key)
    {
        if (!key.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        if (prefix.Length == key.Length)
        {
            return true;
        }

        return !(char.IsAsciiDigit(prefix[^1]) && char.IsAsciiDigit(key[prefix.Length]));
    }

    private static GroveResolution? ResolveByPath(
        ForestDocument document,
        ArboristConfig config,
        string input,
        string? currentDirectory)
    {
        string fullPath = Path.GetFullPath(
            Path.IsPathRooted(input)
                ? input
                : Path.Combine(currentDirectory ?? Directory.GetCurrentDirectory(), input));
        fullPath = Path.TrimEndingDirectorySeparator(fullPath);
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        GroveResolution? direct = MatchByPath(fullPath, document, config, comparison, physical: false);
        if (direct is not null)
        {
            return direct;
        }

        // AC-N12: a symlinked forest root or cwd (for example macOS TMPDIR under /var, whose
        // physical path starts with /private/var) must still resolve, so retry both sides
        // against their physical paths.
        string? physicalInput = TryRealPath(fullPath);
        if (physicalInput is null)
        {
            return null;
        }

        physicalInput = Path.TrimEndingDirectorySeparator(physicalInput);
        return MatchByPath(physicalInput, document, config, comparison, physical: true);
    }

    private static GroveResolution? MatchByPath(
        string path,
        ForestDocument document,
        ArboristConfig config,
        StringComparison comparison,
        bool physical)
    {
        foreach (GroveEntry grove in document.Groves)
        {
            string grovePath = GrovePath(document, config, grove);
            if (physical)
            {
                string? resolved = TryRealPath(grovePath);
                if (resolved is null)
                {
                    continue;
                }

                grovePath = Path.TrimEndingDirectorySeparator(resolved);
            }

            if (string.Equals(path, grovePath, comparison))
            {
                return new GroveResolution(grove);
            }

            if (!IsUnder(path, grovePath, comparison))
            {
                continue;
            }

            string relative = Path.GetRelativePath(grovePath, path);
            string firstSegment = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
            if (grove.Repos.Any(r => string.Equals(r, firstSegment, comparison)))
            {
                return new GroveResolution(grove, firstSegment, path);
            }

            return new GroveResolution(grove);
        }

        return null;
    }

    /// <summary>Resolves symlinks in an existing path (POSIX realpath); null when unavailable.</summary>
    private static string? TryRealPath(string path)
    {
        if (OperatingSystem.IsWindows() || (!File.Exists(path) && !Directory.Exists(path)))
        {
            return null;
        }

        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(path);
        IntPtr input = Marshal.AllocHGlobal(bytes.Length + 1);
        try
        {
            Marshal.Copy(bytes, 0, input, bytes.Length);
            Marshal.WriteByte(input + bytes.Length, 0);

            IntPtr result = realpath(input, IntPtr.Zero);
            if (result == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                return Marshal.PtrToStringUTF8(result);
            }
            finally
            {
                free(result);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException)
        {
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(input);
        }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern IntPtr realpath(IntPtr path, IntPtr resolved);

    [DllImport("libc", SetLastError = true)]
    private static extern void free(IntPtr pointer);

    public static bool IsUnder(string path, string parent, StringComparison comparison)
        => path.StartsWith(parent + Path.DirectorySeparatorChar, comparison)
            || path.StartsWith(parent + Path.AltDirectorySeparatorChar, comparison);

    private static ArbException Ambiguous(IEnumerable<string> candidates)
        => new(
            "ambiguous-match",
            $"Ambiguous match: {string.Join(", ", candidates)}.",
            "Use a more specific grove or repository name.",
            2);

    private static ArbException NotFound(string message)
        => new("grove-not-found", message, "Run arb status to list groves.", 7);
}
