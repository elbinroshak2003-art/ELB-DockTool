using System.Text.Json;
using System.Text.RegularExpressions;

namespace ELB_DockTool;

/// <summary>
/// Offline Normal Task knowledge layer. It is deliberately deterministic: it can
/// answer common JARVIS conversation and ELB-DockTool workflow questions without
/// a Gemini key. The 1000-example JSONL corpus is used as a paraphrase
/// and parsing benchmark; answers are curated rather than generated at runtime.
/// </summary>
public static class JarvisOfflineKnowledge
{
    sealed record Entry(int Id, string Intent, string Question, string Answer, string[] Keywords, string Source);

    static readonly object Sync = new();
    static List<Entry>? entries;
    static bool loadAttempted;

    static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a","an","the","is","are","am","i","me","my","you","your","we","our","it","this","that",
        "to","of","for","on","in","with","and","or","but","do","does","did","can","could","would",
        "should","how","what","which","where","when","who","whom","why","please","tell","me","give",
        "show","explain","describe","need","want","help","about","pathi","sollu","sollunga","enna","epdi",
        "eppadi","pannrathu","pannu","pannanum","oda","ku","na","nu","irukku","irukka","the","my"
    };

    public static bool TryAnswer(string text, out string answer)
    {
        answer = "";
        string q = Normalize(text);
        if (q.Length == 0) return false;

        if (TryConversation(q, out answer)) return true;
        EnsureLoaded();
        if (entries == null || entries.Count == 0) return false;

        var qTokens = MeaningfulTokens(q);
        if (qTokens.Count == 0) return false;

        Entry? best = null;
        double bestScore = 0;
        double second = 0;

        foreach (Entry entry in entries)
        {
            string entryText = Normalize(entry.Question);
            var entryTokens = MeaningfulTokens(entryText);
            int overlap = qTokens.Intersect(entryTokens, StringComparer.OrdinalIgnoreCase).Count();
            int keywordHits = entry.Keywords.Count(k => q.Contains(Normalize(k), StringComparison.OrdinalIgnoreCase) || qTokens.Contains(Normalize(k)));

            double score = overlap * 1.0 + keywordHits * 3.0;
            if (entryText.Equals(q, StringComparison.OrdinalIgnoreCase)) score += 20;
            else if (q.Contains(entryText, StringComparison.OrdinalIgnoreCase)) score += 10;

            // Reward compact topic matches, but do not let a single generic word win.
            if (overlap < 2 && keywordHits < 1) continue;
            if (keywordHits >= 2) score += 3;

            if (score > bestScore)
            {
                second = bestScore;
                bestScore = score;
                best = entry;
            }
            else if (score > second)
            {
                second = score;
            }
        }

        // Require a reasonably specific match. The margin prevents broad words such
        // as "install" or "error" from producing an unrelated canned response.
        if (best == null || bestScore < 5 || (bestScore < 8 && bestScore - second < 1.5))
            return false;

        answer = best.Answer.Trim();
        return answer.Length > 0;
    }

    static bool TryConversation(string q, out string answer)
    {
        answer = "";

        if (Regex.IsMatch(q, @"^(?:hi|hello|hey|hey there|hi jarvis|hello jarvis|hey jarvis)\b", RegexOptions.IgnoreCase))
        {
            answer = "Hi! I am JARVIS. I am ready to help. What would you like to work on?";
            return true;
        }

        if (Regex.IsMatch(q, @"\b(?:how are you|how r u|epdi irukka|epdi irukkinga)\b", RegexOptions.IgnoreCase))
        {
            answer = "I am doing well and ready to help with ELB-DockTool, CADD questions, troubleshooting, or normal conversation.";
            return true;
        }

        if (Regex.IsMatch(q, @"\b(?:i am fine|i'm fine|i am good|i'm good|i am doing well|naan fine|naan nalla irukken)\b", RegexOptions.IgnoreCase))
        {
            answer = "Glad to hear that. What would you like to do next?";
            return true;
        }

        if (Regex.IsMatch(q, @"^(?:thanks?|thank you|thankyou|thanks jarvis|romba thanks)\b", RegexOptions.IgnoreCase))
        {
            answer = "You are welcome. I am here whenever you need help.";
            return true;
        }

        if (Regex.IsMatch(q, @"^(?:bye|goodbye|see you|see ya|bye jarvis|goodbye jarvis)\b", RegexOptions.IgnoreCase))
        {
            answer = "Goodbye! I will be here when you need me again.";
            return true;
        }

        if (Regex.IsMatch(q, @"\b(?:who|what person)\b.*\b(?:created|made|built|developed|designed|discovered)\b.*\b(?:you|jarvis)\b|\b(?:who|what person)\b.*\b(?:you|jarvis)\b.*\b(?:created|made|built|developed|designed|discovered)\b", RegexOptions.IgnoreCase))
        {
            answer = "I was created and developed for ELB-DockTool by **Elbin Roshak R**. I was not 'discovered'; JARVIS is the assistant software built into the tool.";
            return true;
        }

        if (Regex.IsMatch(q, @"\b(?:who|what person)\b.*\b(?:created|made|built|developed|designed)\b.*\b(?:elb|docktool)\b|\b(?:elb|docktool)\b.*\b(?:created|made|built|developed|designed)\b.*\b(?:who|whom)\b", RegexOptions.IgnoreCase))
        {
            answer = "ELB-DockTool and its JARVIS integration were developed by **Elbin Roshak R**. The tool integrates independent third-party scientific software rather than claiming ownership of those external components.";
            return true;
        }

        if (Regex.IsMatch(q, @"^(?:who are you|what are you|what is jarvis|tell me about yourself)\??$", RegexOptions.IgnoreCase))
        {
            answer = "I am JARVIS, the assistant built into ELB-DockTool. Tool Task controls the application through deterministic safety-gated logic, while Normal/Research Task handles explanations, conversation and scientific research.";
            return true;
        }

        if (Regex.IsMatch(q, @"\b(?:what can you do|what do you do|what are your capabilities|how can you help)\b", RegexOptions.IgnoreCase))
        {
            answer = "I can help with ELB-DockTool workflow explanations, CADD concepts, deterministic Tool Task commands, supported live scientific lookups, troubleshooting guidance, Normal Task conversation, and optional local Whisper voice input.";
            return true;
        }

        return false;
    }

    static void EnsureLoaded()
    {
        if (loadAttempted) return;
        lock (Sync)
        {
            if (loadAttempted) return;
            loadAttempted = true;
            try
            {
                string path = Path.Combine(AppContext.BaseDirectory, "JARVIS", "OfflineKnowledge", "JARVIS_OFFLINE_KNOWLEDGE_1000.jsonl");
                if (!File.Exists(path)) return;

                var loaded = new List<Entry>(1024);
                foreach (string line in File.ReadLines(path))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        using JsonDocument doc = JsonDocument.Parse(line);
                        JsonElement root = doc.RootElement;
                        int id = root.TryGetProperty("id", out var idEl) ? idEl.GetInt32() : 0;
                        string intent = root.TryGetProperty("intent", out var iEl) ? iEl.GetString() ?? "" : "";
                        string question = root.TryGetProperty("question", out var qEl) ? qEl.GetString() ?? "" : "";
                        string answer = root.TryGetProperty("answer", out var aEl) ? aEl.GetString() ?? "" : "";
                        string source = root.TryGetProperty("source", out var sEl) ? sEl.GetString() ?? "" : "";
                        var keywords = new List<string>();
                        if (root.TryGetProperty("keywords", out var kEl) && kEl.ValueKind == JsonValueKind.Array)
                            foreach (JsonElement k in kEl.EnumerateArray())
                                if (k.ValueKind == JsonValueKind.String) keywords.Add(k.GetString() ?? "");
                        if (question.Length > 0 && answer.Length > 0)
                            loaded.Add(new Entry(id, intent, question, answer, keywords.ToArray(), source));
                    }
                    catch { }
                }
                entries = loaded;
            }
            catch
            {
                entries = new List<Entry>();
            }
        }
    }

    static HashSet<string> MeaningfulTokens(string text)
    {
        return Normalize(text)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(x => x.Length > 1 && !StopWords.Contains(x))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    static string Normalize(string text)
    {
        string s = (text ?? "").Trim().ToLowerInvariant()
            .Replace('’', '\'')
            .Replace('`', '\'');
        s = Regex.Replace(s, @"[^a-z0-9+.#_-]+", " ");
        return Regex.Replace(s, @"\s+", " ").Trim();
    }
}
