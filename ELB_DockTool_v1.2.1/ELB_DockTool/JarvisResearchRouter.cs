using System.Text.RegularExpressions;

namespace ELB_DockTool;

public enum JarvisResearchIntent
{
    None,
    PdbDiscovery,
    PdbEntry,
    PubChem,
    DiseaseTargets,
    DiseaseDefinition,
    Imppat,
    Literature,
    UniProt,
    Bioactivity,
    DrugLabel,
    DrugInteraction,
    Pathway,
    ProteinInteraction,
    ChemicalProteinInteraction,
    PredictedStructure,
    Admet,
    ZincLink
}

public sealed record JarvisResearchRoute(
    JarvisResearchIntent Intent,
    string Entity = "",
    string SecondaryEntity = "",
    string Property = "",
    bool WantsSequence = false,
    bool WantsReceptorOnly = false,
    bool WantsIdentifiers = false,
    string Query = "");

/// <summary>
/// Deterministic, compositional research router. It deliberately does NOT ask an LLM to
/// decide the source. Intent/entity extraction is local so database facts cannot be invented
/// or silently rerouted by a language model. The pattern banks cover normal English, Indian
/// English, common Whisper variants, and common Tanglish conversational particles.
/// </summary>
public static class JarvisResearchRouter
{
    static readonly Dictionary<string, string> CommonAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pub med"] = "pubmed", ["pdb id"] = "pdb", ["pdb ids"] = "pdb", ["p d b"] = "pdb",
        ["u n i p r o t"] = "uniprot", ["uni prot"] = "uniprot", ["ch e m b l"] = "chembl",
        ["open f d a"] = "openfda", ["rx norm"] = "rxnorm", ["alpha fold"] = "alphafold",
        ["string db"] = "string", ["drug bank"] = "drugbank", ["open babel"] = "openbabel",
        ["pdb fixer"] = "pdbfixer", ["auto dock vina"] = "autodock vina", ["vina docking"] = "autodock vina",
        ["glp 1 receptor"] = "glp1r", ["glp-1 receptor"] = "glp1r", ["glp 1r"] = "glp1r",
        ["glp one receptor"] = "glp1r", ["glp one r"] = "glp1r",
        ["cox 2"] = "cox2", ["co x 2"] = "cox2", ["cox ii"] = "cox2", ["egfr kinase"] = "egfr",
        ["epidermal growth factor receptor"] = "egfr", ["insulin receptor"] = "insr",
        ["oral bioavailability"] = "bioavailability", ["drug likeness"] = "drug-like",
        ["molecular mass"] = "molecular weight", ["h bond donor"] = "hydrogen bond donor",
        ["h bond acceptor"] = "hydrogen bond acceptor", ["aa sequence"] = "amino acid sequence",
        ["amino-acid sequence"] = "amino acid sequence", ["binding strength"] = "binding affinity",
        ["binders"] = "inhibitors", ["paper search"] = "literature search",
        ["research papers"] = "papers", ["google scholar"] = "google scholar", ["google scholar search"] = "google scholar", ["high bp"] = "hypertension", ["sugar disease"] = "diabetes"
    };

    static readonly string[] StopWords =
    {
        "what","whats","what's","is","are","does","do","any","the","a","an","of","for","from","about","on","in","to",
        "me","my","you","can","could","would","please","pls","plz","tell","show","give","find","search",
        "look","lookup","need","want","i","we","us","get","fetch","list","all","some","any","with","and",
        "or","details","detail","information","info","related","regarding","regarding","using","use","database",
        "record","entry","data","page","please","enna","enna","epdi","eppadi","eppadiyum","sollu","sollunga",
        "kaatu","kattunga","venum","venumma","venumnga","theva","thevai","iruka","irukku","irukuma","kidaikuma",
        "patthi","pathi","pathi sollu","oda","ku","la","le","ah","aa","pa","bro","sir","madam"
    };

    static readonly string[] ResearchQuestionMarkers =
    {
        "what","what's","which","who","why","how","where","when","tell me","show me","give me","find",
        "search","look up","lookup","list","details","about","function","sequence","structure","property",
        "properties","identifier","identifiers","role","target","targets","receptor","receptors","inhibitor",
        "inhibitors","activity","binding","ic50","ki","kd","admet","drug-like","druglike","pathway","interaction",
        "paper","papers","article","articles","literature","study","studies","publication","publications","journal","journals","scholar","google scholar","citation","citations","reference","references","approved","label","recall","side effect","enna","sollu","sollunga","kudu","kaatu","irukka","irukku","venum","pathi","patthi","latest","recent"
    };

    static readonly string[] CaddTerms =
    {
        "pdb","pdbqt","smiles","inchi","inchikey","ligand","receptor","protein","target","docking","dock",
        "vina","meeko","pdbfixer","rdkit","openbabel","drug likeness","drug-likeness","admet","molecular weight",
        "formula","tpsa","logp","xlogp","h bond","hydrogen bond","rotatable","ic50","ki","kd","binding affinity",
        "structure","uniprot","chembl","pubchem","opentargets","imppat","phytochemical","plant","compound","drug",
        "pathway","ppi","protein-protein","sequence","residue","chain","coxs","egfr","glp1r","insr"
    };

    public static JarvisResearchRoute Analyze(string raw)
    {
        string text = Normalize(raw);
        if (string.IsNullOrWhiteSpace(text)) return new(JarvisResearchIntent.None);

        string pdb = ExtractPdb(text);
        string uni = ExtractUniProt(text);
        string normalized = ApplyAliases(text);
        string lower = normalized.ToLowerInvariant();

        bool wantsSequence = HasAny(lower, "sequence", "amino acid sequence", "fasta", "residues sequence");
        bool wantsIdentifiers = HasAny(lower, "smiles", "inchi", "inchikey", "structural identifier", "structure identifiers");
        bool receptorOnly = HasAny(lower, "receptor", "receptors", "classical receptor", "gpcr", "ion channel", "nuclear receptor", "rtk");

        if (HasAny(lower, "admet", "drug like", "drug-like", "druglikeness", "lipinski", "veber", "ghose", "egan", "gsk", "pfizer") &&
            (HasAny(lower, "smiles", "molecule", "compound", "screen", "check", "calculate", "descriptor", "properties") || LooksLikeSmilesLiteral(text) || LooksLikeNamedAdmetQuestion(text)))
        {
            string admetEntity = ExtractAdmetEntity(text);
            if (!string.IsNullOrWhiteSpace(admetEntity))
                return new(JarvisResearchIntent.Admet, Entity: admetEntity, WantsIdentifiers: wantsIdentifiers, Query: text);
        }

        bool imppatPlantOrPhytochemical = HasAny(lower, "plant", "plants", "herb", "herbs", "phytochemical", "phytochemicals", "secondary metabolite", "secondary metabolites", "medicinal plant", "medicinal plants", "imppat");
        bool imppatDisease = HasAny(lower, "diabetes", "diabetic", "cancer", "neoplasm", "neoplasms", "tumor", "tumour", "hypertension", "hyperglycemia", "hypoglycemia", "obesity", "asthma", "arthritis", "alzheimer", "parkinson") &&
                             HasAny(lower, "plant", "plants", "medicinal", "phytochemical", "phytochemicals", "herb", "herbs") &&
                             HasAny(lower, "find", "search", "show", "list", "give", "tell", "research", "related", "associated", "for", "with", "about", "latest", "known");
        if (imppatPlantOrPhytochemical || imppatDisease)
            return new(JarvisResearchIntent.Imppat, ExtractEntityAfterRelation(text, new[]{"in","from","of","containing","with","for","related to","associated with"}), Query:text);

        if (!string.IsNullOrWhiteSpace(pdb) && HasAny(lower, "what is", "about", "details", "structure", "ligand", "bound", "small molecule", "non polymer", "non-polymer", "chain", "organism", "resolution", "uniprot"))
            return new(JarvisResearchIntent.PdbEntry, pdb, WantsIdentifiers:wantsIdentifiers, Query:text);

        if (
            (HasAny(lower, "disease", "condition", "disorder", "syndrome", "diabetes", "diabetic", "hypertension", "high blood pressure", "cancer", "alzheimer", "parkinson", "arthritis", "asthma", "obesity", "copd") ||
             Regex.IsMatch(lower, @"\b(?:targets?|receptors?|proteins?)\s+(?:for|in|of)\s+[a-z][a-z0-9 .'-]{2,70}\b", RegexOptions.IgnoreCase)) &&
            HasAny(lower, "target", "targets", "receptor", "receptors", "protein", "proteins") &&
            HasAny(lower, ResearchQuestionMarkers))
            return new(JarvisResearchIntent.DiseaseTargets, ExtractDisease(text), WantsReceptorOnly:receptorOnly, Query:text);

        if (LooksLikeDiseaseDefinition(lower))
            return new(JarvisResearchIntent.DiseaseDefinition, ExtractDisease(text), Query:text);

        if (HasAny(lower, "papers", "paper", "articles", "article", "literature", "pubmed", "europe pmc", "google scholar", "scholar", "research papers", "recent studies", "recent study", "latest papers", "latest studies", "latest study", "journal", "journals", "publication", "publications", "citation", "citations", "references") &&
            (HasAny(lower, "find", "search", "show", "list", "give", "tell", "latest", "recent", "irukka", "irukku", "enna", "sollu", "kudu", "pathi", "patthi") || HasAny(lower, "paper", "papers", "study", "studies")))
            return new(JarvisResearchIntent.Literature, CleanResearchQuery(text), Query:text);

        if (!string.IsNullOrWhiteSpace(uni) || HasAny(lower, "uniprot", "protein function", "protein function of", "amino acid sequence", "fasta"))
            return new(JarvisResearchIntent.UniProt, string.IsNullOrWhiteSpace(uni) ? ExtractProteinEntity(text) : uni, WantsSequence:wantsSequence, Query:text);

        if ((HasAny(lower, "ic50", "ki", "kd", "potency", "binding activity", "bioactivity", "bioactivity data",
                     "known inhibitor", "known inhibitors", "inhibitor data", "compound activity", "inhibitors",
                     "binders", "ligands that bind", "drugs that target") &&
             HasAny(lower, "target", "protein", "receptor", "compound", "drug", "inhibitor", "against", "for")) ||
            (HasAny(lower, "inhibitors", "inhibitory", "binding compounds", "active compounds") &&
             HasAny(lower, "egfr", "cox2", "cox2", "glp1r", "protein", "receptor", "kinase", "target")))
            return new(JarvisResearchIntent.Bioactivity, ExtractTargetOrCompound(text), Query:text);

        if (HasAny(lower, "stitch", "chemical protein", "chemical-protein", "chemical protein interaction",
                   "off-target", "off target", "protein targets of", "targets of this drug", "targets of", "target profile", "target profiling") &&
            HasAny(lower, "compound", "drug", "ligand", "chemical", "smiles", "target", "protein"))
            return new(JarvisResearchIntent.ChemicalProteinInteraction, ExtractTargetOrCompound(text), Query:text);

        if (HasAny(lower, "fda", "approved drug", "approved by fda", "fda label", "drug label", "label says", "indication", "adverse events", "adverse effects", "recall", "withdrawn drug"))
            return new(JarvisResearchIntent.DrugLabel, ExtractDrugEntity(text), Query:text);

        if (HasAny(lower, "drug interaction", "drug interactions", "interaction between", "interacts with", "interaction of") ||
            (HasAny(lower, "rxnorm", "rx norm") && HasAny(lower, "interaction", "drug")))
            return new(JarvisResearchIntent.DrugInteraction, ExtractDrugEntity(text), ExtractSecondDrugEntity(text), Query:text);

        if (HasAny(lower, "pathway", "pathways", "kegg", "signal pathway", "signaling pathway") &&
            HasAny(lower, "protein", "gene", "target", "receptor", "drug", "compound", "part of", "in"))
            return new(JarvisResearchIntent.Pathway, ExtractProteinOrGene(text), Query:text);

        if (HasAny(lower, "protein-protein", "protein protein", "ppi", "interaction network", "network of proteins", "partners", "interactors"))
            return new(JarvisResearchIntent.ProteinInteraction, ExtractProteinOrGene(text), Query:text);

        if (HasAny(lower, "alphafold", "alpha fold", "predicted structure", "predicted protein structure", "predicted model", "if there is no pdb", "no experimental structure"))
            return new(JarvisResearchIntent.PredictedStructure, string.IsNullOrWhiteSpace(uni) ? ExtractProteinEntity(text) : uni, Query:text);

        if (HasAny(lower, "zinc database", "zinc compounds", "zinc library", "purchasable compounds", "purchasable compound", "virtual screening library"))
            return new(JarvisResearchIntent.ZincLink, ExtractQuotedOrTrailingEntity(text), Query:text);

        if (wantsIdentifiers || HasAny(lower, "pubchem", "molecular formula", "chemical formula", "molecular weight", "molecular mass", "weight", "mass", "smiles", "canonical smiles", "isomeric smiles", "xlogp", "tpsa", "synonyms", "iupac name", "physical properties", "chemical properties", "physicochemical"))
        {
            string compound = ExtractCompound(text);
            if (!string.IsNullOrWhiteSpace(compound))
                return new(JarvisResearchIntent.PubChem, compound, Property:DetectProperty(lower), WantsIdentifiers:wantsIdentifiers, Query:text);
        }

        if (HasAny(lower, "pdb", "protein structure", "protein structures", "crystal structure", "x-ray structure", "pdb ids", "pdb id", "structure of", "structures of", "structures available", "available structures") &&
            (HasAny(lower, ResearchQuestionMarkers) ||
             HasAny(lower, "ids", "for", "available", "sollu", "sollunga", "kudu", "kaatu", "irukka", "irukku", "enna", "pathi", "patthi")))
            return new(JarvisResearchIntent.PdbDiscovery, ExtractProteinEntity(text), Query:text);

        return new(JarvisResearchIntent.None);
    }

    public static bool ShouldResearch(string raw)
    {
        return Analyze(raw).Intent != JarvisResearchIntent.None;
    }

    static string Normalize(string raw)
    {
        string s = (raw ?? "").Trim()
            .Replace('\u2018','\'').Replace('\u2019','\'')
            .Replace('\u201C','"').Replace('\u201D','"')
            .Replace('\u2013','-').Replace('\u2014','-');
        s = Regex.Replace(s, @"[\r\n\t]+", " ");
        s = Regex.Replace(s, @"\s+", " ");

        // Canonicalize natural-language PDB-ID phrases before routing. The previous
        // alias pass could turn "PDB IDs" into "PDBs", which broke discovery routing.
        s = Regex.Replace(s, @"\bp\s*\.?d\s*\.?b\s+ids?\b", "PDB", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\bpdb\s+ids?\b", "PDB", RegexOptions.IgnoreCase);

        // Conservative normalization for speech/typing variants. Scientific identifiers
        // are never fuzzy-rewritten by edit distance.
        foreach (var kv in CommonAliases)
            s = Regex.Replace(s, $@"(?<![A-Za-z0-9]){Regex.Escape(kv.Key)}(?![A-Za-z0-9])",
                              kv.Value, RegexOptions.IgnoreCase);

        string[] typoPairs =
        {
            "wht=what", "whats=what's", "wich=which", "whcih=which",
            "smille=smile", "smilles=smiles", "smiels=smiles",
            "molcular=molecular", "moleculer=molecular",
            "proteien=protein", "protien=protein", "receptar=receptor",
            "reseach=research", "litreture=literature", "litereture=literature",
            "diabets=diabetes", "diabete=diabetes",
            "hypertenson=hypertension", "hypertention=hypertension",
            "chemb=chembl"
        };
        foreach (string pair in typoPairs)
        {
            var parts = pair.Split('=', 2);
            s = Regex.Replace(s, $@"(?<![A-Za-z0-9]){Regex.Escape(parts[0])}(?![A-Za-z0-9])",
                              parts[1], RegexOptions.IgnoreCase);
        }

        // Keep common Tanglish particles as context words; entity extraction removes
        // them. This handles "metformin oda weight enna", "cox2 pathi pdb id sollu",
        // "diabetes ku targets enna", and "egfr-ku inhibitors irukka".
        s = Regex.Replace(s, @"\s*-\s*(ku|oda|pathi|patthi|la|le|kitta|na|nu)\b",
                          " $1", RegexOptions.IgnoreCase);
        return s.Trim();
    }

    static string ApplyAliases(string s) => Normalize(s);

    static string ExtractPdb(string s)
    {
        var m = Regex.Match(s, @"(?<![A-Za-z0-9])[0-9][A-Za-z0-9]{3}(?![A-Za-z0-9])");
        return m.Success ? m.Value.ToUpperInvariant() : "";
    }

    static string ExtractUniProt(string s)
    {
        var m = Regex.Match(s, @"(?<![A-Za-z0-9])(?:[OPQ][0-9][A-Z0-9]{3}[0-9]|[A-NR-Z][0-9][A-Z0-9]{3}[0-9])(?![A-Za-z0-9])", RegexOptions.IgnoreCase);
        return m.Success ? m.Value.ToUpperInvariant() : "";
    }

    static string ExtractDisease(string s)
    {
        string l = s.ToLowerInvariant();
        if (l.Contains("high blood pressure")) return "hypertension";
        if (l.Contains("diabetic") || l.Contains("diabetes")) return "diabetes";
        foreach (var d in new[]{"hypertension","cancer","alzheimer disease","alzheimer's","parkinson disease","parkinson's","arthritis","asthma","obesity","infection"})
            if (l.Contains(d)) return d;
        var m = Regex.Match(s, @"(?i)(?:disease|condition)\s+(?:called|named)?\s*([A-Za-z][A-Za-z0-9 -]{2,60})");
        return m.Success ? m.Groups[1].Value.Trim() : "";
    }

    static bool LooksLikeDiseaseDefinition(string l)
    {
        bool disease = HasAny(l,"diabetes","diabetic","hypertension","high blood pressure","cancer","alzheimer","parkinson","arthritis","asthma","obesity","infection","disease");
        bool define = HasAny(l,"what is","what are","what's","explain","define","meaning","types of","type of","symptoms","causes","about");
        return disease && define;
    }

    static string ExtractCompound(string s)
    {
        string q = s;
        q = Regex.Replace(q, @"(?i)\b(?:what(?:'s| is)?|what are|tell me|show me|give me|find|search|lookup|look up|please|can you|could you|i need|need|want|give|show|list)\b", " ");
        q = Regex.Replace(q, @"(?i)\b(?:the|molecular|chemical|physical|physicochemical|compound|properties?|property|formula|mass|weight|xlogp|logp|hydrogen|bond|donor|acceptor|rotatable|exact|monoisotopic|polar|surface|area|tpsa|heavy|atom|formal|charge|complexity|isotope|stereo(?:center|centre)?|covalently|bonded|canonical|isomeric|smiles?|inchi|key|iupac|synonyms?|synonym|structural|structure|identifiers?|identifier|of|for|from|in|with|and|or|oda|ku|pathi|patthi|enna)\b", " ");
        q = Regex.Replace(q, @"\s+(?:is|are|does|do|has|have|all|details?|information)\b", " ", RegexOptions.IgnoreCase);
        q = Regex.Replace(q, @"\s+", " ").Trim(' ', '?', '.', ':', '-', '"', '\'');
        q = Regex.Replace(q, @"(?i)'s$", "");
        return q.Trim();
    }


    static bool LooksLikeNamedAdmetQuestion(string s)
    {
        string cleaned = Regex.Replace(Normalize(s), @"(?i)\b(?:is|does|do|can|could|would|this|that|it|the|compound|molecule|drug|drug-like|druglike|druglikeness|admet|lipinski|veber|ghose|egan|gsk|pfizer|please|really|actually|and|or|with|for|of|check|assess|predict|calculate)\b", " ");
        cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim(' ', '?', '.', ':');
        return cleaned.Length >= 2 && cleaned.Any(char.IsLetter);
    }

    static string ExtractAdmetEntity(string s)
    {
        string q = Regex.Replace(s, @"(?i)\b(?:check|calculate|predict|estimate|assess|screen|is|this|compound|molecule|drug-like|druglike|druglikeness|admet|properties?|descriptors?|lipinski|veber|ghose|egan|gsk|pfizer|smiles?|please|can|could|you|for|of|with|and|or|is|it)\b", " ");
        q = Regex.Replace(q, @"\s+", " ").Trim(' ', '?', '.', ':');
        return CleanEntity(q);
    }

    static string ExtractProteinEntity(string s) => ExtractTargetOrCompound(s);
    static string ExtractProteinOrGene(string s) => ExtractTargetOrCompound(s);

    static string ExtractTargetOrCompound(string s)
    {
        string normalized = Normalize(s);
        var candidates = new List<string>();

        string[] patterns =
        {
            @"(?i)\b(?:of|for|about|on|against|from|regarding|with|oda|pathi|patthi|ku)\s+([A-Za-z0-9][A-Za-z0-9 ._-]{1,80})",
            @"(?i)\b(?:target|targets|protein|proteins|receptor|receptors|gene|genes|compound|compounds|drug|drugs)\s+(?:called|named)?\s*([A-Za-z0-9][A-Za-z0-9 ._-]{1,80})",
        };
        foreach (string pattern in patterns)
        {
            foreach (Match m in Regex.Matches(normalized, pattern))
            {
                string value = CleanEntity(m.Groups[1].Value);
                if (LooksUsableEntity(value)) candidates.Add(value);
            }
        }

        string[] scientificTokens = Regex.Matches(normalized,
                @"(?<![A-Za-z0-9])(?:GLP[- ]?1R|GLP[- ]?1|COX[- ]?2|EGFR|INSR|VEGFR2|CDK4|CDK6|TP53|AKT1|BRAF|KRAS|PIK3CA|ABL1|JAK2|mTOR|CYP3A4)(?![A-Za-z0-9])",
                RegexOptions.IgnoreCase)
            .Cast<Match>().Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (scientificTokens.Length > 0) return CleanEntity(scientificTokens[0]);

        if (candidates.Count > 0)
            return candidates.OrderByDescending(ScientificEntityScore).First();

        return ExtractQuotedOrTrailingEntity(normalized);
    }

    static bool LooksUsableEntity(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 80) return false;
        string l = value.ToLowerInvariant();
        if (StopWords.Any(w => l.Equals(w, StringComparison.OrdinalIgnoreCase))) return false;
        return value.Any(char.IsLetterOrDigit);
    }

    static int ScientificEntityScore(string value)
    {
        string l = value.ToLowerInvariant();
        int score = value.Length <= 30 ? 2 : 0;
        if (Regex.IsMatch(value, @"^[A-Za-z0-9-]{2,20}$")) score += 3;
        if (l.Contains("what") || l.Contains("which") || l.Contains("tell me")) score -= 5;
        return score;
    }

    static string ExtractDrugEntity(string s)
    {
        string normalized = Normalize(s);

        // Interaction grammar: capture the medicine before "interaction", not the
        // surrounding question words.
        foreach (string pattern in new[]
        {
            @"(?i)\b(?:does|can|could|would)\s+([A-Za-z][A-Za-z0-9 .'-]{1,50})\s+(?:have|has|have any|has any)\s+(?:a\s+)?(?:drug\s+)?interaction(?:s)?\s+with\s+([A-Za-z][A-Za-z0-9 .'-]{1,50})",
            @"(?i)\b([A-Za-z][A-Za-z0-9 .'-]{1,50})\s+(?:interact|interacts|interaction)\s+with\s+([A-Za-z][A-Za-z0-9 .'-]{1,50})",
            @"(?i)\b(?:drug\s+)?interaction(?:s)?\s+(?:between|of)\s+([A-Za-z][A-Za-z0-9 .'-]{1,50})\s+and\s+([A-Za-z][A-Za-z0-9 .'-]{1,50})"
        })
        {
            Match m = Regex.Match(normalized, pattern);
            if (m.Success)
            {
                string first = CleanEntity(m.Groups[1].Value);
                if (LooksUsableEntity(first)) return first;
            }
        }

        // FDA approval/label grammar: extract the medicine itself, not the words
        // following "FDA approved".
        var fda = Regex.Match(normalized,
            @"(?i)\b(?:is|was|has)\s+([A-Za-z][A-Za-z0-9 .'-]{1,60}?)\s+(?:fda\s+)?approved\b");
        if (fda.Success)
        {
            string value = CleanEntity(fda.Groups[1].Value);
            if (LooksUsableEntity(value)) return value;
        }

        foreach (string pattern in new[]
        {
            @"(?i)\b(?:drug|medicine|label|approval|approved|interaction|interactions)\s+(?:of\s+|for\s+|with\s+)?([A-Za-z][A-Za-z0-9 .'-]{1,60})",
            @"(?i)\b(?:fda|rxnorm)\s+(?:for\s+|of\s+)?([A-Za-z][A-Za-z0-9 .'-]{1,60})"
        })
        {
            Match m = Regex.Match(normalized, pattern);
            if (m.Success)
            {
                string value = CleanEntity(m.Groups[1].Value);
                if (LooksUsableEntity(value)) return value;
            }
        }
        return ExtractQuotedOrTrailingEntity(normalized);
    }

    static string ExtractSecondDrugEntity(string s)
    {
        string normalized = Normalize(s);

        foreach (string pattern in new[]
        {
            @"(?i)\b(?:does|can|could|would)\s+[A-Za-z][A-Za-z0-9 .'-]{1,50}\s+(?:have|has|have any|has any)\s+(?:a\s+)?(?:drug\s+)?interaction(?:s)?\s+with\s+([A-Za-z][A-Za-z0-9 .'-]{1,50})",
            @"(?i)\b[A-Za-z][A-Za-z0-9 .'-]{1,50}\s+(?:interact|interacts|interaction)\s+with\s+([A-Za-z][A-Za-z0-9 .'-]{1,50})",
            @"(?i)\b(?:drug\s+)?interaction(?:s)?\s+(?:between|of)\s+[A-Za-z][A-Za-z0-9 .'-]{1,50}\s+and\s+([A-Za-z][A-Za-z0-9 .'-]{1,50})"
        })
        {
            Match m = Regex.Match(normalized, pattern);
            if (m.Success) return CleanEntity(m.Groups[1].Value);
        }
        return "";
    }

    static string ExtractQuotedOrTrailingEntity(string s)
    {
        var q = Regex.Match(s, "[\"']([^\"']+)[\"']");
        if (q.Success) return CleanEntity(q.Groups[1].Value);

        string x = Regex.Replace(s, @"(?i)\b(?:what|whats|what's|which|is|are|the|please|can|could|you|tell|show|give|find|search|look up|lookup|about|for|of|with|related|to|and|or|my|me|this|that|check|calculate|predict|estimate|how|does|do|will|would|enna|epdi|eppadi|sollu|sollunga|oda|pathi|patthi|ku|la|le|kitta|venum|venumma)\b", " ");
        return CleanEntity(x);
    }

    static string ExtractEntityAfterRelation(string s, string[] relations)
    {
        string normalized = Normalize(s);
        foreach (var r in relations.OrderByDescending(x => x.Length))
        {
            var m = Regex.Match(normalized, $@"(?i)\b{Regex.Escape(r)}\s+(.+)$");
            if (m.Success)
            {
                string value = CleanEntity(m.Groups[1].Value);
                if (LooksUsableEntity(value)) return value;
            }
        }
        return ExtractQuotedOrTrailingEntity(normalized);
    }

    static string CleanResearchQuery(string s)
    {
        string q = Regex.Replace(Normalize(s), @"(?i)\b(?:find|search|show|list|give me|tell me|papers?|articles?|literature|research|studies?)\b", " ");
        return Regex.Replace(q, @"\s+", " ").Trim(' ', '?', '.', ':');
    }

    static string CleanEntity(string value)
    {
        string s = Regex.Replace(value ?? "", @"\s+", " ").Trim(' ', '?', '.', ',', ':', ';', '-', '"', '\'');
        s = Regex.Replace(s, @"(?i)^\s*(?:the|a|an)\s+", "");
        s = Regex.Replace(s, @"(?i)\s+(?:please|patthi|pathi|oda|ku|venum|venumma|theva|enna|ennaa|irukka|irukku)$", "");
        s = Regex.Replace(s, @"(?i)\s+(?:with|having|that has|which has|showing)\s+(?:ic50|ki|kd|potency|activity|bioactivity).*$", "");
        s = Regex.Replace(s, @"(?i)\s+(?:for|with)\s+(?:pdb|structure|structures|pdb ids?|pdb id).*$", "");
        s = Regex.Replace(s, @"(?i)\s+(?:and|&)\s*(?:is|are)\s+(?:it|this)\s+(?:drug[- ]?like|approved).*$", "");
        return s.Trim();
    }

    static string DetectProperty(string l)
    {
        if (HasAny(l,"smiles","canonical smiles","isomeric smiles")) return "smiles";
        if (l.Contains("inchikey")) return "inchikey";
        if (l.Contains("inchi")) return "inchi";
        if (HasAny(l,"molecular formula","chemical formula")) return "formula";
        if (HasAny(l,"molecular weight","molecular mass")) return "molecular_weight";
        if (HasAny(l,"xlogp","logp")) return "xlogp";
        if (l.Contains("tpsa")) return "tpsa";
        if (HasAny(l,"hydrogen bond donor","h bond donor","hbd")) return "hbd";
        if (HasAny(l,"hydrogen bond acceptor","h bond acceptor","hba")) return "hba";
        if (l.Contains("rotatable")) return "rotatable";
        if (HasAny(l,"synonym","synonyms")) return "synonyms";
        if (HasAny(l,"iupac","systematic name")) return "iupac";
        return "full";
    }

    static bool LooksLikeSmilesLiteral(string s) => Regex.IsMatch(s, @"(?:^|\s)(?:C|N|O|S|P|Cl|Br|F|\[|c|n|o|s)[A-Za-z0-9@+\-\[\]\(\)=#$%\\/.]{5,}", RegexOptions.IgnoreCase);

    static bool HasAny(string text, params string[] terms)
    {
        foreach (var t in terms)
            if (!string.IsNullOrWhiteSpace(t) && text.Contains(t, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

}
