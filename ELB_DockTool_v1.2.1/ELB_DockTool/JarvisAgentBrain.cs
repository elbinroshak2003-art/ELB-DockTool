using System.Text.RegularExpressions;

namespace ELB_DockTool;

/// <summary>
/// Standalone deterministic front door for JARVIS. It provides normalization,
/// bounded conversation memory and coarse Tool Task detection. Safety-sensitive
/// routing and lock enforcement live in JarvisAssistant, outside the LLM.
/// </summary>
public static class JarvisAgentBrain
{
    public static string Normalize(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var s = value.Trim().Replace('’', '\'').Replace('`', '\'');
        return Regex.Replace(s, @"\s+", " ");
    }

    public static bool LooksLikeDependencyInstallationTask(string q)
    {
        q = Normalize(q).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(q)) return false;
        bool install = Regex.IsMatch(q, @"\b(?:install|installation|setup|set up|download|upgrade|update|verify|test|configure|repair|fix|install panna|install pannanum|epdi install|eppadi install)\b");
        bool dependency = Regex.IsMatch(q, @"\b(?:python|meeko|open\s*babel|obabel|pdbfixer|openmm|rdkit|numpy|scipy|gemmi|tqdm|pip)\b");
        return install && dependency;
    }

    public static bool LooksLikeToolCommand(string q)
    {
        q = Normalize(q).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(q)) return false;
        if (JarvisCommandMemory.MatchesKnownPhrase(q)) return true;

        if (Regex.IsMatch(q, @"\b(?:move to|go to|navigate to|open|close|download|prepare|load|save|select|clear|delete|remove|restore|enable|disable|tick|untick|set|change|start|execute|cancel|browse|scroll|lock|unlock|zoom|pan|rotate|stop|refresh|convert|split|send|search plant)\b") &&
            Regex.IsMatch(q, @"\b(?:dashboard|molecular docking|docking|molecule converter|converter|phytochemical library|settings|results|receptor|ligand|grid|viewer|protein|PDB|PDBQT|SMILES|Vina|PDBFixer|Meeko|Open Babel|folder|filter|compound)\b", RegexOptions.IgnoreCase))
            return true;

        return Regex.IsMatch(q, @"\b(?:start docking|execute docking|cancel docking|clear data|clear overall data|delete all data|docking mode on|docking mode off)\b", RegexOptions.IgnoreCase);
    }

    public static bool LooksLikeApplicationKnowledge(string q, string uiCatalog)
    {
        q = Normalize(q);
        if (string.IsNullOrWhiteSpace(q) || string.IsNullOrWhiteSpace(uiCatalog)) return false;
        string normalizedQuestion = NormalizeCatalogText(q);
        foreach (string rawLine in uiCatalog.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string name = ExtractCatalogName(rawLine.Trim());
            string normalizedName = NormalizeCatalogText(name);
            if (normalizedName.Length == 0) continue;
            string[] words = normalizedName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length < 2 && normalizedName.Length < 8) continue;
            if (Regex.IsMatch(normalizedQuestion,
                $@"(?<![a-z0-9]){Regex.Escape(normalizedName)}(?![a-z0-9])",
                RegexOptions.IgnoreCase))
                return true;
        }
        return false;
    }

    static string ExtractCatalogName(string line)
    {
        int close = line.IndexOf("] ", StringComparison.Ordinal);
        string value = close >= 0 ? line[(close + 2)..] : line;
        int equals = value.IndexOf(" =", StringComparison.Ordinal);
        if (equals >= 0) value = value[..equals];
        var text = Regex.Match(value, @"(?:^|\|)text=([^|]+)", RegexOptions.IgnoreCase);
        return text.Success ? text.Groups[1].Value.Trim() : value.Trim();
    }

    static string NormalizeCatalogText(string text) => Regex.Replace((text ?? "").ToLowerInvariant(), @"[^a-z0-9]+", " ").Trim();

    public static string BuildBoundedConversation(IEnumerable<string> conversation, int maxTurns = 24, int maxChars = 14000)
    {
        var items = conversation?.Where(x => !string.IsNullOrWhiteSpace(x)).ToList() ?? new List<string>();
        if (items.Count > maxTurns) items = items.Skip(items.Count - maxTurns).ToList();
        string text = string.Join("\n", items);
        return text.Length <= maxChars ? text : text.Substring(text.Length - maxChars);
    }

    public static string BuildSystemGuidance() => """
JARVIS is an independent ELB-DockTool AI assistant.

TOOL TASK is the only mode permitted to operate the application. NORMAL TASK is the
research/explanation mode and never changes application state except the single
phytochemical result-selection bridge.

Understand global English, Indian English, Tanglish, conversational word order, common
Whisper substitutions, abbreviations, and polite request forms. The scientific route is
compositional: intent + entity + property + source, rather than one brittle phrase per
question.

For scientific facts, identifiers and numeric values, the deterministic live-source
router chooses the source before any LLM fallback. Never invent controls, values, PDB IDs,
UniProt accessions, SMILES, formulas, scores, assay measurements or target lists. If a
live source fails, report the source failure instead of guessing.

Nested locks are enforced outside the LLM. While a section is locked, only that section's
commands, universal what-is/explain queries, and its exact unlock phrase are accepted.
Dashboard CLEAR DATA removes ELB-managed project files and active module state after explicit confirmation. It preserves the application, bundled reference datasets, installed dependencies and saved setup. Docking execution is a strict lock.

After successful application actions, confirm completion in first person. Optional local Whisper voice input must call this same text command engine; voice must never bypass safety gates.
""";
}
