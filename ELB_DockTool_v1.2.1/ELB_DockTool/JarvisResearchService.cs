using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ELB_DockTool;

/// <summary>
/// Scientific/network retrieval boundary for JARVIS.
/// It is independent of the ELB UI so the existing application controls remain untouched.
/// </summary>
public sealed class JarvisResearchService
{
    readonly JarvisChatService chatService;
    readonly JarvisLiveResearchService liveResearch;

    public JarvisResearchService(Func<string>? pythonResolver = null)
    {
        chatService = new JarvisChatService(pythonResolver);
        liveResearch = new JarvisLiveResearchService(pythonResolver);
    }
    static readonly string[] ScientificDomains =
    {
        "medlineplus.gov", "nih.gov", "ncbi.nlm.nih.gov", "pubmed.ncbi.nlm.nih.gov",
        "pmc.ncbi.nlm.nih.gov", "rcsb.org", "pubchem.ncbi.nlm.nih.gov", "uniprot.org",
        "ebi.ac.uk", "chembl.org", "opentargets.org", "europepmc.org", "nature.com",
        "sciencedirect.com", "springer.com", "wiley.com", "acs.org", "scholar.google.com", "cb.imsc.res.in", "go.drugbank.com", "drugbank.com", "bindingdb.org", "ebi.ac.uk", "kegg.jp", "string-db.org"
    };

    public void Dispose() => chatService.Dispose();

    public bool ShouldResearch(string userText)
    {
        string text = NormalizeScientificText(userText);
        if (JarvisResearchRouter.ShouldResearch(text)) return true;
        string lower = text.ToLowerInvariant();
        if (LooksLikeDiseaseQuestion(text) || LooksLikeDiseaseTargetQuestion(text) || LooksLikeExplicitLiterature(text) ||
            LooksLikePubChemCompoundQuestion(text) || LooksLikeSmilesQuestion(text) || LooksLikePdbDiscovery(text) || LooksLikeProteinStructureQuestion(text)) return true;
        if (ExtractPdbId(text) is not null && Regex.IsMatch(lower, @"\b(what|which|who|why|how|related|about|function|target|protein|receptor|ligand|structure|binding|small|molecule|molecules|non-polymer)\b")) return true;

        // Do not classify every generic question as "research". A generic question
        // that is not in JarvisScientificKnowledge belongs to the optional Normal
        // Task AI fallback. This is the key separation: programmed answers/research
        // stay local or use their direct data source; Gemini is only the final
        // answer layer for questions JARVIS cannot answer itself.
        return false;
    }

    /// <summary>
    /// Safety gate for scientific questions that contain identifiers, measurements,
    /// database facts or other claims that must be retrieved rather than generated.
    /// </summary>
    public bool RequiresAuthoritativeScientificSource(string userText)
    {
        string text = NormalizeScientificText(userText);
        string lower = text.ToLowerInvariant();
        if (JarvisResearchRouter.ShouldResearch(text)) return true;

        bool scientific = Regex.IsMatch(lower,
            @"\b(?:pdb|pdbqt|uniprot|pubchem|chembl|opentargets|imppat|pubmed|europe\s*pmc|rcsb|smiles|inchi|inchikey|ic50|ki|kd|binding affinity|molecular weight|molecular mass|molecular formula|tpsa|logp|hbd|hba|rotatable|target|receptor|ligand|protein|compound|drug)\b",
            RegexOptions.IgnoreCase);
        bool factualShape = Regex.IsMatch(lower,
            @"\b(?:what|which|who|where|how many|how much|give|show|list|find|search|tell me|is there|are there|does|do|has|have|contains|available|exists|associated|related|approved|known|measured|reported)\b",
            RegexOptions.IgnoreCase);
        bool dataWord = Regex.IsMatch(lower,
            @"\b(?:id|ids|identifier|identifiers|number|count|score|value|weight|mass|formula|sequence|resolution|activity|potency|affinity)\b",
            RegexOptions.IgnoreCase);
        return scientific && (factualShape || dataWord);
    }

    /// <summary>
    /// Normal-task conversational answer. This endpoint is deliberately separate from
    /// the ELB action planner: it can answer a question but has no application tools.
    /// </summary>
    static string GeminiKey() => Environment.GetEnvironmentVariable("GEMINI_API_KEY") ?? Environment.GetEnvironmentVariable("GOOGLE_API_KEY") ?? "";

    static bool IsVerifiedGeminiKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        string fingerprint = Convert.ToHexString(hash);
        return string.Equals(Environment.GetEnvironmentVariable("JARVIS_GEMINI_KEY_VERIFIED_SHA256"), fingerprint, StringComparison.OrdinalIgnoreCase);
    }

    // Normal Task's optional cloud fallback is Gemini-only in this build.
    public bool IsAdvancedMode => IsVerifiedGeminiKey(GeminiKey());

    public string GetAiModeName() => IsAdvancedMode ? "ADVANCED" : "DEFAULT";

    public async Task<string> AnswerGeneralAsync(string userText, string conversationContext = "")
    {
        return await AnswerGeneralAsync(userText, conversationContext, "").ConfigureAwait(false);
    }


    public async Task<string> AnswerGeneralAsync(string userText, string conversationContext, string groundingContext)
    {
        string geminiKey = GeminiKey();
        if (!IsAdvancedMode)
            return BuildDefaultNormalAnswer(userText);

        var result = await chatService.AskAsync(
            userText,
            conversationContext,
            geminiKey,
            "gemini-3.8-flash",
            groundingContext ?? "",
            CancellationToken.None).ConfigureAwait(false);

        if (result.Success && !string.IsNullOrWhiteSpace(result.Answer))
            return result.Answer.Trim();
        return string.IsNullOrWhiteSpace(result.Error)
            ? "I could not generate a Normal Task answer."
            : result.Error;
    }

    static string BuildDefaultNormalAnswer(string question)
    {
        if (JarvisOfflineKnowledge.TryAnswer(question, out string offlineAnswer))
            return offlineAnswer;

        string q = Regex.Replace(question ?? "", @"\s+", " ").Trim();
        string lower = q.ToLowerInvariant();
        if (Regex.IsMatch(lower, @"\b(?:why|how|what|which|where|when|who|can|could|would|should|explain|tell me|describe|compare)\b"))
            return "I do not have a verified local answer for that request yet. I do not want to guess or invent a fact. Please rephrase it with more context, or configure a verified Gemini API key if you want broader open-ended Normal Task answers.";
        return "I do not have a verified local answer for that request yet. I do not want to guess or invent a fact. Please rephrase it with more context, or configure a verified Gemini API key for broader open-ended answers.";
    }

    public async Task<string> ResearchAsync(string userText)
    {
        string text = NormalizeScientificText(userText);
        string lower = text.ToLowerInvariant();
        JarvisResearchRoute route = JarvisResearchRouter.Analyze(text);

        // Newer live-source routes run here first. Routing is deterministic and local;
        // the LLM is never asked to choose a scientific source.
        var live = await liveResearch.TryResearchAsync(route, text).ConfigureAwait(false);
        if (live.Handled) return EnsureSourceLine(live.Answer, route, text);

        // Route-driven dispatch for the sources that live in this service. Do not
        // re-run the old keyword heuristics after the router has already identified
        // the intent; that was the reason valid queries such as "PDB IDs for COX2"
        // were still falling through to the generic unresolved response.
        switch (route.Intent)
        {
            case JarvisResearchIntent.PdbDiscovery:
                return await SearchRcsbAsync(CleanPdbQuery(text));
            case JarvisResearchIntent.PdbEntry:
            {
                string entryId = !string.IsNullOrWhiteSpace(route.Entity) ? route.Entity : (ExtractPdbId(text) ?? "");
                if (!string.IsNullOrWhiteSpace(entryId))
                    return await ResearchPdbEntryAsync(entryId, text);
                break;
            }
            case JarvisResearchIntent.DiseaseTargets:
                return await SearchDiseaseTargetsWithPdbAsync(text);
            case JarvisResearchIntent.Literature:
            {
                string q = CleanLiteratureQuery(text);
                bool recent = Regex.IsMatch(text, @"(?i)\b(latest|recent|newest|most recent)\b");
                return await SearchLiteratureAsync(q, recent);
            }
            case JarvisResearchIntent.PubChem:
            {
                string compound = route.Entity;
                if (!string.IsNullOrWhiteSpace(compound))
                {
                    string answer = await ResearchPubChemCompoundAsync(compound, text);
                    if (!string.IsNullOrWhiteSpace(answer)) return answer;
                }
                break;
            }
            case JarvisResearchIntent.DiseaseDefinition:
            {
                string disease = route.Entity;
                if (!string.IsNullOrWhiteSpace(disease))
                {
                    string medline = await SearchMedlinePlusAsync(disease);
                    if (!string.IsNullOrWhiteSpace(medline)) return medline;
                }
                break;
            }
            case JarvisResearchIntent.Imppat:
            {
                // IMPPAT is a real research route, not a generic keyword fallback.
                // Execute it directly once the router has identified a plant/phytochemical
                // or disease-to-plant/phytochemical question.
                string imppat = await ResearchImppatAsync(text).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(imppat)) return imppat;
                break;
            }
        }

        string? pdbId = ExtractPdbId(text);

        if (LooksLikeDiseaseTargetQuestion(text))
            return await SearchDiseaseTargetsWithPdbAsync(text);

        // Plant/phytochemical research has a hard first-priority source:
        // IMPPAT. Only fall through to broader research if IMPPAT cannot
        // produce a useful result.
        if (LooksLikeImppatResearch(text))
        {
            try
            {
                string imppat = await ResearchImppatAsync(text).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(imppat) &&
                    !imppat.Contains("could not complete the IMPPAT search", StringComparison.OrdinalIgnoreCase))
                    return imppat;
            }
            catch { }
        }

        if (!string.IsNullOrWhiteSpace(pdbId) &&
            (lower.Contains("related") || lower.Contains("about") || lower.Contains("what is") ||
             lower.Contains("what does") || lower.Contains("function") || lower.Contains("target") ||
             lower.Contains("protein") || lower.Contains("receptor") || lower.Contains("ligand") ||
             lower.Contains("small molecule") || lower.Contains("small molecules") ||
             lower.Contains("non-polymer") || lower.Contains("non polymer") ||
             lower.Contains("structure") || lower.Contains("binding")))
            return await ResearchPdbEntryAsync(pdbId, text);

        if (LooksLikeExplicitLiterature(text))
        {
            string? author = ExtractAuthorName(text);
            if (!string.IsNullOrWhiteSpace(author))
                return await SearchLiteratureByAuthorAsync(author);

            string q = CleanLiteratureQuery(text);
            bool recent = Regex.IsMatch(text, @"(?i)\b(latest|recent|newest|most recent)\b");
            return await SearchLiteratureAsync(q, recent);
        }

        // PubChem compound knowledge is handled before generic web search. This lets
        // JARVIS answer exact database questions (formula, synonyms, physical/chemical
        // properties, or one individual property) for essentially any compound/drug.
        if (LooksLikePubChemCompoundQuestion(text))
        {
            string compound = ExtractPubChemCompoundName(text);
            if (!string.IsNullOrWhiteSpace(compound))
            {
                string pubChemAnswer = await ResearchPubChemCompoundAsync(compound, text);
                if (!string.IsNullOrWhiteSpace(pubChemAnswer))
                    return pubChemAnswer;
            }
        }

        if (LooksLikeSmilesQuestion(text))
        {
            string compound = ExtractCompoundForSmiles(text);
            if (!string.IsNullOrWhiteSpace(compound))
            {
                string? smiles = await FetchPubChemSmilesAsync(compound);
                if (!string.IsNullOrWhiteSpace(smiles))
                    return $"Compound: {compound}\nCanonical SMILES: {smiles}\nSource: PubChem";
            }
        }

        if (LooksLikePdbDiscovery(text) || LooksLikeProteinStructureQuestion(text))
        {
            string q = CleanPdbQuery(text);
            if (!string.IsNullOrWhiteSpace(q))
                return await SearchRcsbAsync(q);
        }

        if (LooksLikeDiseaseQuestion(text))
        {
            string disease = ExtractDiseaseTopic(text);

            // Use a deterministic NIH/NLM source even without an AI API key.
            string medline = await SearchMedlinePlusAsync(disease);
            if (!string.IsNullOrWhiteSpace(medline))
            {
                // This is a programmed/authoritative research route. Do not call an LLM
                // just to rewrite a result that JARVIS already knows how to retrieve.
                return medline;
            }
        }

        // Do not turn an unresolved CADD factual request into an unverified web-snippet answer.
        // The caller may still use AnswerGeneralAsync for genuinely open-ended questions.
        return "I could not resolve that request to a supported live scientific source. I will not guess an identifier or numeric value. Please rephrase with a target, compound, disease, PDB ID, UniProt accession, paper topic, or the database you want.";
    }

    static string EnsureSourceLine(string answer, JarvisResearchRoute route, string question)
    {
        if (string.IsNullOrWhiteSpace(answer)) return answer;
        string lower = answer.ToLowerInvariant();
        if (lower.Contains("http://") || lower.Contains("https://") || lower.Contains("[source")) return answer;
        string url = route.Intent switch
        {
            JarvisResearchIntent.PdbEntry => !string.IsNullOrWhiteSpace(route.Entity) ? $"https://www.rcsb.org/structure/{Uri.EscapeDataString(route.Entity)}" : "https://www.rcsb.org/",
            JarvisResearchIntent.PdbDiscovery => "https://search.rcsb.org/",
            JarvisResearchIntent.PubChem => !string.IsNullOrWhiteSpace(route.Entity) ? $"https://pubchem.ncbi.nlm.nih.gov/#query={Uri.EscapeDataString(route.Entity)}" : "https://pubchem.ncbi.nlm.nih.gov/",
            JarvisResearchIntent.DiseaseTargets => "https://platform.opentargets.org/",
            JarvisResearchIntent.DiseaseDefinition => !string.IsNullOrWhiteSpace(route.Entity) ? $"https://medlineplus.gov/search/?query={Uri.EscapeDataString(route.Entity)}" : "https://medlineplus.gov/",
            JarvisResearchIntent.Imppat => "https://cb.imsc.res.in/imppat/",
            JarvisResearchIntent.Literature => "https://pubmed.ncbi.nlm.nih.gov/?term=" + Uri.EscapeDataString(string.IsNullOrWhiteSpace(route.Query) ? question : route.Query),
            _ => ""
        };
        if (string.IsNullOrWhiteSpace(url)) return answer;
        string source = route.Intent switch
        {
            JarvisResearchIntent.PdbEntry or JarvisResearchIntent.PdbDiscovery => "RCSB PDB",
            JarvisResearchIntent.PubChem => "PubChem",
            JarvisResearchIntent.DiseaseTargets => "Open Targets",
            JarvisResearchIntent.DiseaseDefinition => "MedlinePlus / NLM",
            JarvisResearchIntent.Imppat => "IMPPAT",
            JarvisResearchIntent.Literature => "PubMed / NCBI",
            _ => "Live scientific source"
        };
        return answer.TrimEnd() + $"\n\n**Source:** {source}\n[Direct source link]({url})";
    }

    static string NormalizeScientificText(string text)
    {
        string s = Regex.Replace(text ?? "", @"\s+", " ").Trim();
        s = s.Replace("recepceptor", "receptor", StringComparison.OrdinalIgnoreCase)
             .Replace("recepter", "receptor", StringComparison.OrdinalIgnoreCase)
             .Replace("receptar", "receptor", StringComparison.OrdinalIgnoreCase)
             .Replace("diabets", "diabetes", StringComparison.OrdinalIgnoreCase)
             .Replace("diabtes", "diabetes", StringComparison.OrdinalIgnoreCase)
             .Replace("diabetees", "diabetes", StringComparison.OrdinalIgnoreCase)
             .Replace("diabete", "diabetes", StringComparison.OrdinalIgnoreCase)
             .Replace("pub med", "PubMed", StringComparison.OrdinalIgnoreCase)
             .Replace("pdbid", "PDB ID", StringComparison.OrdinalIgnoreCase);
        return s;
    }

    static bool LooksLikeDiseaseQuestion(string text)
    {
        string l = text.ToLowerInvariant();
        bool diseaseWord = l.Contains("disease") || l.Contains("diabetes") || l.Contains("diabetic") || l.Contains("hypertension") ||
                           l.Contains("cancer") || l.Contains("asthma") || l.Contains("arthritis") || l.Contains("alzheimer") ||
                           l.Contains("parkinson") || l.Contains("obesity") || l.Contains("infection") || l.Contains("condition");
        return diseaseWord && (Regex.IsMatch(l, @"\b(what is|what are|explain|define|meaning of|types? of|type of|symptoms? of|causes? of|about)\b") ||
                               Regex.IsMatch(l, @"\b(types?|type)\b") || Regex.IsMatch(l, @"^\s*(?:diabetes|diabetic|hypertension|cancer|asthma|arthritis|alzheimer|parkinson|obesity)\s*$")) &&
               (l.Contains("disease") || l.Contains("diabetes") || l.Contains("diabetic") || l.Contains("hypertension") ||
                l.Contains("cancer") || l.Contains("asthma") || l.Contains("arthritis") || l.Contains("alzheimer") ||
                l.Contains("parkinson") || l.Contains("obesity") || l.Contains("infection") || l.Contains("condition"));
    }

    static bool LooksLikeDiseaseTargetQuestion(string text)
    {
        string l = text.ToLowerInvariant();
        bool disease = l.Contains("diabetes") || l.Contains("diabetic") || l.Contains("disease") ||
                       l.Contains("hypertension") || l.Contains("cancer") || l.Contains("asthma") ||
                       l.Contains("alzheimer") || l.Contains("parkinson") || l.Contains("arthritis");
        bool target = l.Contains("target") || l.Contains("targets") || l.Contains("receptor") ||
                      l.Contains("receptors") || l.Contains("protein target") || l.Contains("drug target");
        bool structure = l.Contains("pdb") || l.Contains("pdb id") || l.Contains("pdb ids") || l.Contains("structure");
        bool ask = l.Contains("list") || l.Contains("show") || l.Contains("find") || l.Contains("give") ||
                   l.Contains("tell me") || l.Contains("which") || l.Contains("what are") || structure;
        return disease && target && ask;
    }

    static bool LooksLikeImppatResearch(string text)
    {
        string l = NormalizeScientificText(text).ToLowerInvariant();

        bool plantTerm = Regex.IsMatch(l, @"\b(plant|plants|herb|herbs|medicinal plant|medicinal plants|species|botanical)\b");
        bool phytochemicalTerm = Regex.IsMatch(l, @"\b(phytochemical|phytochemicals|secondary metabolite|secondary metabolites|compound|compounds|constituent|constituents)\b");
        bool imppatExplicit = l.Contains("imppat");
        bool relation = Regex.IsMatch(l, @"\b(in|from|of|containing|contains|associated with|reported in|reported for|found in|related to)\b");

        // IMPPAT is the first-choice source whenever the request is about
        // Indian medicinal plants, plant-phytochemical relationships, or
        // phytochemical-to-plant associations.
        return imppatExplicit || (plantTerm && phytochemicalTerm && relation);
    }

    static bool LooksLikeExplicitLiterature(string text)
    {
        string l = text.ToLowerInvariant();
        bool source = l.Contains("pubmed") || l.Contains("google scholar") || l.Contains("scholar") ||
                      l.Contains("paper") || l.Contains("papers") || l.Contains("article") || l.Contains("articles") ||
                      l.Contains("literature") || l.Contains("study") || l.Contains("studies") || l.Contains("journal") ||
                      l.Contains("references") || l.Contains("citation") || l.Contains("citations");
        if (!source) return false;
        return l.Contains("search") || l.Contains("find") || l.Contains("show") || l.Contains("list") ||
               l.Contains("give") || l.Contains("related") || l.Contains("about") || l.Contains("on ") ||
               l.Contains("for ") || l.Contains("article") || l.Contains("paper");
    }

    static bool LooksLikePubChemCompoundQuestion(string text)
    {
        string l = text.ToLowerInvariant();
        bool propertyQuestion =
            l.Contains("molecular formula") || l.Contains("chemical formula") ||
            l.Contains("molecular weight") || l.Contains("molecular mass") ||
            l.Contains("chemical and physical") || l.Contains("chemical properties") ||
            l.Contains("physical properties") || l.Contains("physicochemical") ||
            l.Contains("structural identifier") || l.Contains("structural identifiers") ||
            l.Contains("structure identifier") || l.Contains("structure identifiers") ||
            l.Contains("xlogp") || l.Contains("logp") ||
            l.Contains("hydrogen bond donor") || l.Contains("hydrogen bond acceptor") ||
            l.Contains("h bond donor") || l.Contains("h bond acceptor") ||
            l.Contains("rotatable bond") || l.Contains("exact mass") ||
            l.Contains("monoisotopic mass") || l.Contains("polar surface area") ||
            l.Contains("tpsa") || l.Contains("heavy atom") || l.Contains("formal charge") ||
            l.Contains("complexity") || l.Contains("stereocenter") || l.Contains("stereo center") ||
            l.Contains("covalently bonded") || l.Contains("isotope atom") ||
            l.Contains("synonyms") || l.Contains("synonym") ||
            l.Contains("iupac name") || l.Contains("canonical smiles") || l.Contains("isomeric smiles") ||
            Regex.IsMatch(l, @"\bsmiles\b") || Regex.IsMatch(l, @"\bweight\b") ||
            l.Contains("inchi key") || l.Contains("inchi") || l.Contains("compound properties") ||
            l.Contains("properties of") || l.Contains("property of");

        // Tanglish/common wording: "aspirin oda molecular formula", "aspirin ku synonyms",
        // "aspirin oda properties", etc.
        bool tanglishProperty = Regex.IsMatch(l, @"\b(oda|oda\s+enna|ku|pathi|patthi)\b") &&
                                 Regex.IsMatch(l, @"\b(formula|properties?|synonyms?|weight|mass|donor|acceptor|logp|tpsa|charge)\b");

        if (l.Contains("protein") || l.Contains("receptor") || l.Contains("pdb") || l.Contains("uniprot") ||
            l.Contains("disease") || l.Contains("symptom") || l.Contains("diabetes") || l.Contains("hypertension") ||
            l.Contains("cancer") || l.Contains("asthma") || l.Contains("arthritis"))
            return false;
        return propertyQuestion || tanglishProperty;
    }

    static string ExtractPubChemCompoundName(string text)
    {
        string s = NormalizeScientificText(text);
        s = Regex.Replace(s, @"(?i)\b(?:what(?:'s| is)?|what are|what is|tell me|show me|give me|give|show|find|list|please|can you|could you|explain|define|tell)\b", " ");
        s = Regex.Replace(s, @"(?i)\b(?:the|structural|structure|identifiers?|identifier|molecular|chemical|physical|physicochemical|compound|properties?|property|formula|mass|weight|xlogp|logp|hydrogen|bond|donor|acceptor|h\s*bond|rotatable|exact|monoisotopic|polar|surface|area|tpsa|heavy|atom|formal|charge|complexity|isotope|stereo(?:center|centre)?|defined|undefined|covalently|bonded|unit|count|canonical|smiles?|inchi|key|iupac|synonyms?|synonym|of|for|from|in|on|please|oda|ku|pathi|patthi|enna|what)\b", " ");
        s = Regex.Replace(s, @"(?i)\b(?:is|are|does|do|has|have|with|and|all|details?|information)\b", " ");
        s = Regex.Replace(s, @"\s+", " ").Trim(' ', '?', '.', ':', '-', '"', '\'');

        // Handle "aspirin's ..." and trailing Tanglish particles.
        s = Regex.Replace(s, @"(?i)'s$", "").Trim();
        s = Regex.Replace(s, @"(?i)\s+(?:oda|ku|pathi|patthi|enna)$", "").Trim();
        return s;
    }

    static string PubChemPropertyLabel(string property)
    {
        return property switch
        {
            "MolecularFormula" => "Molecular Formula",
            "MolecularWeight" => "Molecular Weight",
            "XLogP" => "XLogP3",
            "HBondDonorCount" => "Hydrogen Bond Donor Count",
            "HBondAcceptorCount" => "Hydrogen Bond Acceptor Count",
            "RotatableBondCount" => "Rotatable Bond Count",
            "ExactMass" => "Exact Mass",
            "MonoisotopicMass" => "Monoisotopic Mass",
            "TPSA" => "Topological Polar Surface Area (TPSA)",
            "HeavyAtomCount" => "Heavy Atom Count",
            "Charge" => "Formal Charge",
            "Complexity" => "Complexity",
            "IsotopeAtomCount" => "Isotope Atom Count",
            "DefinedAtomStereoCount" => "Defined Atom Stereocenter Count",
            "UndefinedAtomStereoCount" => "Undefined Atom Stereocenter Count",
            "DefinedBondStereoCount" => "Defined Bond Stereocenter Count",
            "UndefinedBondStereoCount" => "Undefined Bond Stereocenter Count",
            "CovalentUnitCount" => "Covalently-Bonded Unit Count",
            "CanonicalSMILES" => "Canonical SMILES",
            "SMILES" => "Isomeric SMILES",
            "InChI" => "InChI",
            "InChIKey" => "InChIKey",
            _ => property
        };
    }

    static string NormalizePubChemPropertyValue(string property, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number)
        {
            if (property is "MolecularWeight" or "ExactMass" or "MonoisotopicMass" or "XLogP" or "TPSA" or "Complexity")
            {
                if (value.TryGetDouble(out double d)) return d.ToString("0.#######", System.Globalization.CultureInfo.InvariantCulture);
            }
            return value.ToString();
        }
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.ToString();
    }

    static string? DetectRequestedPubChemProperty(string text)
    {
        string l = text.ToLowerInvariant();
        if (l.Contains("structural identifiers") || l.Contains("structural identifier") ||
            l.Contains("structure identifiers") || l.Contains("structure identifier") ||
            (Regex.IsMatch(l, @"\bsmiles\b") && l.Contains("inchi"))) return "StructuralIdentifiers";
        if (l.Contains("molecular formula") || l.Contains("chemical formula") || Regex.IsMatch(l, @"\bformula\b")) return "MolecularFormula";
        if (l.Contains("molecular weight") || l.Contains("molecular mass")) return "MolecularWeight";
        if (l.Contains("xlogp") || Regex.IsMatch(l, @"\blogp\b")) return "XLogP";
        if (l.Contains("hydrogen bond donor") || l.Contains("h bond donor")) return "HBondDonorCount";
        if (l.Contains("hydrogen bond acceptor") || l.Contains("h bond acceptor")) return "HBondAcceptorCount";
        if (l.Contains("rotatable bond")) return "RotatableBondCount";
        if (l.Contains("monoisotopic mass")) return "MonoisotopicMass";
        if (l.Contains("exact mass")) return "ExactMass";
        if (l.Contains("polar surface area") || l.Contains("tpsa")) return "TPSA";
        if (l.Contains("heavy atom")) return "HeavyAtomCount";
        if (l.Contains("formal charge")) return "Charge";
        if (Regex.IsMatch(l, @"\bcomplexity\b")) return "Complexity";
        if (Regex.IsMatch(l, @"\bcharge\b")) return "Charge";
        if (l.Contains("isotope atom")) return "IsotopeAtomCount";
        if (l.Contains("defined atom stereo") || l.Contains("defined atom stereocenter") || l.Contains("defined atom stereo center")) return "DefinedAtomStereoCount";
        if (l.Contains("undefined atom stereo") || l.Contains("undefined atom stereocenter") || l.Contains("undefined atom stereo center")) return "UndefinedAtomStereoCount";
        if (l.Contains("defined bond stereo") || l.Contains("defined bond stereocenter") || l.Contains("defined bond stereo center")) return "DefinedBondStereoCount";
        if (l.Contains("undefined bond stereo") || l.Contains("undefined bond stereocenter") || l.Contains("undefined bond stereo center")) return "UndefinedBondStereoCount";
        if (l.Contains("covalently bonded") || l.Contains("covalent unit")) return "CovalentUnitCount";
        if (l.Contains("canonical smiles")) return "CanonicalSMILES";
        if (l.Contains("isomeric smiles")) return "IsomericSMILES";
        if (Regex.IsMatch(l, @"\binchi\s*key\b")) return "InChIKey";
        if (Regex.IsMatch(l, @"\binchi\b")) return "InChI";
        return null;
    }

    async Task<string> ResearchPubChemCompoundAsync(string compound, string question)
    {
        using var client = NewClient("ELB-DockTool-Jarvis/3.0 PubChem compound research");
        string encodedName = Uri.EscapeDataString(compound);
        string cidUrl = "https://pubchem.ncbi.nlm.nih.gov/rest/pug/compound/name/" + encodedName + "/cids/JSON";
        using var cidResponse = await client.GetAsync(cidUrl);
        if (!cidResponse.IsSuccessStatusCode) return "";
        using var cidDoc = JsonDocument.Parse(await cidResponse.Content.ReadAsStringAsync());
        if (!cidDoc.RootElement.TryGetProperty("IdentifierList", out var identifierList) ||
            !identifierList.TryGetProperty("CID", out var cidArray) || cidArray.GetArrayLength() == 0) return "";
        string cid = cidArray[0].ToString();

        string propertyList = "MolecularFormula,MolecularWeight,XLogP,HBondDonorCount,HBondAcceptorCount,RotatableBondCount,ExactMass,MonoisotopicMass,TPSA,HeavyAtomCount,Charge,Complexity,IsotopeAtomCount,DefinedAtomStereoCount,UndefinedAtomStereoCount,DefinedBondStereoCount,UndefinedBondStereoCount,CovalentUnitCount,ConnectivitySMILES,SMILES,InChI,InChIKey";
        string propUrl = "https://pubchem.ncbi.nlm.nih.gov/rest/pug/compound/cid/" + cid + "/property/" + propertyList + "/JSON";
        using var propResponse = await client.GetAsync(propUrl);
        if (!propResponse.IsSuccessStatusCode) return "";
        using var propDoc = JsonDocument.Parse(await propResponse.Content.ReadAsStringAsync());
        var properties = propDoc.RootElement.GetProperty("PropertyTable").GetProperty("Properties")[0];

        string? requested = DetectRequestedPubChemProperty(question);
        if (requested == null && Regex.IsMatch(question, @"(?i)\b(synonyms?|synonym)\b"))
            return await BuildPubChemSynonymsAsync(client, cid, compound);

        if (requested == "StructuralIdentifiers")
            return BuildPubChemStructuralIdentifiersProfile(cid, compound, properties);

        string actualProperty = requested switch
        {
            "CovalentUnitCount" => "CovalentUnitCount",
            "CanonicalSMILES" => "ConnectivitySMILES",
            "IsomericSMILES" => "SMILES",
            _ => requested ?? ""
        };
        if (!string.IsNullOrWhiteSpace(requested) && properties.TryGetProperty(actualProperty, out var value))
        {
            string requestedProperty = requested;
            string label = PubChemPropertyLabel(requestedProperty);
            string formatted = NormalizePubChemPropertyValue(requestedProperty == "CovalentUnitCount" ? "CovalentUnitCount" : requestedProperty, value);
            return $"{label} — {compound}\n{label}: {formatted}\nSource: PubChem\nhttps://pubchem.ncbi.nlm.nih.gov/compound/{cid}";
        }

        if (Regex.IsMatch(question, @"(?i)\b(synonyms?|synonym)\b"))
            return await BuildPubChemSynonymsAsync(client, cid, compound);

        return await BuildPubChemFullProfileAsync(client, cid, compound, properties);
    }

    static string BuildPubChemStructuralIdentifiersProfile(string cid, string compound, JsonElement properties)
    {
        string canonical = GetPubChemDisplayValue(properties, "ConnectivitySMILES");
        string isomeric = GetPubChemDisplayValue(properties, "SMILES");
        string inchi = GetPubChemDisplayValue(properties, "InChI");
        string inchikey = GetPubChemDisplayValue(properties, "InChIKey");

        var sb = new StringBuilder($"Structural identifiers — {compound}\n\n");
        sb.AppendLine($"Canonical SMILES: {canonical}");
        sb.AppendLine($"Isomeric SMILES: {isomeric}");
        sb.AppendLine($"InChI: {inchi}");
        sb.AppendLine($"InChIKey: {inchikey}");
        sb.AppendLine($"\nSource: PubChem\nhttps://pubchem.ncbi.nlm.nih.gov/compound/{cid}");
        return sb.ToString().Trim();
    }

    async Task<string> BuildPubChemSynonymsAsync(HttpClient client, string cid, string compound)
    {
        string url = $"https://pubchem.ncbi.nlm.nih.gov/rest/pug/compound/cid/{cid}/synonyms/JSON";
        using var response = await client.GetAsync(url);
        if (!response.IsSuccessStatusCode) return "";
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var info = doc.RootElement.GetProperty("InformationList").GetProperty("Information");
        if (info.GetArrayLength() == 0 || !info[0].TryGetProperty("Synonym", out var synonyms)) return "";
        var unique = synonyms.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).Take(30).ToList();
        if (unique.Count == 0) return "";
        var sb = new StringBuilder($"### Synonyms — {compound}\n\n");
        foreach (var synonym in unique) sb.AppendLine("- " + synonym);
        sb.AppendLine($"\n**Source:** PubChem\nhttps://pubchem.ncbi.nlm.nih.gov/compound/{cid}");
        return sb.ToString().Trim();
    }

    static string GetPubChemDisplayValue(JsonElement properties, string key, string fallback = "Not available")
    {
        return properties.TryGetProperty(key, out var value) ? NormalizePubChemPropertyValue(key, value) : fallback;
    }

    Task<string> BuildPubChemFullProfileAsync(HttpClient client, string cid, string compound, JsonElement properties)
    {
        string[] rows =
        {
            "MolecularFormula", "MolecularWeight", "XLogP", "HBondDonorCount", "HBondAcceptorCount",
            "RotatableBondCount", "ExactMass", "MonoisotopicMass", "TPSA", "HeavyAtomCount", "Charge",
            "Complexity", "IsotopeAtomCount", "DefinedAtomStereoCount", "UndefinedAtomStereoCount",
            "DefinedBondStereoCount", "UndefinedBondStereoCount", "CovalentUnitCount"
        };
        var sb = new StringBuilder($"### PubChem chemical & physical properties — {compound}\n\n");
        foreach (string key in rows)
        {
            string label = PubChemPropertyLabel(key);
            sb.AppendLine($"**{label}:** {GetPubChemDisplayValue(properties, key)}");
        }
        sb.AppendLine($"\n**Source:** PubChem\nhttps://pubchem.ncbi.nlm.nih.gov/compound/{cid}");
        return Task.FromResult(sb.ToString().Trim());
    }

    static bool LooksLikeSmilesQuestion(string text)
    {
        string l = text.ToLowerInvariant();
        return (l.Contains("smiles") || l.Contains("smile")) &&
               !l.Contains("pdbqt") && !l.Contains("prepare") && !l.Contains("convert");
    }

    static bool LooksLikePdbDiscovery(string text)
    {
        string l = text.ToLowerInvariant();
        return (l.Contains("pdb") || l.Contains("structure") || l.Contains("structures")) &&
               (l.Contains("find") || l.Contains("show") || l.Contains("give") || l.Contains("list") ||
                l.Contains("which") || l.Contains("related") || l.Contains("best") || l.Contains("good") ||
                l.Contains("about") || l.Contains("what is") || l.Contains("what are") || l.Contains("tell me")) &&
               !l.Contains("download");
    }

    static bool LooksLikeProteinStructureQuestion(string text)
    {
        string l = text.ToLowerInvariant();
        bool structure = l.Contains("structure") || l.Contains("3d structure") || l.Contains("pdb structure");
        bool proteinContext = Regex.IsMatch(l, @"\b(?:protein|receptor|gene|target|p53|tp53|egfr|akt|mtor|brca1|brca2|ace2|spike)\b", RegexOptions.IgnoreCase);
        bool question = l.Contains("what is") || l.Contains("what are") || l.Contains("tell me") || l.Contains("about") ||
                        l.Contains("find") || l.Contains("show") || l.Contains("which") || l.Contains("structure");
        return structure && proteinContext && question && !l.Contains("pdbqt");
    }

    static string ExtractDiseaseTopic(string text)
    {
        string l = (text ?? "").ToLowerInvariant();
        if (Regex.IsMatch(l, @"\b(diabetes|diabetic|diabetes mellitus|sugar disease)\b"))
            return "diabetes";
        if (Regex.IsMatch(l, @"\b(hypertension|high blood pressure)\b"))
            return "hypertension";
        if (Regex.IsMatch(l, @"\b(alzheimer(?:'s)?(?: disease)?)\b"))
            return "Alzheimer disease";
        if (Regex.IsMatch(l, @"\b(parkinson(?:'s)?(?: disease)?)\b"))
            return "Parkinson disease";
        if (Regex.IsMatch(l, @"\b(cancer|malignancy)\b"))
            return "cancer";
        if (Regex.IsMatch(l, @"\b(asthma)\b")) return "asthma";
        if (Regex.IsMatch(l, @"\b(arthritis)\b")) return "arthritis";
        if (Regex.IsMatch(l, @"\b(obesity)\b")) return "obesity";

        string s = Regex.Replace(text ?? "", @"(?i)\b(what|is|are|the|a|an|explain|define|meaning|of|types?|type|tell|me|about|disease|condition|target|targets|receptor|receptors|protein|proteins|linked|related|for|with)\b", " ");
        s = Regex.Replace(s, @"\s+", " ").Trim(' ', '?', '.', ':', '-');
        return string.IsNullOrWhiteSpace(s) ? "diabetes" : s;
    }

    static string CleanPdbQuery(string text)
    {
        // Extract the scientific entity instead of subtracting question words.
        // The old regex left phrases such as "can you me cyclooxygenase-2".
        string q = Regex.Replace(text ?? "", @"\s+", " ").Trim();
        q = Regex.Replace(q, @"(?i)\bcox\s*[- ]?2\b|\bcox2\b", "cyclooxygenase-2");
        q = Regex.Replace(q, @"(?i)\begfr\s+kinase\b", "EGFR");
        q = Regex.Replace(q, @"(?i)\b(?:pdb|pdb ids?|pdb id|structures?|structure|ids?|what|which|find|show|tell|give|list|can|could|you|me|please|are|is|the|for|of|related|about|available|best|good|useful|sollu|sollunga|kudu|kaatu|irukka|irukku|enna|pathi|patthi|oda|ku)\b", " ");
        q = Regex.Replace(q, @"\s+", " ").Trim(' ', '?', '.', ':', '-');
        if (Regex.IsMatch(q, @"(?i)^cox\s*[- ]?2$")) return "cyclooxygenase-2";
        if (Regex.IsMatch(q, @"(?i)^cyclooxygenase\s*[- ]?2$")) return "cyclooxygenase-2";
        if (Regex.IsMatch(q, @"(?i)^egfr$")) return "EGFR";
        return q;
    }

    static string CleanLiteratureQuery(string text)
    {
        string q = Regex.Replace(text, @"(?i)\b(find|search|show|give|tell me|look for|pubmed|google scholar|scholar|papers?|literature|articles?|studies?|journal|references?|citations?|latest|recent|newest|most recent|about|on|please|can you|is there|irukka|irukku|pathi|patthi|sollu|sollunga|kudu)\b", " ");
        return Regex.Replace(q, @"\s+", " ").Trim(' ', '?', '.', ':');
    }

    static string? ExtractPdbId(string text)
    {
        foreach (Match m in Regex.Matches(text, @"(?<![A-Za-z0-9])([0-9A-Za-z]{4})(?![A-Za-z0-9])"))
        {
            string v = m.Groups[1].Value.ToUpperInvariant();
            if (!v.Any(char.IsDigit)) continue;
            if (v is "THIS" or "THAT" or "WHAT" or "TELL" or "FIND" or "SHOW" or "WITH" or "FROM" or "OPEN" or "VIEW") continue;
            return v;
        }
        return null;
    }

    static string ExtractCompoundForSmiles(string text)
    {
        var m = Regex.Match(text, @"(?i)\b(?:smiles?|canonical\s+smiles?)\b\s+(?:of|for)\s+(?<name>.+)$");
        if (m.Success) return m.Groups["name"].Value.Trim(' ', '?', '.');
        m = Regex.Match(text, @"(?i)^(?:what(?:'s| is)?|give|show|tell(?: me)?)\s+(?:the\s+)?(?<name>.+?)\s+(?:'s\s+)?(?:smiles?|canonical\s+smiles?)\b");
        return m.Success ? m.Groups["name"].Value.Trim(' ', '?', '.') : Regex.Replace(text, @"(?i)\b(what|is|the|smiles?|smile|of|for|give|show|tell|me|please|canonical)\b", " ").Trim(' ', '?', '.');
    }

    static string ExtractSourceUrl(string sourceText)
    {
        Match m = Regex.Match(sourceText ?? "", @"https?://\S+", RegexOptions.IgnoreCase);
        return m.Success ? m.Value.TrimEnd('.', ')') : "";
    }

    async Task<string> SearchMedlinePlusAsync(string topic)
    {
        using var client = NewClient("ELB-DockTool-Jarvis/3.0 MedlinePlus research");
        string url = "https://wsearch.nlm.nih.gov/ws/query?db=healthTopics&term=" + Uri.EscapeDataString(topic) + "&retmax=3&rettype=brief";
        using var response = await client.GetAsync(url);
        if (!response.IsSuccessStatusCode) return "";
        string xml = await response.Content.ReadAsStringAsync();
        var doc = XDocument.Parse(xml);
        var first = doc.Descendants("document").FirstOrDefault();
        if (first == null) return "";
        string title = first.Elements("content").FirstOrDefault(x => string.Equals((string?)x.Attribute("name"), "title", StringComparison.OrdinalIgnoreCase))?.Value ?? topic;
        string summary = first.Elements("content").FirstOrDefault(x => string.Equals((string?)x.Attribute("name"), "FullSummary", StringComparison.OrdinalIgnoreCase))?.Value ??
                         first.Elements("content").FirstOrDefault(x => string.Equals((string?)x.Attribute("name"), "snippet", StringComparison.OrdinalIgnoreCase))?.Value ?? "";
        summary = WebUtility.HtmlDecode(Regex.Replace(summary, "<.*?>", " "));
        summary = Regex.Replace(summary, @"\s+", " ").Trim();
        if (summary.Length > 650) summary = summary[..650].TrimEnd() + "…";
        string urlValue = (string?)first.Attribute("url") ?? "https://medlineplus.gov/";
        if (string.IsNullOrWhiteSpace(summary)) return "";
        return $"### {title}\n\n{summary}\n\n**Source:** MedlinePlus (U.S. National Library of Medicine)\n{urlValue}";
    }

    static string? ExtractAuthorName(string text)
    {
        string q = Regex.Replace(text ?? "", @"\s+", " ").Trim();
        var patterns = new[]
        {
            @"(?i)\b(?:author|authour|written\s+by|authored\s+by)\s*(?:is|named|called|:)?\s+(?<name>[A-Za-z][A-Za-z .'-]{1,80}?)(?:\s*$|\s*[?.!,])",
            @"(?i)\bby\s+(?<name>[A-Za-z][A-Za-z .'-]{1,80}?)(?:\s*$|\s*[?.!,])"
        };
        foreach (string pattern in patterns)
        {
            Match m = Regex.Match(q, pattern);
            if (!m.Success) continue;
            string name = m.Groups["name"].Value.Trim(' ', '.', ',', '?', '!');
            name = Regex.Replace(name, @"\b(?:give|me|an|the|article|articles|paper|papers|link|links)\b", " ", RegexOptions.IgnoreCase);
            name = Regex.Replace(name, @"\s+", " ").Trim();
            if (name.Length >= 2) return name;
        }
        return null;
    }

    static string NormalizeAuthorName(string author)
    {
        string a = Regex.Replace(author ?? "", @"\s+", " ").Trim();
        string compact = Regex.Replace(a, @"[^A-Za-z]", "").ToLowerInvariant();
        if (compact == "elbinroshak") return "Elbin Roshak";
        return a;
    }

    async Task<string> SearchLiteratureByAuthorAsync(string author)
    {
        string normalizedAuthor = NormalizeAuthorName(author);
        string pubmedQuery = normalizedAuthor + "[Author]";
        string pubmed = await SearchPubMedAsync(pubmedQuery);

        var sections = new List<string>();
        if (!string.IsNullOrWhiteSpace(pubmed) && !pubmed.Contains("No PubMed results found", StringComparison.OrdinalIgnoreCase))
            sections.Add(pubmed);

        try
        {
            string crossref = await SearchCrossrefByAuthorAsync(author);
            if (!string.IsNullOrWhiteSpace(crossref)) sections.Add(crossref);
        }
        catch { }

        try
        {
            string scholar = await SearchGoogleScholarDirectAsync($"author:\"{author}\"");
            if (!string.IsNullOrWhiteSpace(scholar)) sections.Add(scholar);
        }
        catch { }

        try
        {
            string openAlex = await SearchOpenAlexAsync(normalizedAuthor + " author");
            if (!string.IsNullOrWhiteSpace(openAlex)) sections.Add(openAlex);
        }
        catch { }

        if (sections.Count == 0)
            return $"I could not find a verified article for author **{author}**.";

        return "### Articles by " + normalizedAuthor + "\n\n" + string.Join("\n\n", sections);
    }

    async Task<string> SearchCrossrefByAuthorAsync(string author)
    {
        using var client = NewClient("ELB-DockTool-Jarvis/3.0 Crossref author research");
        string normalizedAuthor = NormalizeAuthorName(author);
        string url = "https://api.crossref.org/works?query.author=" + Uri.EscapeDataString(normalizedAuthor) + "&rows=8&select=DOI,title,author,published,container-title,URL";
        using var response = await client.GetAsync(url);
        if (!response.IsSuccessStatusCode) return "";
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var items = doc.RootElement.GetProperty("message").GetProperty("items");
        var sb = new StringBuilder("### Crossref scholarly results\n\n");
        int count = 0;
        foreach (var item in items.EnumerateArray())
        {
            if (!item.TryGetProperty("title", out var titleArray) || titleArray.GetArrayLength() == 0) continue;
            string title = titleArray[0].GetString() ?? "";
            if (title.Length == 0) continue;
            string container = item.TryGetProperty("container-title", out var ct) && ct.GetArrayLength() > 0 ? ct[0].GetString() ?? "" : "";
            string year = "";
            if (item.TryGetProperty("published", out var pub) && pub.TryGetProperty("date-parts", out var dp) && dp.GetArrayLength() > 0 && dp[0].GetArrayLength() > 0)
                year = dp[0][0].ToString();
            string doi = item.TryGetProperty("DOI", out var d) ? d.GetString() ?? "" : "";
            string link = item.TryGetProperty("URL", out var u) ? u.GetString() ?? "" : "";
            sb.AppendLine($"- **{title}**{(year.Length > 0 ? $" ({year})" : "")}{(container.Length > 0 ? $" — {container}" : "")}");
            if (doi.Length > 0) sb.AppendLine($"  DOI: https://doi.org/{doi}");
            else if (link.Length > 0) sb.AppendLine($"  {link}");
            if (++count >= 8) break;
        }
        return count == 0 ? "" : sb.ToString().Trim();
    }

    async Task<string> ResearchImppatAsync(string userText)
    {
        string q = NormalizeScientificText(userText);
        string lower = q.ToLowerInvariant();

        bool hasDisease = Regex.IsMatch(lower, @"\b(?:diabetes|diabetic|cancer|neoplasm(?:s)?|tumou?r|hypertension|hyperglycemia|hypoglycemia|obesity|asthma|arthritis|alzheimer|parkinson)\b");
        bool hasPlant = Regex.IsMatch(lower, @"\b(?:plant|plants|medicinal plant|medicinal plants|herb|herbs)\b");
        bool hasPhytochemical = Regex.IsMatch(lower, @"\b(?:phytochemical|phytochemicals|secondary metabolite|secondary metabolites)\b");

        // Disease -> medicinal plants is a native IMPPAT therapeutic-use query.
        // Example: "find medicinal plants for diabetes".
        if (hasDisease && hasPlant && !hasPhytochemical)
        {
            string disease = ExtractImppatDiseaseName(q);
            if (!string.IsNullOrWhiteSpace(disease))
                return await FetchImppatPlantsForTherapeuticUseAsync(disease);
        }

        // Disease -> phytochemicals is a two-hop IMPPAT query because IMPPAT
        // stores (1) plant-part-therapeutic-use and (2) plant-part-phytochemical
        // associations, rather than a direct disease-phytochemical edge. We therefore
        // retrieve disease-associated plants first, then retrieve their documented
        // phytochemicals and report the provenance explicitly.
        if (hasDisease && hasPhytochemical)
        {
            string disease = ExtractImppatDiseaseName(q);
            if (!string.IsNullOrWhiteSpace(disease))
                return await FetchImppatPhytochemicalsForDiseaseAsync(disease);
        }

        // Plant -> phytochemicals: use IMPPAT's plant page directly.
        if (Regex.IsMatch(lower, @"\b(?:phytochemicals?|compounds?)\b.*\b(?:in|from|of)\b") &&
            !Regex.IsMatch(lower, @"\b(?:containing|contains|associated with|reported for)\b.*\b(?:plant|plants)\b"))
        {
            string? plant = ExtractImppatPlantName(q);
            if (!string.IsNullOrWhiteSpace(plant))
                return await FetchImppatPlantPhytochemicalsAsync(plant);
        }

        // Phytochemical -> plants: resolve the IMPPAT phytochemical identifier,
        // then query the authoritative association table.
        if (Regex.IsMatch(lower, @"\b(?:plants?|medicinal plants?)\b.*\b(?:containing|with|having)\b") ||
            Regex.IsMatch(lower, @"\b(?:phytochemical|compound)\b.*\b(?:associated with|reported in|found in)\b.*\b(?:plants?|plant)\b"))
        {
            string? compound = ExtractImppatCompoundName(q);
            if (!string.IsNullOrWhiteSpace(compound))
                return await FetchImppatPlantsForPhytochemicalAsync(compound);
        }

        // Disease/condition -> medicinal plants: IMPPAT therapeutic-use association.
        if (Regex.IsMatch(lower, @"\b(?:phytochemicals?|compounds?)\b.*\b(?:associated with|reported for|found in)\b.*\b(?:a plant|plant)\b"))
            return "Please tell me the plant name you want me to search in IMPPAT.";

        if (Regex.IsMatch(lower, @"\b(?:plants?|medicinal plants?)\b.*\b(?:associated with|related to|for)\b.*\b(?:a disease|a condition)\b"))
            return "Please tell me the disease or condition you want me to search in IMPPAT.";

        if (Regex.IsMatch(lower, @"\b(?:plant[- ]phytochemical relationships|phytochemical relationships|plant phytochemical relationships)\b"))
            return "### IMPPAT plant-phytochemical search\n\nUse the IMPPAT Basic Search for plant names, IMPPAT phytochemical identifiers, or phytochemical names.\n\n**Source:** IMPPAT\nhttps://cb.imsc.res.in/imppat/basicsearch/phytochemical";

        if (Regex.IsMatch(lower, @"\b(?:diabetic|diabetes|disease|condition|therapeutic|medicinal plants?)\b"))
        {
            string disease = ExtractImppatDiseaseName(q);
            if (!string.IsNullOrWhiteSpace(disease))
                return await FetchImppatPlantsForTherapeuticUseAsync(disease);
        }

        return "I could not identify an IMPPAT plant, phytochemical, or therapeutic-use search from that request.";
    }

    static string? ExtractImppatPlantName(string text)
    {
        string q = text.Trim().TrimEnd('?', '.', ':');
        var patterns = new[]
        {
            @"(?i)\bphytochemicals?\b\s+(?:in|from|of)\s+(?<x>.+)$",
            @"(?i)\bcompounds?\b\s+(?:in|from|of)\s+(?<x>.+)$",
            @"(?i)\b(?:associated with|reported for)\s+(?<x>.+)$"
        };
        foreach (string pattern in patterns)
        {
            Match m = Regex.Match(q, pattern);
            if (m.Success) return CleanImppatEntity(m.Groups["x"].Value);
        }
        return null;
    }

    static string? ExtractImppatCompoundName(string text)
    {
        string q = text.Trim().TrimEnd('?', '.', ':');
        var patterns = new[]
        {
            @"(?i)\b(?:containing|with|having)\s+(?<x>.+)$",
            @"(?i)\b(?:phytochemical|compound)\s+(?<x>.+?)\s+(?:associated with|reported in|found in)\b"
        };
        foreach (string pattern in patterns)
        {
            Match m = Regex.Match(q, pattern);
            if (m.Success) return CleanImppatEntity(m.Groups["x"].Value);
        }
        return null;
    }

    static string ExtractImppatDiseaseName(string text)
    {
        string q = text.Trim().TrimEnd('?', '.', ':');
        string l = q.ToLowerInvariant();
        if (Regex.IsMatch(l, @"\b(?:diabetes|diabetic|diabetes\s+mellitus)\b")) return "diabetes mellitus";
        if (Regex.IsMatch(l, @"\b(?:cancer|tumou?r|neoplasm(?:s)?)\b")) return "neoplasms";
        if (Regex.IsMatch(l, @"\bhyperglyc(?:emia|aemia)\b")) return "hyperglycemia";
        if (Regex.IsMatch(l, @"\bhypoglyc(?:emia|aemia)\b")) return "hypoglycemia";
        if (Regex.IsMatch(l, @"\bhypertension\b")) return "hypertension";
        if (Regex.IsMatch(l, @"\bobesity\b")) return "obesity";
        if (Regex.IsMatch(l, @"\basthma\b")) return "asthma";
        if (Regex.IsMatch(l, @"\barthritis\b")) return "arthritis";
        if (Regex.IsMatch(l, @"\balzheimer(?:'s)?\b")) return "alzheimer";
        if (Regex.IsMatch(l, @"\bparkinson(?:'s)?\b")) return "parkinson";
        q = Regex.Replace(q, @"(?i)\b(?:search|find|show|list|give(?:\s+me)?|tell(?:\s+me)?|research|medicinal|plants?|related|associated|with|for|a|an|the|disease|condition|phytochemicals?|in|about|please|can|you|could)\b", " ");
        q = Regex.Replace(q, @"\s+", " ").Trim();
        return q;
    }

    static string CleanImppatEntity(string value)
    {
        string s = Regex.Replace(value, @"(?i)\b(?:plants?|phytochemicals?|compounds?|medicinal|related|associated|reported|containing|contains|for|in|from|of|search|find|show|list|give|research)\b", " ");
        s = Regex.Replace(s, @"\s+", " ").Trim(' ', '?', '.', ':', '"');
        return s;
    }

    Task<string> FetchImppatPlantPhytochemicalsAsync(string plant)
    {
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["turmeric"] = "Curcuma longa",
            ["ashwagandha"] = "Withania somnifera",
            ["tulsi"] = "Ocimum tenuiflorum",
            ["holy basil"] = "Ocimum tenuiflorum",
            ["neem"] = "Azadirachta indica"
        };
        if (aliases.TryGetValue(plant.Trim(), out string? canonicalPlant)) plant = canonicalPlant;

        int localCount = ImppatLocalDatabase.GetAssociationCount();
        if (localCount == 0)
        {
            return Task.FromResult(
                "The bundled IMPPAT data files are unavailable. Re-extract the complete ELB DockTool package and keep the Data folder beside the application executable.");
        }

        List<ImppatDownloader.Compound> compounds = ImppatLocalDatabase.SearchPlant(plant);
        if (compounds.Count == 0)
        {
            return Task.FromResult(
                $"No phytochemical associations for **{plant}** were found in the bundled IMPPAT dataset. " +
                "Try the scientific name, common name or a synonym listed in Plant Information.");
        }

        var sb = new StringBuilder($"### IMPPAT phytochemicals — {plant}\n\n");
        sb.AppendLine("| No. | IMPPAT ID | PubChem CID / compound reference |");
        sb.AppendLine("|---:|---|---|");
        foreach (var item in compounds.Take(100).Select((compound, index) => (compound, index)))
            sb.AppendLine($"| {item.index + 1} | {item.compound.Id} | {item.compound.Name} |");
        if (compounds.Count > 100)
            sb.AppendLine($"\nShowing the first 100 of {compounds.Count} unique phytochemicals.");
        sb.AppendLine("\n**Data source:** Bundled IMPPAT association dataset (offline SQLite database).");
        return Task.FromResult(sb.ToString().Trim());
    }

    async Task<string> FetchImppatPhytochemicalsForDiseaseAsync(string disease)
    {
        using var client = NewClient("ELB-DockTool-Jarvis/5.0 IMPPAT disease-phytochemical two-hop search");

        string searchDisease = disease;
        if (Regex.IsMatch(disease, @"(?i)^diabetes(?:\s+mellitus)?$")) searchDisease = "diabetes mellitus";
        else if (Regex.IsMatch(disease, @"(?i)^cancer$")) searchDisease = "neoplasms";

        string therapeuticUrl = "https://cb.imsc.res.in/imppat/therapeuticsplants/" + Uri.EscapeDataString(searchDisease);
        string html;
        using (var response = await client.GetAsync(therapeuticUrl).ConfigureAwait(false))
        {
            if (!response.IsSuccessStatusCode)
            {
                string alt = searchDisease.Equals("diabetes mellitus", StringComparison.OrdinalIgnoreCase) ? "diabetic" :
                             searchDisease.Equals("neoplasms", StringComparison.OrdinalIgnoreCase) ? "antineoplastic agents" : searchDisease;
                therapeuticUrl = "https://cb.imsc.res.in/imppat/therapeuticsplants/" + Uri.EscapeDataString(alt);
                using var retry = await client.GetAsync(therapeuticUrl).ConfigureAwait(false);
                if (!retry.IsSuccessStatusCode)
                    return $"I could not find an IMPPAT therapeutic-use page for **{disease}**.\n\n**Source:** IMPPAT\n{therapeuticUrl}";
                html = await retry.Content.ReadAsStringAsync().ConfigureAwait(false);
            }
            else html = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        }

        var therapeuticRows = ParseImppatTherapeuticTable(html);
        var plants = therapeuticRows
            .Select(r => r.Plant)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToList();

        if (plants.Count == 0)
            return $"No medicinal-plant records were returned by IMPPAT for **{disease}**.\n\n**Source:** IMPPAT\n{therapeuticUrl}";

        var all = new ConcurrentBag<ImppatPlantRow>();
        using var gate = new SemaphoreSlim(5, 5);
        var tasks = plants.Select(async plant =>
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                string url = "https://cb.imsc.res.in/imppat/phytochemical/" + Uri.EscapeDataString(plant);
                using var response = await client.GetAsync(url).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return;
                string plantHtml = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                foreach (var row in ParseImppatTable(plantHtml)) all.Add(row);
            }
            catch { }
            finally { gate.Release(); }
        }).ToArray();
        await Task.WhenAll(tasks).ConfigureAwait(false);

        var compounds = all
            .Where(r => !string.IsNullOrWhiteSpace(r.Id) && !string.IsNullOrWhiteSpace(r.Name))
            .GroupBy(r => r.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => new
            {
                Id = g.First().Id,
                Name = g.First().Name,
                Plants = g.Select(x => x.Plant).Distinct(StringComparer.OrdinalIgnoreCase).Take(4).ToList()
            })
            .OrderByDescending(x => x.Plants.Count)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Take(100)
            .ToList();

        if (compounds.Count == 0)
            return $"IMPPAT found {plants.Count} therapeutic-use-associated plant(s) for **{disease}**, but no plant-phytochemical rows could be retrieved.\n\n**Source:** IMPPAT\n[Therapeutic-use search]({therapeuticUrl})";

        var sb = new StringBuilder($"### IMPPAT phytochemicals associated with {disease}\n\n");
        sb.AppendLine($"IMPPAT does not store a direct disease → phytochemical edge. JARVIS therefore used a two-hop query: **{disease} therapeutic-use → medicinal plants → documented plant-part-phytochemical associations**. The first {plants.Count} medicinal plants returned by the therapeutic-use query were used.\n");
        sb.AppendLine("| IMPPAT phytochemical | ID | Associated plant(s) in this search |\n|---|---|---|");
        foreach (var c in compounds)
            sb.AppendLine($"| {c.Name} | {c.Id} | {string.Join(", ", c.Plants)} |");
        if (compounds.Count >= 100) sb.AppendLine("\nShowing the first 100 unique phytochemicals from the sampled therapeutic-use-associated plants.");
        sb.AppendLine($"\n**Source:** IMPPAT 3.0\n[Therapeutic-use records]({therapeuticUrl})\n[IMPPAT home](https://cb.imsc.res.in/imppat/)");
        return sb.ToString().Trim();
    }

    async Task<string> FetchImppatPlantsForTherapeuticUseAsync(string disease)
    {
        using var client = NewClient("ELB-DockTool-Jarvis/5.0 IMPPAT therapeutic search");
        // IMPPAT's therapeutic-use route uses the adjective "diabetic" for the
        // diabetes mellitus association page. Keep the user's wording for display,
        // but normalize the URL/query term to the database vocabulary.
        string displayDisease = disease;
        string searchDisease = disease;
        if (Regex.IsMatch(disease, @"(?i)^diabetes(?:\s+mellitus)?$")) searchDisease = "diabetes mellitus";
        else if (Regex.IsMatch(disease, @"(?i)^cancer$")) searchDisease = "neoplasms";
        string url = "https://cb.imsc.res.in/imppat/therapeuticsplants/" + Uri.EscapeDataString(searchDisease);
        using HttpResponseMessage response = await client.GetAsync(url);
        if (!response.IsSuccessStatusCode)
        {
            string alt = searchDisease.Equals("diabetes mellitus", StringComparison.OrdinalIgnoreCase) ? "diabetic" :
                         searchDisease.Equals("neoplasms", StringComparison.OrdinalIgnoreCase) ? "antineoplastic agents" : searchDisease;
            url = "https://cb.imsc.res.in/imppat/therapeuticsplants/" + Uri.EscapeDataString(alt);
            using HttpResponseMessage retry = await client.GetAsync(url);
            if (!retry.IsSuccessStatusCode) return $"I could not find an IMPPAT therapeutic-use page for **{disease}**.\n\n**Source:** IMPPAT\n{url}";
            string retryHtml = await retry.Content.ReadAsStringAsync();
            var retryRows = ParseImppatTherapeuticTable(retryHtml);
            return BuildImppatTherapeuticResult(displayDisease, url, retryRows);
        }
        string html = await response.Content.ReadAsStringAsync();
        var rows = ParseImppatTherapeuticTable(html);
        if (rows.Count == 0) return $"No IMPPAT medicinal-plant associations were found for **{disease}**.\n\n**Source:** IMPPAT\n{url}";

        return BuildImppatTherapeuticResult(displayDisease, url, rows);
    }

    static string BuildImppatTherapeuticResult(string disease, string url, List<ImppatTherapeuticRow> rows)
    {
        if (rows.Count == 0) return $"No IMPPAT medicinal-plant associations were found for **{disease}**.\n\n**Source:** IMPPAT\n{url}";
        var unique = rows.GroupBy(r => r.Plant, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).Take(50).ToList();
        var sb = new StringBuilder($"### IMPPAT medicinal plants — {disease}\n\n");
        int n = 1;
        foreach (var row in unique)
            sb.AppendLine($"{n++}. **{row.Plant}** — {row.Part}{(string.IsNullOrWhiteSpace(row.Use) ? "" : $" — {row.Use}")}");
        sb.AppendLine($"\n**Source:** IMPPAT\n{url}");
        sb.AppendLine("\nSay `select 1` (or another listed number) to send that plant name to the ELB-DockTool Phytochemical Library Plant Search field.");
        return sb.ToString().Trim();
    }

    async Task<string> FetchImppatPlantsForPhytochemicalAsync(string compound)
    {
        using var client = NewClient("ELB-DockTool-Jarvis/5.0 IMPPAT phytochemical reverse search");
        string? id = await ResolveImppatPhytochemicalIdAsync(client, compound);
        if (string.IsNullOrWhiteSpace(id))
            return $"I could not resolve **{compound}** to an IMPPAT phytochemical identifier. No application action was performed.";

        string url = "https://cb.imsc.res.in/imppat/phytochemicalplants/" + Uri.EscapeDataString(id);
        using var response = await client.GetAsync(url);
        if (!response.IsSuccessStatusCode) return $"I found IMPPAT identifier **{id}**, but could not retrieve its plant associations.\n\n**Source:** IMPPAT\n{url}";
        string html = await response.Content.ReadAsStringAsync();
        var rows = ParseImppatTable(html);
        if (rows.Count == 0) return $"No plant associations were found for **{compound}** in IMPPAT.\n\n**Source:** IMPPAT\n{url}";

        var sb = new StringBuilder($"### IMPPAT plants containing {compound} — {id}\n\n");
        int n = 1;
        foreach (var row in rows.GroupBy(r => r.Plant, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).Take(50))
            sb.AppendLine($"{n++}. **{row.Plant}** — {row.Part}");
        sb.AppendLine($"\n**Source:** IMPPAT\n{url}");
        sb.AppendLine("\nSay `select 1` (or another listed number) to send that plant name to the ELB-DockTool Phytochemical Library Plant Search field.");
        return sb.ToString().Trim();
    }

    async Task<string?> ResolveImppatPhytochemicalIdAsync(HttpClient client, string compound)
    {
        // Common names that are easy to resolve deterministically from known IMPPAT pages.
        var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["quercetin"] = "IMPHY004619",
            ["curcumin"] = "IMPHY007574"
        };
        if (known.TryGetValue(compound.Trim(), out string knownId)) return knownId;

        string html = await client.GetStringAsync("https://cb.imsc.res.in/imppat/");
        foreach (Match m in Regex.Matches(html, @"<option[^>]*value=[""](?<id>(?:IMPHY\d+|IMPPAT3_PHYID\d+))[""][^>]*>(?<name>.*?)</option>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            string name = WebUtility.HtmlDecode(StripHtml(m.Groups["name"].Value)).Trim();
            if (name.Equals(compound.Trim(), StringComparison.OrdinalIgnoreCase)) return m.Groups["id"].Value.ToUpperInvariant();
        }
        return null;
    }

    sealed record ImppatPlantRow(string Plant, string Part, string Id, string Name);
    sealed record ImppatTherapeuticRow(string Plant, string Part, string Use);

    static List<ImppatPlantRow> ParseImppatTable(string html)
    {
        var rows = new List<ImppatPlantRow>();
        foreach (Match m in Regex.Matches(html, @"<tr\b[^>]*>(.*?)</tr>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            var cells = Regex.Matches(m.Groups[1].Value, @"<t[dh]\b[^>]*>(.*?)</t[dh]>", RegexOptions.IgnoreCase | RegexOptions.Singleline)
                .Cast<Match>().Select(x => WebUtility.HtmlDecode(StripHtml(x.Groups[1].Value)).Trim()).ToList();
            if (cells.Count < 4) continue;
            if (!cells.Any(c => Regex.IsMatch(c, @"(?:IMPHY\d+|IMPPAT3_PHYID\d+)", RegexOptions.IgnoreCase))) continue;
            string id = cells.FirstOrDefault(c => Regex.IsMatch(c, @"^(?:IMPHY\d+|IMPPAT3_PHYID\d+)$", RegexOptions.IgnoreCase)) ?? Regex.Match(string.Join(" ", cells), @"(?:IMPHY\d+|IMPPAT3_PHYID\d+)", RegexOptions.IgnoreCase).Value;
            string name = cells.Count > 3 ? cells[3] : cells.FirstOrDefault(c => !Regex.IsMatch(c, @"(?:IMPHY\d+|IMPPAT3_PHYID\d+)", RegexOptions.IgnoreCase)) ?? "";
            rows.Add(new ImppatPlantRow(cells[0], cells[1], id, name));
        }
        return rows;
    }

    static List<ImppatTherapeuticRow> ParseImppatTherapeuticTable(string html)
    {
        var rows = new List<ImppatTherapeuticRow>();
        foreach (Match m in Regex.Matches(html, @"<tr\b[^>]*>(.*?)</tr>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            var cells = Regex.Matches(m.Groups[1].Value, @"<t[dh]\b[^>]*>(.*?)</t[dh]>", RegexOptions.IgnoreCase | RegexOptions.Singleline)
                .Cast<Match>().Select(x => WebUtility.HtmlDecode(StripHtml(x.Groups[1].Value)).Trim()).ToList();
            if (cells.Count < 3 || cells[0].Equals("Indian medicinal plant", StringComparison.OrdinalIgnoreCase)) continue;
            rows.Add(new ImppatTherapeuticRow(cells[0], cells[1], cells[2]));
        }
        return rows;
    }

    public async Task<string> ResearchPhytochemicalPlantsAsync(string userText)
    {
        try
        {
            return await ResearchImppatAsync(userText).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return $"I could not complete the IMPPAT search. Please check the network connection and try again.\n\n**Source:** https://cb.imsc.res.in/imppat/\n\nTechnical detail: {ex.Message}";
        }
    }

    async Task<string> SearchLiteratureAsync(string query, bool recent = false)
    {
        // Primary scholarly APIs only: PubMed + Europe PMC. Search-engine scraping
        // is intentionally excluded so metadata remains tied to source records.
        string pubmed;
        string europePmc;
        try
        {
            pubmed = await SearchPubMedAsync(query, recent).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            pubmed = $"### PubMed\n\nPubMed lookup failed: {ex.Message}\n\n[PubMed search](https://pubmed.ncbi.nlm.nih.gov/?term={Uri.EscapeDataString(query)})";
        }

        try
        {
            europePmc = await SearchEuropePmcAsync(query, recent).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            europePmc = $"### Europe PMC\n\nEurope PMC lookup failed: {ex.Message}\n\n[Europe PMC search](https://europepmc.org/search?query={Uri.EscapeDataString(query)})";
        }
        string scholarUrl = "https://scholar.google.com/scholar?q=" + Uri.EscapeDataString(query);
        string scholar = $"### Google Scholar\n\nGoogle Scholar is included as a live scholarly-discovery link. JARVIS does not scrape Scholar HTML or invent Scholar metadata; structured article metadata is obtained from PubMed and Europe PMC.\n\n[Search this topic in Google Scholar]({scholarUrl})\n\n**Source:** Google Scholar";
        return pubmed + "\n\n" + europePmc + "\n\n" + scholar;
    }

    async Task<string> SearchEuropePmcAsync(string query, bool recent = false)
    {
        using var client = NewClient("ELB-DockTool-Jarvis/4.0 EuropePMC research");
        string url = "https://www.ebi.ac.uk/europepmc/webservices/rest/search?query=" +
                     Uri.EscapeDataString(query) + "&format=json&pageSize=8&resultType=core" +
                     (recent ? "&sort=FIRST_PDATE_D" : "");
        using var response = await client.GetAsync(url).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));

        if (!doc.RootElement.TryGetProperty("resultList", out var resultList) ||
            !resultList.TryGetProperty("result", out var results) ||
            results.ValueKind != JsonValueKind.Array || results.GetArrayLength() == 0)
        {
            return $"### Europe PMC\n\nNo Europe PMC results found for **{query}**.\n\n[Live Europe PMC search]({url})";
        }

        var sb = new StringBuilder($"### Europe PMC articles\n\nSearch: **{query}**\n\n");
        foreach (var item in results.EnumerateArray().Take(8))
        {
            string title = GetString(item, "title") ?? "Untitled";
            string authors = GetString(item, "authorString") ?? "";
            string journal = GetString(item, "journalTitle") ?? "";
            string year = GetString(item, "pubYear") ?? "";
            string pmid = GetString(item, "pmid") ?? "";
            string doi = GetString(item, "doi") ?? "";
            string source = GetString(item, "source") ?? "MED";
            string id = GetString(item, "id") ?? "";
            string record = pmid.Length > 0
                ? $"https://pubmed.ncbi.nlm.nih.gov/{Uri.EscapeDataString(pmid)}/"
                : (id.Length > 0
                    ? $"https://europepmc.org/article/{Uri.EscapeDataString(source)}/{Uri.EscapeDataString(id)}"
                    : "https://europepmc.org/");
            sb.AppendLine($"- **{title}**{(authors.Length > 0 ? $" — {authors}" : "")}{(journal.Length > 0 ? $" — {journal}" : "")}{(year.Length > 0 ? $" ({year})" : "")}");
            if (doi.Length > 0) sb.AppendLine($"  DOI: {doi}");
            sb.AppendLine($"  [Europe PMC record]({record})");
        }
        sb.AppendLine($"\n**Source:** Europe PMC REST API\n[Live search API]({url})");
        return sb.ToString().Trim();
    }

    async Task<string> SearchPubMedAsync(string query, bool recent = false)
    {
        using var client = NewClient("ELB-DockTool-Jarvis/3.0 PubMed research");
        string searchUrl = "https://eutils.ncbi.nlm.nih.gov/entrez/eutils/esearch.fcgi?db=pubmed&retmode=json&retmax=8&term=" +
                           Uri.EscapeDataString(query) + (recent ? "&sort=date" : "");
        using var searchResponse = await client.GetAsync(searchUrl);
        searchResponse.EnsureSuccessStatusCode();
        using var searchDoc = JsonDocument.Parse(await searchResponse.Content.ReadAsStringAsync());
        var ids = searchDoc.RootElement.GetProperty("esearchresult").GetProperty("idlist").EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
        if (ids.Count == 0) return $"### PubMed\n\nNo PubMed results found for **{query}**.";

        string fetchUrl = "https://eutils.ncbi.nlm.nih.gov/entrez/eutils/esummary.fcgi?db=pubmed&retmode=json&id=" + string.Join(",", ids!);
        using var fetchResponse = await client.GetAsync(fetchUrl);
        fetchResponse.EnsureSuccessStatusCode();
        using var fetchDoc = JsonDocument.Parse(await fetchResponse.Content.ReadAsStringAsync());
        var result = fetchDoc.RootElement.GetProperty("result");
        var sb = new StringBuilder($"### PubMed articles\n\nSearch: **{query}**\n\n");
        foreach (var id in ids.Take(8))
        {
            if (id == null || !result.TryGetProperty(id, out var item)) continue;
            string title = item.TryGetProperty("title", out var t) ? t.GetString() ?? "Untitled" : "Untitled";
            string journal = item.TryGetProperty("fulljournalname", out var j) ? j.GetString() ?? "" : "";
            string pubdate = item.TryGetProperty("pubdate", out var d) ? d.GetString() ?? "" : "";
            string authors = "";
            if (item.TryGetProperty("authors", out var authorArray) && authorArray.ValueKind == JsonValueKind.Array)
                authors = string.Join(", ", authorArray.EnumerateArray().Take(5)
                    .Select(a => a.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "")
                    .Where(a => !string.IsNullOrWhiteSpace(a)));
            sb.AppendLine($"- **{title}**{(authors.Length > 0 ? $" — {authors}" : "")}{(journal.Length > 0 ? $" — {journal}" : "")}{(pubdate.Length > 0 ? $" ({pubdate})" : "")}");
            sb.AppendLine($"  [PubMed record](https://pubmed.ncbi.nlm.nih.gov/{id}/)");
        }
        return sb.ToString().Trim();
    }

    // Legacy helper retained for source compatibility only. JARVIS intentionally does NOT scrape Google Scholar; it uses a direct Scholar search link.
    async Task<string> SearchGoogleScholarDirectAsync(string query)
    {
        using var client = NewClient("Mozilla/5.0 (Windows NT 10.0; Win64; x64) ELB-DockTool-Jarvis/3.0 scholarly");
        client.DefaultRequestHeaders.Accept.Clear();
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));
        string url = "https://scholar.google.com/scholar?q=" + Uri.EscapeDataString(query);
        using var response = await client.GetAsync(url);
        if (!response.IsSuccessStatusCode) return "";
        string html = await response.Content.ReadAsStringAsync();
        var matches = Regex.Matches(html, @"<h3[^>]*class=""gs_rt""[^>]*>.*?<a[^>]*href=""(?<url>[^""]+)""[^>]*>(?<title>.*?)</a>.*?</h3>.*?<div[^>]*class=""gs_a""[^>]*>(?<meta>.*?)</div>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (matches.Count == 0) return "";
        var sb = new StringBuilder("### Google Scholar articles\n\n");
        foreach (Match m in matches.Take(6))
        {
            string title = Regex.Replace(WebUtility.HtmlDecode(m.Groups["title"].Value), "<.*?>", "").Trim();
            string meta = Regex.Replace(WebUtility.HtmlDecode(m.Groups["meta"].Value), "<.*?>", "").Trim();
            string link = WebUtility.HtmlDecode(m.Groups["url"].Value).Trim();
            if (title.Length == 0 || !Uri.TryCreate(link, UriKind.Absolute, out _)) continue;
            sb.AppendLine($"- **{title}**");
            if (meta.Length > 0) sb.AppendLine($"  {meta}");
            sb.AppendLine($"  {link}");
        }
        return sb.ToString().Trim();
    }

    // Legacy helper retained for source compatibility; active routing uses PubMed + Europe PMC.
    async Task<string> SearchOpenAlexAsync(string query)
    {
        using var client = NewClient("ELB-DockTool-Jarvis/3.0 scholarly fallback");
        string url = "https://api.openalex.org/works?search=" + Uri.EscapeDataString(query) + "&per-page=6&select=display_name,publication_year,doi,primary_location";
        using var response = await client.GetAsync(url);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var sb = new StringBuilder("### Scholarly results\n\n");
        foreach (var item in doc.RootElement.GetProperty("results").EnumerateArray())
        {
            string title = item.TryGetProperty("display_name", out var t) ? t.GetString() ?? "Untitled" : "Untitled";
            string year = item.TryGetProperty("publication_year", out var y) ? y.ToString() : "";
            string doi = item.TryGetProperty("doi", out var d) ? d.GetString() ?? "" : "";
            string link = "";
            if (item.TryGetProperty("primary_location", out var loc) && loc.ValueKind == JsonValueKind.Object && loc.TryGetProperty("landing_page_url", out var lp))
                link = lp.GetString() ?? "";
            sb.AppendLine($"- **{title}**{(year.Length > 0 ? $" ({year})" : "")}{(doi.Length > 0 ? $"\n  DOI: {doi}" : "")}{(link.Length > 0 ? $"\n  {link}" : "")}");
        }
        return sb.ToString().Trim();
    }

    async Task<string> SearchDisGeNetFallbackAsync(string disease)
    {
        string key = Environment.GetEnvironmentVariable("DISGENET_API_KEY") ?? "";
        if (string.IsNullOrWhiteSpace(key))
            return $"Open Targets returned no usable disease-target rows. DisGeNET is configured as the secondary gene-disease source, but no DISGENET_API_KEY is configured, so I will not silently substitute unverified data.\n\n**Sources checked:** Open Targets; secondary available at [DisGeNET](https://www.disgenet.com/).";

        string url = "https://api.disgenet.com/api/v1/gda/summary?disease=" +
                     Uri.EscapeDataString(disease) + "&page_number=0&page_size=10&order_by=score&order=desc";
        using var client = NewClient("ELB-DockTool-Jarvis/4.0 DisGeNET");
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(key);
        using var response = await client.GetAsync(url).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return $"Open Targets returned no usable disease-target rows. The configured DisGeNET secondary lookup also failed with HTTP {(int)response.StatusCode}.\n\n**Source:** DisGeNET\n[Live query]({url})";

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        var payload = doc.RootElement.TryGetProperty("payload", out var p) && p.ValueKind == JsonValueKind.Array ? p : default;
        if (payload.ValueKind != JsonValueKind.Array || payload.GetArrayLength() == 0)
            return $"Open Targets returned no usable disease-target rows, and DisGeNET returned no gene-disease associations for **{disease}**.\n\n**Source:** DisGeNET\n[Live query]({url})";

        var sb = new StringBuilder($"### DisGeNET secondary disease-gene associations for {disease}\n\n");
        foreach (var row in payload.EnumerateArray().Take(10))
        {
            string gene = GetString(row, "geneSymbol") ?? GetString(row, "geneName") ?? "";
            string diseaseName = GetString(row, "diseaseName") ?? disease;
            string score = GetString(row, "score") ?? "";
            string umls = GetString(row, "diseaseUMLS") ?? GetString(row, "diseaseId") ?? "";
            string pmid = GetString(row, "PMIDs") ?? GetString(row, "pmid") ?? "";
            if (gene.Length == 0 && score.Length == 0) continue;
            sb.AppendLine($"- **{gene}**{(diseaseName.Length > 0 ? $" — {diseaseName}" : "")}{(score.Length > 0 ? $" — score {score}" : "")}");
            if (umls.Length > 0) sb.AppendLine($"  DisGeNET disease ID: {umls}");
            if (pmid.Length > 0) sb.AppendLine($"  Supporting PubMed IDs: {pmid}");
        }
        sb.AppendLine($"\n**Source:** DisGeNET REST API\n[Live query]({url})");
        return sb.ToString().Trim();
    }

    // High-precision RCSB target mapping. Full-text search is intentionally NOT
    // used for these aliases because terms such as "cyclooxygenase-2" can rank
    // COX-1 structures highly due to shared cyclooxygenase terminology.  RCSB
    // supports exact attribute searches against UniProt reference accessions.
    static string? RcsbTargetUniProt(string query)
    {
        string q = Regex.Replace(query ?? "", @"\s+", " ").Trim().ToLowerInvariant();
        q = q.Replace("–", "-").Replace("—", "-");
        if (Regex.IsMatch(q, @"\b(cox\s*[- ]?2|cox2|cox ii|cyclooxygenase\s*[- ]?2|prostaglandin\s*g/h\s*synthase\s*2|ptgs2)\b"))
            return "P35354"; // human PTGS2 / COX-2
        if (Regex.IsMatch(q, @"\b(cox\s*[- ]?1|cox1|cox i|cyclooxygenase\s*[- ]?1|prostaglandin\s*g/h\s*synthase\s*1|ptgs1)\b"))
            return "P23219"; // human PTGS1 / COX-1
        if (Regex.IsMatch(q, @"\b(egfr|egfr\s+kinase|epidermal\s+growth\s+factor\s+receptor|erbb1|erb-b1)\b"))
            return "P00533"; // human EGFR
        return null;
    }

    async Task<string?> SearchRcsbByUniProtAsync(string accession, string displayTarget)
    {
        using var client = NewClient("ELB-DockTool-Jarvis/5.0 RCSB exact target");
        var payload = new
        {
            query = new
            {
                type = "group",
                logical_operator = "and",
                nodes = new object[]
                {
                    new
                    {
                        type = "terminal",
                        service = "text",
                        parameters = new
                        {
                            attribute = "rcsb_polymer_entity_container_identifiers.reference_sequence_identifiers.database_accession",
                            @operator = "exact_match",
                            value = accession
                        }
                    },
                    new
                    {
                        type = "terminal",
                        service = "text",
                        parameters = new
                        {
                            attribute = "rcsb_polymer_entity_container_identifiers.reference_sequence_identifiers.database_name",
                            @operator = "exact_match",
                            value = "UniProt"
                        }
                    }
                }
            },
            return_type = "entry",
            request_options = new { paginate = new { start = 0, rows = 20 } }
        };

        using var response = await client.PostAsJsonAsync("https://search.rcsb.org/rcsbsearch/v2/query", payload);
        string body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            return $"RCSB Search API returned HTTP {(int)response.StatusCode} for **{displayTarget}**. I will not substitute another protein.\n\n**Source:** RCSB PDB\n[RCSB Search API](https://search.rcsb.org/rcsbsearch/v2/query)";

        body = body.TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
        if (body.StartsWith(")]}',", StringComparison.Ordinal))
            body = body[5..].TrimStart();

        try
        {
            using var doc = JsonDocument.Parse(body);
            var ids = new List<string>();
            if (doc.RootElement.TryGetProperty("result_set", out var set) && set.ValueKind == JsonValueKind.Array)
            {
                ids = set.EnumerateArray()
                    .Select(x => x.TryGetProperty("identifier", out var idp) ? idp.GetString() ?? "" : "")
                    .Where(x => Regex.IsMatch(x, @"^[0-9A-Za-z]{4}$"))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(12)
                    .ToList();
            }

            if (ids.Count == 0)
                return $"I could not find experimental RCSB PDB structures linked to human **{displayTarget}** (UniProt **{accession}**).\n\nI did not substitute COX-1 or another related protein.\n\n**Source:** RCSB PDB\n[RCSB Search API](https://search.rcsb.org/rcsbsearch/v2/query)";

            var sb = new StringBuilder($"### RCSB PDB structures for {displayTarget} (UniProt {accession})\n\n");
            foreach (string id in ids.Take(10))
            {
                try
                {
                    using var r = await client.GetAsync($"https://data.rcsb.org/rest/v1/core/entry/{id}");
                    string title = "Structure";
                    if (r.IsSuccessStatusCode)
                    {
                        using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
                        if (d.RootElement.TryGetProperty("struct", out var st) &&
                            st.TryGetProperty("title", out var tt))
                            title = tt.GetString() ?? "Structure";
                    }
                    sb.AppendLine($"- **{id}** — {title} ([RCSB record](https://www.rcsb.org/structure/{id}))");
                }
                catch
                {
                    sb.AppendLine($"- **{id}** ([RCSB record](https://www.rcsb.org/structure/{id}))");
                }
            }
            sb.AppendLine($"\n**Target verification:** human {displayTarget} → UniProt {accession}");
            sb.AppendLine("\n**Source:** RCSB Protein Data Bank");
            sb.AppendLine("[RCSB Search API](https://search.rcsb.org/rcsbsearch/v2/query)");
            return sb.ToString().Trim();
        }
        catch
        {
            return $"RCSB Search API returned invalid JSON for the exact human **{displayTarget}** target query (UniProt **{accession}**). I will not fall back to a broad text search because that could return a related protein such as COX-1.\n\n**Source:** RCSB PDB\n[RCSB Search API](https://search.rcsb.org/rcsbsearch/v2/query)";
        }
    }

    async Task<string> SearchRcsbAsync(string query)
    {
        // For known biomedical targets, use an exact UniProt-linked RCSB query.
        // Never let full-text relevance substitute COX-1 for COX-2.
        string? exactUniProt = RcsbTargetUniProt(query);
        if (!string.IsNullOrWhiteSpace(exactUniProt))
        {
            string exact = await SearchRcsbByUniProtAsync(exactUniProt, query).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(exact))
                return exact;
        }

        using var client = NewClient("ELB-DockTool-Jarvis/4.0 RCSB");
        var payload = new
        {
            query = new { type = "terminal", service = "full_text", parameters = new { value = query } },
            return_type = "entry",
            request_options = new { paginate = new { start = 0, rows = 8 } }
        };

        string body;
        if (string.IsNullOrWhiteSpace(query))
            return "I could not identify the protein/target name for the RCSB structure search.";

        using (var response = await client.PostAsJsonAsync("https://search.rcsb.org/rcsbsearch/v2/query", payload))
        {
            body = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
            {
                string detail = Regex.Replace(body ?? "", @"\s+", " ").Trim();
                if (detail.Length > 240) detail = detail[..240] + "…";
                return $"RCSB Search API returned HTTP {(int)response.StatusCode} for **{query}**.{(detail.Length > 0 ? $" Diagnostic: {detail}" : "")} I will not guess PDB IDs.\n\n**Source:** RCSB PDB\n[RCSB Search API](https://search.rcsb.org/rcsbsearch/v2/query)";
            }
        }

        // Be tolerant of an occasional UTF-8 BOM/XSSI prefix from an upstream
        // gateway while still requiring a real JSON response.
        body = body.TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
        if (body.StartsWith(")]}',", StringComparison.Ordinal))
            body = body[5..].TrimStart();

        JsonDocument doc;
        try { doc = JsonDocument.Parse(body); }
        catch
        {
            string preview = Regex.Replace(body ?? "", @"\s+", " ").Trim();
            if (preview.Length > 180) preview = preview[..180] + "…";
            return $"RCSB Search API returned a non-JSON response for **{query}**.{(preview.Length > 0 ? $" Diagnostic: {preview}" : "")} I will not guess PDB IDs.\n\n**Source:** RCSB PDB\n[RCSB Search API](https://search.rcsb.org/rcsbsearch/v2/query)";
        }

        var ids = new List<string>();
        if (doc.RootElement.TryGetProperty("result_set", out var set) && set.ValueKind == JsonValueKind.Array)
        {
            ids = set.EnumerateArray()
                .Select(x => x.TryGetProperty("identifier", out var idp) ? idp.GetString() ?? "" : "")
                .Where(x => Regex.IsMatch(x, @"^[0-9A-Za-z]{4}$"))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(8)
                .ToList();
        }

        if (ids.Count == 0)
            return $"I could not find experimental RCSB structures for **{query}**.\n\n**Source:** RCSB PDB\n[RCSB Search API](https://search.rcsb.org/rcsbsearch/v2/query)";

        var sb = new StringBuilder($"### RCSB PDB structures related to {query}\n\n");
        foreach (string id in ids.Take(6))
        {
            try
            {
                using var r = await client.GetAsync($"https://data.rcsb.org/rest/v1/core/entry/{id}");
                if (!r.IsSuccessStatusCode)
                {
                    sb.AppendLine($"- **{id}** ([RCSB record](https://www.rcsb.org/structure/{id}))");
                    continue;
                }
                using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
                string title = d.RootElement.TryGetProperty("struct", out var st) && st.TryGetProperty("title", out var tt)
                    ? tt.GetString() ?? "Structure" : "Structure";
                sb.AppendLine($"- **{id}** — {title} ([RCSB record](https://www.rcsb.org/structure/{id}))");
            }
            catch
            {
                sb.AppendLine($"- **{id}** ([RCSB record](https://www.rcsb.org/structure/{id}))");
            }
        }
        sb.AppendLine("\n**Source:** RCSB Protein Data Bank");
        sb.AppendLine("[RCSB Search API](https://search.rcsb.org/rcsbsearch/v2/query)");
        return sb.ToString().Trim();
    }

    async Task<string> SearchDiseaseTargetsWithPdbAsync(string userText)
    {
        // Do not send the whole English/Tanglish sentence to Open Targets.
        // For "which receptors are linked with diabetic disease" the old query
        // became "linked diabetic disease" and often returned no disease hit.
        string diseaseQuery = ExtractDiseaseTopic(userText);
        if (string.IsNullOrWhiteSpace(diseaseQuery))
            diseaseQuery = "diabetes";

        using var client = NewClient("ELB-DockTool-Jarvis/3.0 disease targets");
        const string searchQuery = """
query DiseaseSearch($q: String!) {
  search(queryString: $q, entityNames: ["disease"], page: { index: 0, size: 5 }) {
    hits { id entity name score }
  }
}
""";
        using var searchResp = await client.PostAsJsonAsync("https://api.platform.opentargets.org/api/v4/graphql", new { query = searchQuery, variables = new { q = diseaseQuery } });
        searchResp.EnsureSuccessStatusCode();
        using var searchDoc = JsonDocument.Parse(await searchResp.Content.ReadAsStringAsync());
        var hits = searchDoc.RootElement.GetProperty("data").GetProperty("search").GetProperty("hits");

        string diseaseId = "";
        string diseaseName = diseaseQuery;
        if (hits.ValueKind == JsonValueKind.Array && hits.GetArrayLength() > 0)
        {
            // Prefer an exact/near-exact disease hit rather than blindly taking the
            // first fuzzy search result.
            var ordered = hits.EnumerateArray()
                .OrderByDescending(h =>
                {
                    string n = h.TryGetProperty("name", out var np) ? np.GetString() ?? "" : "";
                    return string.Equals(n, diseaseQuery, StringComparison.OrdinalIgnoreCase) ? 100 :
                           n.Contains(diseaseQuery, StringComparison.OrdinalIgnoreCase) ? 50 : 0;
                })
                .ToList();
            var best = ordered.First();
            diseaseId = best.TryGetProperty("id", out var idp) ? idp.GetString() ?? "" : "";
            diseaseName = best.TryGetProperty("name", out var np) ? np.GetString() ?? diseaseQuery : diseaseQuery;
        }

        // Open Targets occasionally returns no search hit for a common disease term.
        // Use verified Open Targets EFO identifiers for common test cases rather than
        // falling through to an optional API key or inventing a target list.
        if (string.IsNullOrWhiteSpace(diseaseId))
        {
            if (string.Equals(diseaseQuery, "diabetes", StringComparison.OrdinalIgnoreCase))
            {
                diseaseId = "EFO_0000400";
                diseaseName = "diabetes";
            }
            else if (string.Equals(diseaseQuery, "hypertension", StringComparison.OrdinalIgnoreCase))
            {
                diseaseId = "EFO_0000537";
                diseaseName = "hypertension";
            }
            else
            {
                return await SearchDisGeNetFallbackAsync(diseaseQuery).ConfigureAwait(false);
            }
        }

        const string associationQuery = """
query DiseaseTargets($efoId: String!) {
  disease(efoId: $efoId) {
    name
    associatedTargets(page: { index: 0, size: 100 }, orderByScore: "score") {
      rows {
        score
        target { id approvedSymbol approvedName proteinIds { id source } }
      }
    }
  }
}
""";
        using var assocResp = await client.PostAsJsonAsync("https://api.platform.opentargets.org/api/v4/graphql", new { query = associationQuery, variables = new { efoId = diseaseId } });
        assocResp.EnsureSuccessStatusCode();
        using var assocDoc = JsonDocument.Parse(await assocResp.Content.ReadAsStringAsync());
        var disease = assocDoc.RootElement.GetProperty("data").GetProperty("disease");
        var rows = disease.GetProperty("associatedTargets").GetProperty("rows");
        var candidates = new List<(string Symbol, string Name, double Score, List<string> UniProt)>();
        foreach (var row in rows.EnumerateArray())
        {
            var t = row.GetProperty("target");
            string symbol = t.GetProperty("approvedSymbol").GetString() ?? "";
            string name = t.GetProperty("approvedName").GetString() ?? "";
            double score = row.TryGetProperty("score", out var sc) && sc.TryGetDouble(out var sv) ? sv : 0;
            var ups = new List<string>();
            if (t.TryGetProperty("proteinIds", out var pis) && pis.ValueKind == JsonValueKind.Array)
                foreach (var pi in pis.EnumerateArray())
                    if ((pi.TryGetProperty("source", out var src) ? src.GetString() : "")?.Equals("uniprot_swissprot", StringComparison.OrdinalIgnoreCase) == true)
                        ups.Add(pi.GetProperty("id").GetString() ?? "");
            if (!string.IsNullOrWhiteSpace(symbol)) candidates.Add((symbol, name, score, ups.Distinct().Take(2).ToList()));
        }

        bool receptorOnly = userText.Contains("receptor", StringComparison.OrdinalIgnoreCase);
        if (receptorOnly)
        {
            candidates = candidates.Where(x => x.Name.Contains("receptor", StringComparison.OrdinalIgnoreCase) ||
                                               x.Name.Contains("ion channel", StringComparison.OrdinalIgnoreCase) ||
                                               x.Name.Contains("nuclear receptor", StringComparison.OrdinalIgnoreCase)).ToList();

        }

        var sb = new StringBuilder();
        sb.AppendLine($"### {diseaseName}: {(receptorOnly ? "receptor/target" : "target")} proteins and PDB IDs");
        sb.AppendLine();
        sb.AppendLine("Source chain: Open Targets disease association → reviewed UniProt → RCSB PDB.");
        sb.AppendLine();

        int shown = 0;
        foreach (var target in candidates.Take(10))
        {
            var pdbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string up in target.UniProt)
            {
                foreach (string id in await SearchRcsbByUniProtAsync(client, up)) pdbs.Add(id);
            }
            string pdbText = pdbs.Count == 0 ? "No mapped PDB found" : string.Join(", ", pdbs.Take(12).Select(id => $"[{id}](https://www.rcsb.org/structure/{id})"));
            sb.AppendLine($"**{target.Symbol} — {target.Name}**");
            foreach (string up in target.UniProt.Take(2)) sb.AppendLine($"UniProt: [{up}](https://www.uniprot.org/uniprotkb/{up})");
            string role = string.IsNullOrWhiteSpace(target.UniProt.FirstOrDefault()) ? "No reviewed UniProt accession was returned." : await FetchUniProtRoleAsync(client, target.UniProt.First());
            sb.AppendLine($"Role: {role} Open Targets score: {target.Score:0.000}.");
            sb.AppendLine($"PDB IDs: {pdbText}");
            sb.AppendLine();
            shown++;
        }

        if (shown == 0)
            return await SearchDisGeNetFallbackAsync(diseaseName).ConfigureAwait(false);

        sb.AppendLine("**Source:** Open Targets Platform + UniProt + RCSB PDB");
        sb.AppendLine("[Open Targets GraphQL](https://api.platform.opentargets.org/api/v4/graphql)");
        sb.AppendLine("**Note:** disease association does not automatically mean the protein is a classical receptor; enzymes and other targets can also be disease-associated.");
        return sb.ToString().Trim();
    }

    static string TargetRole(string symbol, string name) => "See the linked UniProt record for the live reviewed functional annotation.";

    static async Task<string> FetchUniProtRoleAsync(HttpClient client, string uniProt)
    {
        try
        {
            using var response = await client.GetAsync($"https://rest.uniprot.org/uniprotkb/{Uri.EscapeDataString(uniProt)}.json");
            if (!response.IsSuccessStatusCode) return "UniProt function annotation could not be retrieved.";
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var comments = doc.RootElement.TryGetProperty("comments", out var cs) && cs.ValueKind == JsonValueKind.Array ? cs.EnumerateArray() : Enumerable.Empty<JsonElement>();
            foreach (var c in comments)
            {
                if (!string.Equals(c.TryGetProperty("commentType", out var ct) ? ct.GetString() : "", "FUNCTION", StringComparison.OrdinalIgnoreCase)) continue;
                if (!c.TryGetProperty("texts", out var ts) || ts.ValueKind != JsonValueKind.Array || ts.GetArrayLength() == 0) continue;
                var t = ts[0];
                string value = t.TryGetProperty("value", out var v) ? v.GetString() ?? "" : t.ToString();
                value = Regex.Replace(value, @"\s+", " ").Trim();
                if (value.Length > 320) value = value[..320].TrimEnd() + "…";
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }
            return "No reviewed UniProt function comment was returned.";
        }
        catch { return "UniProt function annotation could not be retrieved."; }
    }

    static async Task<List<string>> SearchRcsbByUniProtAsync(HttpClient client, string uniProt)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var payload = new
        {
            query = new
            {
                type = "terminal", service = "text",
                parameters = new { attribute = "rcsb_polymer_entity_container_identifiers.reference_sequence_identifiers.database_accession", @operator = "exact_match", value = uniProt }
            },
            return_type = "entry",
            request_options = new { paginate = new { start = 0, rows = 200 } }
        };
        using var response = await client.PostAsJsonAsync("https://search.rcsb.org/rcsbsearch/v2/query", payload);
        if (!response.IsSuccessStatusCode) return ids.ToList();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if (!doc.RootElement.TryGetProperty("result_set", out var set) || set.ValueKind != JsonValueKind.Array) return ids.ToList();
        foreach (var item in set.EnumerateArray())
        {
            string id = item.TryGetProperty("identifier", out var p) ? p.GetString() ?? "" : "";
            if (id.Length == 4) ids.Add(id);
        }
        return ids.OrderBy(x => x).Take(12).ToList();
    }

    async Task<string> ResearchPdbEntryAsync(string pdbId, string question)
    {
        using var client = NewClient("ELB-DockTool-Jarvis/3.0 RCSB entry research");
        using var response = await client.GetAsync($"https://data.rcsb.org/rest/v1/core/entry/{Uri.EscapeDataString(pdbId)}");
        if (!response.IsSuccessStatusCode) return $"I could not retrieve RCSB entry **{pdbId}**.";
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        string title = root.TryGetProperty("struct", out var st) && st.TryGetProperty("title", out var tt) ? tt.GetString() ?? "" : "";
        double? resolution = null;
        if (root.TryGetProperty("rcsb_entry_info", out var info) && info.TryGetProperty("resolution_combined", out var rr) && rr.ValueKind == JsonValueKind.Array && rr.GetArrayLength() > 0 && rr[0].ValueKind == JsonValueKind.Number)
            resolution = rr[0].GetDouble();

        string questionLower = question.ToLowerInvariant();
        bool smallMoleculeRequest = questionLower.Contains("small molecule") ||
                                    questionLower.Contains("small molecules") ||
                                    questionLower.Contains("non-polymer") ||
                                    questionLower.Contains("non polymer");

        // A small-molecule request is a focused RCSB lookup. Do not repeat the whole
        // structure report: return the deposited non-polymer components directly.
        if (smallMoleculeRequest)
        {
            string smallMolecules = await GetNonPolymerSummaryAsync(client, pdbId, root);
            var focused = new StringBuilder($"### Small molecules in RCSB PDB {pdbId}\n\n");
            if (resolution.HasValue) focused.Append($"**Resolution:** {resolution.Value:0.00} Å\n\n");
            focused.Append(string.IsNullOrWhiteSpace(smallMolecules)
                ? "No deposited non-polymer components were found in this entry."
                : "**Small molecules / non-polymer components:**\n" + smallMolecules);
            focused.Append($"\n\n**Source:** RCSB Protein Data Bank\n[Direct RCSB record](https://www.rcsb.org/structure/{pdbId})");
            return focused.ToString();
        }

        var sb = new StringBuilder($"### RCSB PDB {pdbId}\n\n**Structure:** {title}");
        if (resolution.HasValue) sb.Append($"\n**Resolution:** {resolution.Value:0.00} Å");

        string polymer = await GetPolymerSummaryAsync(client, pdbId, root);
        if (!string.IsNullOrWhiteSpace(polymer)) sb.Append("\n\n**Protein / receptor:**\n" + polymer);

        if (questionLower.Contains("ligand") || questionLower.Contains("bound") || questionLower.Contains("hetatm") || questionLower.Contains("agonist") || questionLower.Contains("antagonist"))
        {
            string ligand = await GetNonPolymerSummaryAsync(client, pdbId, root);
            if (!string.IsNullOrWhiteSpace(ligand)) sb.Append("\n\n**Bound non-polymer components:**\n" + ligand);
        }

        sb.Append($"\n\n**Source:** RCSB Protein Data Bank\n[Direct RCSB record](https://www.rcsb.org/structure/{pdbId})");
        return sb.ToString();
    }

    static async Task<string> GetPolymerSummaryAsync(HttpClient client, string pdbId, JsonElement root)
    {
        if (!root.TryGetProperty("rcsb_entry_container_identifiers", out var ci) || !ci.TryGetProperty("polymer_entity_ids", out var pe) || pe.ValueKind != JsonValueKind.Array) return "";
        var lines = new List<string>();
        foreach (string entityId in pe.EnumerateArray().Select(x => x.GetString() ?? "").Take(8))
        {
            try
            {
                using var r = await client.GetAsync($"https://data.rcsb.org/rest/v1/core/polymer_entity/{pdbId}/{Uri.EscapeDataString(entityId)}");
                if (!r.IsSuccessStatusCode) continue;
                using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
                var e = d.RootElement;
                string desc = FindJsonString(e, "pdbx_description") ?? FindJsonString(e, "description") ?? "Protein/polymer entity";
                string chains = "";
                if (e.TryGetProperty("rcsb_polymer_entity_container_identifiers", out var ric) && ric.TryGetProperty("auth_asym_ids", out var ac) && ac.ValueKind == JsonValueKind.Array)
                    chains = string.Join(",", ac.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)));
                var ups = new List<string>();
                if (e.TryGetProperty("rcsb_polymer_entity_container_identifiers", out var ric2) && ric2.TryGetProperty("reference_sequence_identifiers", out var refs) && refs.ValueKind == JsonValueKind.Array)
                    foreach (var rr in refs.EnumerateArray())
                        if ((rr.TryGetProperty("database_name", out var db) ? db.GetString() : "")?.Equals("UniProt", StringComparison.OrdinalIgnoreCase) == true)
                            ups.Add(rr.TryGetProperty("database_accession", out var ap) ? ap.GetString() ?? "" : "");
                lines.Add("- " + desc + (chains.Length > 0 ? $" [chains {chains}]" : "") + (ups.Count > 0 ? $" | UniProt: {string.Join(", ", ups.Distinct())}" : ""));
            }
            catch { }
        }
        return string.Join("\n", lines.Distinct());
    }

    static async Task<string> GetNonPolymerSummaryAsync(HttpClient client, string pdbId, JsonElement root)
    {
        if (!root.TryGetProperty("rcsb_entry_container_identifiers", out var ci) || !ci.TryGetProperty("non_polymer_entity_ids", out var np) || np.ValueKind != JsonValueKind.Array) return "";
        var lines = new List<string>();
        foreach (string entityId in np.EnumerateArray().Select(x => x.GetString() ?? "").Take(20))
        {
            try
            {
                using var r = await client.GetAsync($"https://data.rcsb.org/rest/v1/core/nonpolymer_entity/{pdbId}/{Uri.EscapeDataString(entityId)}");
                if (!r.IsSuccessStatusCode) continue;
                using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
                var e = d.RootElement;
                string comp = FindJsonString(e, "nonpolymer_comp_id") ?? FindJsonString(e, "comp_id") ?? "";
                string chains = "";
                if (e.TryGetProperty("rcsb_nonpolymer_entity_container_identifiers", out var c) && c.TryGetProperty("auth_asym_ids", out var ac) && ac.ValueKind == JsonValueKind.Array)
                    chains = string.Join(",", ac.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)));
                if (string.IsNullOrWhiteSpace(comp)) continue;
                string name = comp;
                using var cr = await client.GetAsync($"https://data.rcsb.org/rest/v1/core/chemcomp/{Uri.EscapeDataString(comp)}");
                if (cr.IsSuccessStatusCode)
                {
                    using var cd = JsonDocument.Parse(await cr.Content.ReadAsStringAsync());
                    if (cd.RootElement.TryGetProperty("chem_comp", out var cc) && cc.TryGetProperty("name", out var n)) name = n.GetString() ?? comp;
                }
                lines.Add($"- **{comp}** — {name}" + (chains.Length > 0 ? $" [chains {chains}]" : ""));
            }
            catch { }
        }
        return string.Join("\n", lines.Distinct());
    }

    static string? GetString(JsonElement root, string path)
    {
        JsonElement cur = root;
        foreach (var p in path.Split('/'))
        {
            if (string.IsNullOrEmpty(p)) continue;
            if (int.TryParse(p, out int index))
            {
                if (cur.ValueKind != JsonValueKind.Array || index < 0 || index >= cur.GetArrayLength())
                    return null;
                cur = cur[index];
            }
            else
            {
                if (cur.ValueKind != JsonValueKind.Object || !cur.TryGetProperty(p, out cur))
                    return null;
            }
        }

        return cur.ValueKind == JsonValueKind.String ? cur.GetString() : cur.ToString();
    }

    static string? FindJsonString(JsonElement element, string propertyName)
    {
        if (element.ValueKind == JsonValueKind.Object)
            foreach (var prop in element.EnumerateObject())
            {
                if (prop.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
                    return prop.Value.GetString();
                var nested = FindJsonString(prop.Value, propertyName);
                if (!string.IsNullOrWhiteSpace(nested)) return nested;
            }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray())
            {
                var nested = FindJsonString(item, propertyName);
                if (!string.IsNullOrWhiteSpace(nested)) return nested;
            }
        return null;
    }

    async Task<string?> FetchPubChemSmilesAsync(string compound)
    {
        using var client = NewClient("ELB-DockTool-Jarvis/3.0 PubChem");
        string url = "https://pubchem.ncbi.nlm.nih.gov/rest/pug/compound/name/" + Uri.EscapeDataString(compound) + "/property/CanonicalSMILES/JSON";
        using var response = await client.GetAsync(url);
        if (!response.IsSuccessStatusCode) return null;
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("PropertyTable", out var pt) && pt.TryGetProperty("Properties", out var props) && props.GetArrayLength() > 0 && props[0].TryGetProperty("ConnectivitySMILES", out var cs)
            ? cs.GetString()
            : null;
    }

    static bool IsAllowedScientificUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        string host = uri.Host.ToLowerInvariant();
        return ScientificDomains.Any(d => host == d || host.EndsWith("." + d, StringComparison.OrdinalIgnoreCase));
    }

    static string StripHtml(string value)
        => Regex.Replace(value ?? "", "<.*?>", "", RegexOptions.Singleline).Trim();

    static HttpClient NewClient(string userAgent)
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }
}
