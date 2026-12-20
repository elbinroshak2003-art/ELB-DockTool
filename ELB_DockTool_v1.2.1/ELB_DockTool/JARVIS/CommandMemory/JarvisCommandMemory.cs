using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace ELB_DockTool;

/// <summary>
/// Lightweight standalone command-memory loader. The JSON file contains the English/Tamil/Tanglish
/// command vocabulary. Exact matching is preserved; Tool Task can additionally use conservative
/// whole-phrase snapping for near-miss voice transcripts.
/// </summary>
public static class JarvisCommandMemory
{
    static readonly Lazy<HashSet<string>> variants = new(LoadVariants);
    static readonly Lazy<string[]> literalVariants = new(() => variants.Value.ToArray());

    static HashSet<string> LoadVariants()
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "JARVIS", "CommandMemory", "commands.json");
            if (!File.Exists(path)) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var stream = File.OpenRead(path);
            using var doc = JsonDocument.Parse(stream);
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (doc.RootElement.TryGetProperty("commands", out var commands) && commands.ValueKind == JsonValueKind.Array)
            {
                foreach (var command in commands.EnumerateArray())
                {
                    if (!command.TryGetProperty("variants", out var list) || list.ValueKind != JsonValueKind.Array) continue;
                    foreach (var item in list.EnumerateArray())
                    {
                        string? value = item.GetString();
                        // [NAME] / [ID] / similar templates are intentionally excluded:
                        // phrase snapping is for literal closed Tool Task commands only.
                        if (!string.IsNullOrWhiteSpace(value) && !value.Contains('['))
                            set.Add(Normalize(value));
                    }
                }
            }
            return set;
        }
        catch
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    static string Normalize(string value) =>
        string.Join(' ', (value ?? "")
            .Trim()
            .ToLowerInvariant()
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    public static bool MatchesKnownPhrase(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return variants.Value.Contains(Normalize(text));
    }

    /// <summary>
    /// Conservative whole-phrase command snapping for Tool Task voice transcripts.
    /// Returns false when no sufficiently close unique literal command is found.
    /// </summary>
    public static bool TrySnapPhrase(string transcript, out string snapped, out int distance)
    {
        snapped = transcript;
        distance = 0;
        string source = Normalize(transcript);
        if (string.IsNullOrWhiteSpace(source)) return false;

        // Avoid snapping extremely long free-form requests even if they contain many
        // command words. Tool Task closed commands are intentionally short.
        if (source.Length > 120) return false;

        if (variants.Value.Contains(source))
        {
            snapped = source;
            return true;
        }

        int bestDistance = int.MaxValue;
        string? best = null;
        bool tie = false;

        foreach (string candidate in literalVariants.Value)
        {
            if (candidate.Length == 0) continue;

            // Cheap length gate: a whole-phrase typo should not jump across a large
            // difference in phrase size.
            int maxAllowed = candidate.Length < 15 ? 1 : 2;
            if (Math.Abs(candidate.Length - source.Length) > maxAllowed) continue;

            int d = LevenshteinBounded(source, candidate, maxAllowed);
            if (d > maxAllowed) continue;

            if (d < bestDistance)
            {
                bestDistance = d;
                best = candidate;
                tie = false;
            }
            else if (d == bestDistance && !string.Equals(candidate, best, StringComparison.OrdinalIgnoreCase))
            {
                tie = true;
            }
        }

        if (best == null || tie) return false;

        snapped = best;
        distance = bestDistance;
        try
        {
            string logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ELB-DockTool", "JARVIS");
            Directory.CreateDirectory(logDir);
            string logPath = Path.Combine(logDir, "command_snap.log");
            File.AppendAllText(
                logPath,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\tSNAP\t\"{transcript.Replace("\t", " ")}\"\t=>\t\"{best}\"\td={bestDistance}{Environment.NewLine}",
                Encoding.UTF8);
        }
        catch
        {
            Debug.WriteLine($"JARVIS_COMMAND_SNAP: \"{transcript}\" => \"{best}\" (d={bestDistance})");
        }

        return true;
    }

    static int LevenshteinBounded(string a, string b, int maxDistance)
    {
        if (Math.Abs(a.Length - b.Length) > maxDistance) return maxDistance + 1;
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;

        int[] previous = new int[b.Length + 1];
        int[] current = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) previous[j] = j;

        for (int i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            int rowMin = current[0];
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(
                    Math.Min(current[j - 1] + 1, previous[j] + 1),
                    previous[j - 1] + cost);
                rowMin = Math.Min(rowMin, current[j]);
            }

            if (rowMin > maxDistance) return maxDistance + 1;
            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }
}
