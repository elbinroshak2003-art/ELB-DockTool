using System.Text.RegularExpressions;

namespace ELB_DockTool;

/// <summary>
/// Conservative language cleanup for JARVIS. It improves recognition of common
/// speech-to-text/typing errors without rewriting scientific names or identifiers.
/// </summary>
public static class JarvisLanguageUnderstanding
{
    static readonly (string Pattern, string Replacement)[] Repairs =
    {
        (@"\bmoleculer\b", "molecular"),
        (@"\bmoleculer\b", "molecular"),
        (@"\bweigth\b", "weight"),
        (@"\bwieght\b", "weight"),
        (@"\bmolecular\s+weigth\b", "molecular weight"),
        (@"\bmolecular\s+wieght\b", "molecular weight"),
        (@"\bstrucutral\b", "structural"),
        (@"\bstructual\b", "structural"),
        (@"\bidentifers\b", "identifiers"),
        (@"\bidentifer\b", "identifier"),
        (@"\bsynonims\b", "synonyms"),
        (@"\bsynonmy\b", "synonym"),
        (@"\bhydorgen\b", "hydrogen"),
        (@"\bdoner\b", "donor"),
        (@"\baccepter\b", "acceptor"),
        (@"\brotatble\b", "rotatable"),
        (@"\binstal(?:l)?\b", "install"),
        (@"\binstll\b", "install"),
        (@"\binstalation\b", "installation"),
        (@"\binstalltion\b", "installation"),
        (@"\bactivte\b", "activate"),
        (@"\bacitvate\b", "activate"),
        (@"\bnorml\b", "normal"),
        (@"\btooll\b", "tool"),
        (@"\btoool\b", "tool"),
        (@"\breseach\b", "research"),
        (@"\breserach\b", "research"),
        (@"\bsmall\s+moleculs\b", "small molecules"),
        (@"\blignd\b", "ligand"),
        (@"\bligands?\s+preapre\b", "ligand prepare"),
        (@"\bpreapre\b", "prepare"),
        (@"\bprepair\b", "prepare"),
        (@"\brecepceptor\b", "receptor"),
        (@"\brecepter\b", "receptor"),
        (@"\bpubchm\b", "pubchem"),
        (@"\bpubmedd\b", "pubmed"),
        (@"\buniprot\b", "uniprot"),
        (@"\bopenbable\b", "open babel"),
        (@"\bresuptar\b", "receptor"),
        (@"\bpropression\b", "preparation"),
        (@"\broom\s+(in|out)\b", "zoom $1"),
        (@"\bzooming\s+(in|out)\b", "zoom $1"),
        (@"\blog\s+receptors?\b", "lock receptors"),
        (@"\blog\s+receptor\b", "lock receptors"),
        (@"\block\s+receptor\b", "lock receptors"),
        (@"\block\s+receptors\b", "lock receptors"),
        (@"\blog\s+grid\s+settings\b", "lock grid settings"),
        (@"\blog\s+protein\s+viewer\b", "lock protein viewer"),
        (@"\blog\s+grid\s+viewer\b", "lock grid viewer"),
    };

    public static string NormalizeForJARVIS(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        string text = input
            .Replace('\u2018', '\'')
            .Replace('\u2019', '\'')
            .Replace('\u201C', '"')
            .Replace('\u201D', '"')
            .Replace('\u2013', '-')
            .Replace('\u2014', '-')
            .Trim();

        text = Regex.Replace(text, @"\s+", " ");
        foreach (var repair in Repairs)
            text = Regex.Replace(text, repair.Pattern, repair.Replacement, RegexOptions.IgnoreCase);

        // Conservative token-level fuzzy repair for common JARVIS intent vocabulary.
        // Only known command/property words are eligible; chemical names, PDB IDs, paths
        // and arbitrary user tokens are never fuzzy-rewritten. This helps Whisper/typing
        // variants such as "moleculer weigth", "strucutral identifers", etc.
        string[] vocabulary = {
            "molecular", "formula", "weight", "mass", "properties", "property", "structural",
            "identifiers", "identifier", "synonyms", "synonym", "hydrogen", "donor", "acceptor",
            "rotatable", "bond", "stereocenter", "complexity", "ligand", "ligands", "receptor",
            "receptors", "preparation", "protein", "proteins", "small", "molecules", "native", "installation",
            "install", "dependency", "dependencies", "activate", "normal", "research", "tool",
            "task", "docking", "download", "prepare", "prepared", "viewer", "settings", "module",
            "section", "grid", "verify", "python", "meeko", "pdbfixer", "open", "babel", "clear",
            "save", "lock", "unlock", "select", "remove", "restore", "zoom", "focus", "guide", "enable", "disable", "checkbox", "tick", "untick", "pdbfixer", "nonstandard", "residues", "residue", "heteroatoms", "hetatm", "water", "charge", "assignment", "gasteiger", "lipinski", "ghose", "veber", "egan", "gsk", "pfizer", "exhaustiveness", "modes", "range", "algorithm", "minimize", "minimization", "energy", "smiles", "convert", "browse", "phytochemical", "plant", "properties", "complex", "selected"
        };

        var allowed = new HashSet<string>(vocabulary, StringComparer.OrdinalIgnoreCase);
        // "smiley" is a common Whisper/typing token. Do not fuzzy-rewrite it to
        // "smiles" globally; that can corrupt ordinary language. The command parser
        // accepts it as a SMILES alias only when the surrounding command is explicit.
        var protectedTokens = new HashSet<string>(new[] { "smiley", "smily", "smilie", "smileys" }, StringComparer.OrdinalIgnoreCase);
        var tokens = Regex.Split(text, @"(\s+)");
        for (int i = 0; i < tokens.Length; i++)
        {
            string token = tokens[i];
            if (token.Length < 5 || token.Any(ch => !char.IsLetter(ch)) || protectedTokens.Contains(token)) continue;
            string? best = null;
            int bestDistance = 3;
            foreach (string candidate in allowed)
            {
                // Conservative correction: distance-2 rewrites are too aggressive
                // for scientific speech and can silently change a valid word.
                if (Math.Abs(candidate.Length - token.Length) > 1) continue;
                int d = Levenshtein(token, candidate);
                if (d < bestDistance) { bestDistance = d; best = candidate; }
                else if (d == bestDistance && string.Equals(candidate, token, StringComparison.OrdinalIgnoreCase)) { best = candidate; break; }
            }
            // Only repair a one-edit typo. Never silently rewrite a two-edit token.
            if (best != null && bestDistance <= 1)
                tokens[i] = MatchCase(token, best);
        }

        return Regex.Replace(string.Concat(tokens), @"\s+", " ").Trim();
    }

    static string MatchCase(string source, string replacement)
    {
        if (source.Length > 0 && char.IsUpper(source[0]))
            return char.ToUpperInvariant(replacement[0]) + replacement[1..];
        return replacement;
    }

    static int Levenshtein(string a, string b)
    {
        int[] prev = new int[b.Length + 1];
        int[] cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = char.ToLowerInvariant(a[i - 1]) == char.ToLowerInvariant(b[j - 1]) ? 0 : 1;
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }
}
