using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace ELB_DockTool;

public sealed class JarvisLiveResearchService
{
    readonly Func<string>? pythonResolver;
    readonly string researchRoot;
    static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(25)
    };
    static readonly SemaphoreSlim ApiGate = new(1, 1);
    static readonly ConcurrentDictionary<string, (DateTimeOffset At, string Value)> Cache = new(StringComparer.Ordinal);

    public JarvisLiveResearchService(Func<string>? pythonResolver = null)
    {
        this.pythonResolver = pythonResolver;
        researchRoot = Path.Combine(AppContext.BaseDirectory, "JARVIS", "Research");
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("ELB-DockTool-Jarvis/4.0 (+CADD research assistant)");
    }

    public async Task<(bool Handled, string Answer)> TryResearchAsync(JarvisResearchRoute route, string rawQuestion)
    {
        try
        {
            return route.Intent switch
            {
                JarvisResearchIntent.UniProt => (true, await ResearchUniProtAsync(route).ConfigureAwait(false)),
                JarvisResearchIntent.Bioactivity => (true, await ResearchChEMBLAsync(route).ConfigureAwait(false)),
                JarvisResearchIntent.DrugLabel => (true, await ResearchOpenFdaAsync(route).ConfigureAwait(false)),
                JarvisResearchIntent.DrugInteraction => (true, await ResearchRxNormAsync(route).ConfigureAwait(false)),
                JarvisResearchIntent.Pathway => (true, await ResearchKeggAsync(route).ConfigureAwait(false)),
                JarvisResearchIntent.ProteinInteraction => (true, await ResearchStringAsync(route).ConfigureAwait(false)),
                JarvisResearchIntent.ChemicalProteinInteraction => (true, await ResearchStitchAsync(route).ConfigureAwait(false)),
                JarvisResearchIntent.PredictedStructure => (true, await ResearchAlphaFoldAsync(route).ConfigureAwait(false)),
                JarvisResearchIntent.Admet => (true, await ResearchPaDELAsync(route, rawQuestion).ConfigureAwait(false)),
                JarvisResearchIntent.ZincLink => (true, BuildZincLink(route)),
                _ => (false, "")
            };
        }
        catch (Exception ex)
        {
            string detail = ex.Message.Trim();
            if (detail.Length > 280) detail = detail[..280] + "…";
            return (true, $"I could not complete the live research lookup. **Source route:** {route.Intent}. **Reason:** {detail}\n\nNo identifiers or numeric values were guessed.");
        }
    }

    async Task<string> ResearchUniProtAsync(JarvisResearchRoute route)
    {
        string entity = route.Entity.Trim();
        if (string.IsNullOrWhiteSpace(entity)) return "Please provide a UniProt accession, gene/protein name, or target symbol.";

        if (LooksLikeUniProtAccession(entity))
        {
            string accession = entity.ToUpperInvariant();
            string entryUrl = $"https://www.uniprot.org/uniprotkb/{Uri.EscapeDataString(accession)}";
            string jsonUrl = $"https://rest.uniprot.org/uniprotkb/{Uri.EscapeDataString(accession)}.json";

            // Sequence requests use the dedicated FASTA endpoint first. This avoids
            // making a metadata JSON request just to answer a sequence question and
            // fixes the observed HTTP 400 path on P06213.
            if (route.WantsSequence)
            {
                string fastaUrl = $"https://rest.uniprot.org/uniprotkb/{Uri.EscapeDataString(accession)}.fasta";
                string fasta = await GetStringAsync(fastaUrl);
                string seq = string.Concat(fasta.Split('\n').Skip(1).Select(x => x.Trim()));
                if (seq.Length == 0)
                    return $"UniProt returned no sequence for **{accession}**.\n\n**Source:** UniProt\n[Open UniProt record]({entryUrl})\n[Direct FASTA API]({fastaUrl})";

                // Metadata is useful but not required for a sequence answer. Retrieve it
                // only after FASTA succeeds, and tolerate a metadata failure.
                string name = "";
                string organism = "";
                try
                {
                    JsonDocument doc = await GetJsonAsync(jsonUrl);
                    JsonElement r = doc.RootElement;
                    name = GetString(r, "proteinDescription/recommendedName/fullName/value") ?? "";
                    organism = GetString(r, "organism/scientificName") ?? "";
                }
                catch { }

                return $"### UniProt {accession}\n\n**Protein:** {(string.IsNullOrWhiteSpace(name) ? "UniProt entry" : name)}\n\n**Organism:** {(string.IsNullOrWhiteSpace(organism) ? "Not retrieved" : organism)}\n\n**Sequence length:** {seq.Length} aa\n\n**FASTA:**\n```text\n{fasta.Trim()}\n```\n\n**Source:** UniProt\n[Open UniProt record]({entryUrl})\n\n[Direct FASTA API]({fastaUrl})";
            }

            JsonDocument docMeta = await GetJsonAsync(jsonUrl);
            JsonElement rMeta = docMeta.RootElement;
            string nameMeta = GetString(rMeta, "proteinDescription/recommendedName/fullName/value") ?? "";
            string organismMeta = GetString(rMeta, "organism/scientificName") ?? "";
            string function = FindCommentText(rMeta, "FUNCTION");
            return $"### UniProt {accession}\n\n**Protein:** {nameMeta}\n\n**Organism:** {organismMeta}\n\n**Function:** {FirstSentence(function, "UniProt did not provide a function comment in the returned entry.")}\n\n**Source:** UniProt\n[Open UniProt record]({entryUrl})\n\n[REST JSON]({jsonUrl})";
        }

        string q = BuildUniProtSearch(entity);
        string searchUrl = "https://rest.uniprot.org/uniprotkb/search?query=" + Uri.EscapeDataString(q) + "&format=json&size=6&fields=accession,id,protein_name,gene_names,organism_name,cc_function";
        JsonDocument search = await GetJsonAsync(searchUrl);
        var rows = search.RootElement.TryGetProperty("results", out var arr) && arr.ValueKind == JsonValueKind.Array ? arr.EnumerateArray().ToList() : new List<JsonElement>();
        if (rows.Count == 0) return $"UniProt returned no entries for **{entity}**.\n\n**Source:** UniProt\n[Search directly]({searchUrl})";
        var sb = new StringBuilder($"### UniProt matches for {entity}\n\n");
        foreach (var row in rows.Take(6))
        {
            string a = GetString(row, "primaryAccession") ?? "";
            string pn = GetString(row, "proteinDescription/recommendedName/fullName/value") ?? GetString(row, "uniProtkbId") ?? "Protein";
            string org = GetString(row, "organism/scientificName") ?? "";
            string url = $"https://www.uniprot.org/uniprotkb/{a}";
            sb.AppendLine($"- **{a}** — {pn}{(org.Length > 0 ? $" ({org})" : "")}");
            sb.AppendLine($"  [UniProt record]({url})");
        }
        sb.AppendLine($"\n**Source:** UniProt\n[REST search]({searchUrl})");
        return sb.ToString().Trim();
    }

    async Task<string> ResearchChEMBLAsync(JarvisResearchRoute route)
    {
        string entity = route.Entity.Trim();
        if (string.IsNullOrWhiteSpace(entity))
            return "Please provide a target, receptor, protein, compound, or inhibitor name.";

        string searchUrl = "https://www.ebi.ac.uk/chembl/api/data/target/search.json?q=" +
                           Uri.EscapeDataString(entity) + "&limit=20";

        JsonDocument search = await GetJsonAsync(searchUrl);
        JsonElement targets = search.RootElement.TryGetProperty("targets", out var t) ? t : default;
        if (targets.ValueKind != JsonValueKind.Array || targets.GetArrayLength() == 0)
            return $"ChEMBL returned no target matches for **{entity}**.\n\n**Source:** ChEMBL\n[Search ChEMBL]({searchUrl})";

        var targetRows = targets.EnumerateArray()
            .Select(target => new
            {
                Id = GetString(target, "target_chembl_id") ?? "",
                Name = GetString(target, "pref_name") ?? GetString(target, "target_type") ?? "Target",
                Type = GetString(target, "target_type") ?? ""
            })
            .Where(x => !string.IsNullOrWhiteSpace(x.Id))
            .OrderByDescending(x =>
                string.Equals(x.Name, entity, StringComparison.OrdinalIgnoreCase) ? 100 :
                x.Name.Contains(entity, StringComparison.OrdinalIgnoreCase) ? 50 : 0)
            .Take(5)
            .ToList();

        var sb = new StringBuilder($"### ChEMBL inhibitors / bioactivity for {entity}\n\n");
        int shown = 0;

        foreach (var target in targetRows)
        {
            string activityUrl = "https://www.ebi.ac.uk/chembl/api/data/activity.json?target_chembl_id=" +
                                 Uri.EscapeDataString(target.Id) +
                                 "&standard_type=IC50&limit=25";

            JsonDocument activity;
            try { activity = await GetJsonAsync(activityUrl); }
            catch { continue; }

            if (!activity.RootElement.TryGetProperty("activities", out var acts) ||
                acts.ValueKind != JsonValueKind.Array)
                continue;

            var candidates = acts.EnumerateArray()
                .Where(x => string.Equals(GetString(x, "standard_type"), "IC50", StringComparison.OrdinalIgnoreCase))
                .Where(x => !string.IsNullOrWhiteSpace(GetString(x, "standard_value")))
                .Take(12)
                .ToList();

            if (candidates.Count == 0) continue;

            sb.AppendLine($"**{target.Id} — {target.Name}**");
            foreach (var a in candidates)
            {
                string value = GetString(a, "standard_value") ?? "";
                string units = GetString(a, "standard_units") ?? "";
                string relation = GetString(a, "standard_relation") ?? "";
                string mol = GetString(a, "molecule_chembl_id") ?? "";
                string smi = GetString(a, "canonical_smiles") ?? "";
                string docId = GetString(a, "document_chembl_id") ?? "";

                sb.Append($"- **IC50:** {(relation.Length > 0 ? relation : "=")} {value}{units}");
                if (mol.Length > 0) sb.Append($" — **{mol}**");
                if (smi.Length > 0) sb.Append($" — `{smi}`");
                if (docId.Length > 0) sb.Append($" — [ChEMBL document](https://www.ebi.ac.uk/chembl/explore/document/{Uri.EscapeDataString(docId)})");
                sb.AppendLine();
            }

            sb.AppendLine($"[Live ChEMBL IC50 query]({activityUrl})\n");
            shown++;
        }

        if (shown == 0)
        {
            string bindingDb = await ResearchBindingDbFallbackAsync(entity).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(bindingDb)) return bindingDb;

            return $"ChEMBL found target candidates for **{entity}**, but no IC50 records were returned by the selected target queries.\n\n**Source:** ChEMBL\n[Target search]({searchUrl})";
        }

        sb.AppendLine("**Source:** ChEMBL REST API");
        sb.AppendLine($"[Target search]({searchUrl})");
        return sb.ToString().Trim();
    }

    async Task<string> ResearchBindingDbFallbackAsync(string entity)
    {
        string accession = LooksLikeUniProtAccession(entity) ? entity.ToUpperInvariant() : "";
        if (accession.Length == 0)
        {
            try { accession = await LookupUniProtAccessionAsync(entity).ConfigureAwait(false); }
            catch { accession = ""; }
        }
        if (string.IsNullOrWhiteSpace(accession)) return "";

        string url = "https://bindingdb.org/rest/getLigandsByUniprots?uniprot=" +
                     Uri.EscapeDataString(accession) + "&cutoff=10000&response=application/json";
        try
        {
            string body = await GetStringAsync(url).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body) || body.Trim() == "[]") return "";

            using var doc = JsonDocument.Parse(body);
            var records = new List<JsonElement>();
            CollectArrayObjects(doc.RootElement, records, 0);
            if (records.Count == 0)
                return $"ChEMBL returned no requested affinity records. BindingDB was queried live for **{accession}**, but its response did not expose parseable measurement rows in the returned JSON.\n\n**Source:** BindingDB\n[Live BindingDB API query]({url})";

            var sb = new StringBuilder($"### BindingDB fallback for {accession}\n\n");
            int shown = 0;
            foreach (var row in records)
            {
                string type = FirstNonEmpty(row, "affinityType", "affinity_type", "measurementType", "ki_type", "IC50");
                string value = FirstNonEmpty(row, "affinityValue", "affinity_value", "measurementValue", "ki", "ic50", "kd");
                string ligand = FirstNonEmpty(row, "ligand", "ligandName", "monomerName", "monomerid", "monomerID");
                string smi = FirstNonEmpty(row, "smiles", "SMILES", "smilesString");
                if (type.Length == 0 && value.Length == 0 && ligand.Length == 0 && smi.Length == 0) continue;
                sb.Append("- ");
                if (type.Length > 0) sb.Append($"**{type}**");
                if (value.Length > 0) sb.Append($": {value}");
                if (ligand.Length > 0) sb.Append($" — {ligand}");
                if (smi.Length > 0) sb.Append($" — `{smi}`");
                sb.AppendLine();
                if (++shown >= 8) break;
            }
            if (shown == 0)
                return $"BindingDB was queried live for **{accession}**, but no parseable affinity rows were returned.\n\n**Source:** BindingDB\n[Live BindingDB API query]({url})";
            sb.AppendLine($"\n**Source:** BindingDB REST API\n[Live query]({url})");
            return sb.ToString().Trim();
        }
        catch
        {
            return "";
        }
    }

    static void CollectArrayObjects(JsonElement element, List<JsonElement> output, int depth)
    {
        if (depth > 4) return;
        if (element.ValueKind == JsonValueKind.Object)
        {
            bool measurementLike = element.EnumerateObject().Any(p =>
                p.Name.Contains("affinity", StringComparison.OrdinalIgnoreCase) ||
                p.Name.Contains("ki", StringComparison.OrdinalIgnoreCase) ||
                p.Name.Contains("ic50", StringComparison.OrdinalIgnoreCase) ||
                p.Name.Contains("kd", StringComparison.OrdinalIgnoreCase) ||
                p.Name.Contains("smiles", StringComparison.OrdinalIgnoreCase));
            if (measurementLike) output.Add(element);
            foreach (var p in element.EnumerateObject())
                if (p.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
                    CollectArrayObjects(p.Value, output, depth + 1);
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                CollectArrayObjects(item, output, depth + 1);
        }
    }

    static string FirstNonEmpty(JsonElement root, params string[] keys)
    {
        foreach (string key in keys)
        {
            string? value = GetString(root, key);
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        }
        return "";
    }

    async Task<string> ResearchOpenFdaAsync(JarvisResearchRoute route)
    {
        string drug = route.Entity.Trim();
        if (string.IsNullOrWhiteSpace(drug)) return "Please provide the drug/medicine name.";

        string escaped = drug.Replace("\"", "\\\"");
        bool asksApproval = route.Query.Contains("approved", StringComparison.OrdinalIgnoreCase) ||
                            route.Query.Contains("fda approval", StringComparison.OrdinalIgnoreCase);

        // FDA label endpoint is the primary source for label content.
        string labelQuery = $"openfda.generic_name:\"{escaped}\" OR openfda.brand_name:\"{escaped}\"";
        string labelUrl = "https://api.fda.gov/drug/label.json?search=" + Uri.EscapeDataString(labelQuery) + "&limit=5";

        JsonDocument? labelDoc = null;
        try { labelDoc = await GetJsonAsync(labelUrl); } catch { }

        // Drugs@FDA is a separate approval/application dataset. The old implementation
        // treated a 404 from one query as a total failure; instead, try a few valid
        // searchable FDA fields and fall back cleanly to label evidence.
        if (asksApproval)
        {
            foreach (string approvalField in new[]
            {
                $"openfda.generic_name:\"{escaped}\"",
                $"openfda.brand_name:\"{escaped}\"",
                $"products.active_ingredients.name:\"{escaped}\""
            })
            {
                string approvalUrl = "https://api.fda.gov/drug/drugsfda.json?search=" +
                                     Uri.EscapeDataString(approvalField) + "&limit=5";
                try
                {
                    JsonDocument approvalDoc = await GetJsonAsync(approvalUrl);
                    if (approvalDoc.RootElement.TryGetProperty("results", out var approvals) &&
                        approvals.ValueKind == JsonValueKind.Array && approvals.GetArrayLength() > 0)
                    {
                        var sbApproval = new StringBuilder($"### FDA approval records for {drug}\n\n");
                        foreach (var a in approvals.EnumerateArray().Take(5))
                        {
                            string sponsor = GetString(a, "sponsor_name") ?? "";
                            string app = GetString(a, "application_number") ?? "";
                            string product = GetString(a, "products/0/brand_name") ?? "";
                            sbApproval.AppendLine($"- **{(product.Length > 0 ? product : drug)}**{(app.Length > 0 ? $" — application {app}" : "")}{(sponsor.Length > 0 ? $" — sponsor {sponsor}" : "")}");
                        }
                        sbApproval.AppendLine($"\n**Source:** U.S. FDA Drugs@FDA (openFDA)");
                        sbApproval.AppendLine($"[Live Drugs@FDA query]({approvalUrl})");

                        if (labelDoc != null &&
                            labelDoc.RootElement.TryGetProperty("results", out var labels) &&
                            labels.ValueKind == JsonValueKind.Array && labels.GetArrayLength() > 0)
                        {
                            AppendLabelSummary(sbApproval, labels);
                            sbApproval.AppendLine($"[FDA labeling query]({labelUrl})");
                        }
                        return sbApproval.ToString().Trim();
                    }
                }
                catch { }
            }
        }

        if (labelDoc == null)
            return $"I could not retrieve a live FDA label for **{drug}**. No label or approval claim was guessed.\n\n**Source:** U.S. FDA openFDA\n[Search drug labels]({labelUrl})";

        if (!labelDoc.RootElement.TryGetProperty("results", out var results) ||
            results.ValueKind != JsonValueKind.Array || results.GetArrayLength() == 0)
            return $"openFDA returned no drug-label records for **{drug}**.\n\n**Source:** openFDA\n[Search openFDA]({labelUrl})";

        var sb = new StringBuilder($"### openFDA label results for {drug}\n\n");
        AppendLabelSummary(sb, results);
        sb.AppendLine("**Source:** U.S. FDA openFDA");
        sb.AppendLine($"[Live FDA label query]({labelUrl})");
        return sb.ToString().Trim();
    }

    static void AppendLabelSummary(StringBuilder sb, JsonElement results)
    {
        foreach (var r in results.EnumerateArray().Take(3))
        {
            string brand = GetArrayFirst(r, "openfda/brand_name") ?? "";
            string generic = GetArrayFirst(r, "openfda/generic_name") ?? "";
            string manufacturer = GetArrayFirst(r, "openfda/manufacturer_name") ?? "";
            string indication = GetArrayFirst(r, "indications_and_usage") ?? GetArrayFirst(r, "purpose") ?? "";
            string warnings = GetArrayFirst(r, "warnings") ?? "";
            string interactions = GetArrayFirst(r, "drug_interactions") ?? "";
            string setId = GetString(r, "set_id") ?? "";
            string record = setId.Length > 0
                ? $"https://dailymed.nlm.nih.gov/dailymed/drugInfo.cfm?setid={Uri.EscapeDataString(setId)}"
                : "";

            sb.AppendLine($"**{generic}{(brand.Length > 0 ? $" / {brand}" : "")}**");
            if (manufacturer.Length > 0) sb.AppendLine($"Manufacturer: {manufacturer}");
            if (indication.Length > 0) sb.AppendLine($"Indication/purpose: {FirstSentence(indication, indication)}");
            if (warnings.Length > 0) sb.AppendLine($"Warnings: {FirstSentence(warnings, warnings)}");
            if (interactions.Length > 0) sb.AppendLine($"Drug interactions: {FirstSentence(interactions, interactions)}");
            if (record.Length > 0) sb.AppendLine($"[Direct DailyMed label]({record})");
            sb.AppendLine();
        }
    }

    async Task<string> ResearchRxNormAsync(JarvisResearchRoute route)
    {
        string drug1 = route.Entity.Trim();
        string drug2 = route.SecondaryEntity.Trim();
        if (string.IsNullOrWhiteSpace(drug1))
            return "Please provide the medicine or drug name.";

        // RxNav's drug-drug interaction feature was discontinued in January 2024.
        // Keep RxNorm only for concept normalization, then use current FDA labeling
        // as the live interaction evidence source.
        string rxcuiUrl = "https://rxnav.nlm.nih.gov/REST/rxcui.json?name=" + Uri.EscapeDataString(drug1) + "&search=9";
        JsonDocument rxcui = await GetJsonAsync(rxcuiUrl);
        var ids = rxcui.RootElement.TryGetProperty("idGroup", out var ig) &&
                  ig.TryGetProperty("rxnormId", out var ia) && ia.ValueKind == JsonValueKind.Array
            ? ia.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList()
            : new List<string>();

        if (ids.Count == 0)
            return $"RxNorm could not resolve **{drug1}**.\n\n**Source:** RxNorm\n[RxNorm search]({rxcuiUrl})";

        if (string.IsNullOrWhiteSpace(drug2))
        {
            string infoUrl = "https://rxnav.nlm.nih.gov/REST/rxcui/" + Uri.EscapeDataString(ids[0]) + "/allProperties.json?prop=all";
            return $"### RxNorm concept — {drug1}\n\n**RxCUI:** {ids[0]}\n\nRxNorm resolved the medicine. For interaction questions, JARVIS uses current drug-label data because RxNav's interaction service is no longer active.\n\n**Source:** RxNorm / RxNav\n[RxNorm concept]({infoUrl})";
        }

        string rxcui2Url = "https://rxnav.nlm.nih.gov/REST/rxcui.json?name=" + Uri.EscapeDataString(drug2) + "&search=9";
        JsonDocument rxcui2 = await GetJsonAsync(rxcui2Url);
        string id2 = rxcui2.RootElement.TryGetProperty("idGroup", out var ig2) &&
                     ig2.TryGetProperty("rxnormId", out var ia2) && ia2.ValueKind == JsonValueKind.Array
            ? ia2.EnumerateArray().Select(x => x.GetString() ?? "").FirstOrDefault(x => x.Length > 0) ?? ""
            : "";

        if (string.IsNullOrWhiteSpace(id2))
            return $"RxNorm resolved **{drug1}** but not **{drug2}**.\n\n**Source:** RxNorm\n[First drug]({rxcuiUrl})\n[Second drug]({rxcui2Url})";

        string escapedDrug1 = drug1.Replace("\"", "\\\"");
        string labelQuery = $"openfda.generic_name:\"{escapedDrug1}\"";
        string labelUrl = "https://api.fda.gov/drug/label.json?search=" + Uri.EscapeDataString(labelQuery) + "&limit=5";

        try
        {
            JsonDocument labels = await GetJsonAsync(labelUrl);
            if (labels.RootElement.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
            {
                var sb = new StringBuilder($"### Drug interaction evidence — {drug1} + {drug2}\n\n");
                bool mention = false;

                foreach (var label in results.EnumerateArray().Take(5))
                {
                    string generic = GetArrayFirst(label, "openfda/generic_name") ?? drug1;
                    string brand = GetArrayFirst(label, "openfda/brand_name") ?? "";
                    string interactions = GetArrayFirst(label, "drug_interactions") ?? "";

                    if (interactions.IndexOf(drug2, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        mention = true;
                        string excerpt = FirstSentence(interactions, interactions);
                        sb.AppendLine($"- **{generic}{(brand.Length > 0 ? $" / {brand}" : "")}:** the FDA label's drug-interactions section mentions **{drug2}**.");
                        sb.AppendLine($"  Label text: {excerpt}");
                    }
                }

                if (!mention)
                {
                    sb.AppendLine($"No mention of **{drug2}** was found in the first {Math.Min(5, results.GetArrayLength())} live FDA labels returned for **{drug1}**.");
                    sb.AppendLine("This is not proof that no interaction exists; it only means the searched FDA-label records did not contain the queried drug name in their interaction section.");
                }

                sb.AppendLine($"\n**RxNorm:** {drug1} → {ids[0]}; {drug2} → {id2}");
                sb.AppendLine($"**Source:** U.S. FDA openFDA drug labeling + RxNorm");
                sb.AppendLine($"[FDA label query]({labelUrl})");
                sb.AppendLine($"[RxNorm first drug]({rxcuiUrl})");
                sb.AppendLine($"[RxNorm second drug]({rxcui2Url})");
                return sb.ToString().Trim();
            }
        }
        catch { }

        return $"I could resolve **{drug1}** (RxCUI {ids[0]}) and **{drug2}** (RxCUI {id2}), but the live FDA label lookup did not return usable records. I will not infer an interaction from the missing response.\n\n**Source:** RxNorm + openFDA\n[FDA label search]({labelUrl})";
    }

    async Task<string> ResearchKeggAsync(JarvisResearchRoute route)
    {
        string entity = route.Entity.Trim();
        if (string.IsNullOrWhiteSpace(entity)) return "Please provide a gene, protein, drug, or compound name.";
        string findUrl = "https://rest.kegg.jp/find/hsa/" + Uri.EscapeDataString(entity);
        string found = await GetStringAsync(findUrl);
        var entries = found.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(5).ToList();
        if (entries.Count == 0) return $"KEGG returned no human gene matches for **{entity}**.\n\n**Source:** KEGG\n[Live search]({findUrl})";
        var sb = new StringBuilder($"### KEGG pathway context for {entity}\n\n");
        foreach (var line in entries)
        {
            string id = line.Split('\t')[0].Trim();
            if (!id.StartsWith("hsa:", StringComparison.OrdinalIgnoreCase)) continue;
            string getUrl = "https://rest.kegg.jp/get/" + Uri.EscapeDataString(id);
            string entry = await GetStringAsync(getUrl);
            var pathways = entry.Split('\n').SkipWhile(x => !x.StartsWith("PATHWAY", StringComparison.Ordinal)).Skip(1).TakeWhile(x => x.StartsWith("       ")).Select(x => x.Trim()).Where(x => x.Length > 0).Take(8).ToList();
            sb.AppendLine($"**{id}**");
            if (pathways.Count == 0) sb.AppendLine("- No pathway lines returned in the KEGG gene entry.");
            else foreach (var p in pathways) sb.AppendLine("- " + p);
            sb.AppendLine($"[KEGG entry]({getUrl})\n");
        }
        sb.AppendLine($"**Source:** KEGG REST API\n[KEGG live search]({findUrl})");
        return sb.ToString().Trim();
    }

    async Task<string> ResearchStringAsync(JarvisResearchRoute route)
    {
        string entity = route.Entity.Trim();
        if (string.IsNullOrWhiteSpace(entity)) return "Please provide a gene/protein identifier or target symbol.";
        string mapUrl = "https://string-db.org/api/json/get_string_ids?identifiers=" + Uri.EscapeDataString(entity) + "&species=9606&caller_identity=ELB_DockTool";
        JsonDocument map = await GetJsonAsync(mapUrl);
        if (map.RootElement.ValueKind != JsonValueKind.Array || map.RootElement.GetArrayLength() == 0)
            return $"STRING could not map **{entity}** in human (NCBI taxonomy 9606).\n\n**Source:** STRING\n[Live identifier mapping]({mapUrl})";
        string stringId = GetString(map.RootElement[0], "stringId") ?? "";
        string preferred = GetString(map.RootElement[0], "preferredName") ?? entity;
        string netUrl = "https://string-db.org/api/tsv/network?identifiers=" + Uri.EscapeDataString(string.IsNullOrWhiteSpace(stringId) ? entity : stringId) + "&species=9606&required_score=700&add_white_nodes=10&caller_identity=ELB_DockTool";
        string net = await GetStringAsync(netUrl);
        var lines = net.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(10).ToList();
        var sb = new StringBuilder($"### STRING protein interaction neighborhood for {preferred}\n\n");
        if (lines.Count == 0) sb.AppendLine("No high-confidence interaction rows were returned.");
        else
        {
            sb.AppendLine("High-confidence (combined score ≥ 700) interactions returned by the live STRING query:");
            foreach (var line in lines)
            {
                var parts = line.Split('\t');
                if (parts.Length >= 3) sb.AppendLine($"- **{parts[0]} ↔ {parts[1]}** — score {parts[^1]}");
                else sb.AppendLine("- " + line);
            }
        }
        sb.AppendLine($"\n**Source:** STRING DB\n[Identifier mapping]({mapUrl})\n[Live network API]({netUrl})");
        return sb.ToString().Trim();
    }

    async Task<string> ResearchStitchAsync(JarvisResearchRoute route)
    {
        string entity = route.Entity.Trim();
        if (string.IsNullOrWhiteSpace(entity))
            return "Please provide a compound, drug, ligand, chemical name, or identifier for a STITCH lookup.";

        string url = "https://stitch.embl.de/api/tsv/interactionsList?identifiers=" +
                     Uri.EscapeDataString(entity) + "&species=9606&required_score=700&limit=20";
        try
        {
            string body = await GetStringAsync(url).ConfigureAwait(false);
            string[] lines = body.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length <= 1)
                return $"STITCH returned no chemical-protein interaction rows for **{entity}**. The source was queried live; no interactions were invented.\n\n**Source:** STITCH\n[Live STITCH API]({url})";

            string[] header = lines[0].Split('\t');
            int scoreIndex = Array.FindIndex(header, h => h.Equals("score", StringComparison.OrdinalIgnoreCase));
            int nameAIndex = Array.FindIndex(header, h => h.Equals("preferredName_A", StringComparison.OrdinalIgnoreCase));
            int nameBIndex = Array.FindIndex(header, h => h.Equals("preferredName_B", StringComparison.OrdinalIgnoreCase));

            var sb = new StringBuilder($"### STITCH chemical-protein interactions for {entity}\n\n");
            foreach (string line in lines.Skip(1).Take(12))
            {
                string[] cells = line.Split('\t');
                if (cells.Length == 0) continue;
                string a = nameAIndex >= 0 && nameAIndex < cells.Length ? cells[nameAIndex] : (cells.Length > 0 ? cells[0] : "");
                string b = nameBIndex >= 0 && nameBIndex < cells.Length ? cells[nameBIndex] : (cells.Length > 1 ? cells[1] : "");
                string score = scoreIndex >= 0 && scoreIndex < cells.Length ? cells[scoreIndex] : "";
                if (a.Length == 0 && b.Length == 0) continue;
                sb.AppendLine($"- **{a} ↔ {b}**{(score.Length > 0 ? $" — score {score}" : "")}");
            }
            sb.AppendLine($"\n**Source:** STITCH API\n[Live interaction query]({url})");
            return sb.ToString().Trim();
        }
        catch (Exception ex)
        {
            return $"STITCH lookup failed for **{entity}**: {ex.Message}\n\n**Source:** STITCH\n[Live API endpoint]({url})";
        }
    }

    async Task<string> ResearchAlphaFoldAsync(JarvisResearchRoute route)
    {
        string entity = route.Entity.Trim();

        // This is a general capability question, not a request for one model.
        // Do not try to resolve the entire English sentence as a protein name.
        string ql = route.Query.ToLowerInvariant();
        bool generalAvailability = string.IsNullOrWhiteSpace(entity) ||
                                    ql.Contains("if no experimental pdb") ||
                                    ql.Contains("no experimental structure") ||
                                    ql.Contains("is there an alphafold model") ||
                                    ql.Contains("alphafold model available");
        if (generalAvailability)
        {
            return "### AlphaFold model availability\n\nYes. If an experimental PDB structure is unavailable for a protein, you can check the AlphaFold Protein Structure Database for a predicted structure. JARVIS needs the **UniProt accession or protein/gene name** to retrieve the specific prediction and its model/download links.\n\n**Source:** AlphaFold Protein Structure Database\n[AlphaFold DB](https://alphafold.ebi.ac.uk/)\n[AlphaFold API documentation](https://alphafold.ebi.ac.uk/api-docs)";
        }

        if (string.IsNullOrWhiteSpace(entity))
            return "Please provide a UniProt accession or protein name.";

        string accession = entity;
        if (!LooksLikeUniProtAccession(accession))
        {
            var uni = await LookupUniProtAccessionAsync(entity);
            accession = uni;
            if (string.IsNullOrWhiteSpace(accession)) return $"I could not resolve **{entity}** to a UniProt accession, so I will not guess an AlphaFold model identifier.";
        }
        string apiUrl = "https://alphafold.ebi.ac.uk/api/prediction/" + Uri.EscapeDataString(accession);
        JsonDocument doc = await GetJsonAsync(apiUrl);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            return $"AlphaFold DB returned no predicted structure for **{accession}**.\n\n**Source:** AlphaFold DB\n[Live prediction query]({apiUrl})";
        var first = doc.RootElement[0];
        string model = GetString(first, "modelEntityId") ?? accession;
        string cif = GetString(first, "cifUrl") ?? "";
        string pdb = GetString(first, "pdbUrl") ?? "";
        string viewer = "https://alphafold.ebi.ac.uk/entry/" + Uri.EscapeDataString(accession);
        var sb = new StringBuilder($"### AlphaFold DB prediction for {accession}\n\n**Model:** {model}\n\n**Source:** AlphaFold Protein Structure Database\n[Open AlphaFold record]({viewer})\n");
        if (cif.Length > 0) sb.AppendLine($"[Download CIF]({cif})");
        if (pdb.Length > 0) sb.AppendLine($"[Download PDB]({pdb})");
        sb.AppendLine($"[Prediction API]({apiUrl})");
        return sb.ToString().Trim();
    }

    async Task<string> ResearchPaDELAsync(JarvisResearchRoute route, string rawQuestion)
    {
        string smiles = ExtractSmiles(rawQuestion);
        string compound = route.Entity.Trim();
        if (string.IsNullOrWhiteSpace(smiles) && !string.IsNullOrWhiteSpace(compound))
        {
            try { smiles = await FetchPubChemSmilesAsync(compound).ConfigureAwait(false); } catch { }
        }
        if (string.IsNullOrWhiteSpace(smiles))
            return "I need a valid SMILES string or a resolvable compound name before I can run PaDEL-Descriptor. I will not invent a structure.";

        string python = pythonResolver?.Invoke() ?? "";
        if (string.IsNullOrWhiteSpace(python) || !File.Exists(python))
            return $"PaDEL-Descriptor was requested, but the configured JARVIS Python interpreter is unavailable.\n\n**Input SMILES:** `{smiles}`\n\nInstall the JARVIS research dependencies with `JARVIS\\Research\\install_research.bat`.";
        string runner = Path.Combine(researchRoot, "padel_runner.py");
        if (!File.Exists(runner)) return "The PaDEL runner is missing from this build.";

        string payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(smiles));
        var psi = new ProcessStartInfo { FileName = python, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, WorkingDirectory = researchRoot, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        psi.ArgumentList.Add(runner); psi.ArgumentList.Add(payload);
        using var process = new Process { StartInfo = psi };
        if (!process.Start()) return "PaDEL-Descriptor could not be started.";
        string stdout = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
        string stderr = await process.StandardError.ReadToEndAsync().ConfigureAwait(false);
        await process.WaitForExitAsync().ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            string err = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            return "PaDEL-Descriptor could not run in this deployment. No descriptor values were guessed.\n\nDiagnostic: " + err.Trim();
        }
        using JsonDocument doc = JsonDocument.Parse(stdout);
        JsonElement root = doc.RootElement;
        var sb = new StringBuilder("### PaDEL-Descriptor screening\n\n");
        sb.AppendLine($"**SMILES:** `{smiles}`\n");
        if (!string.IsNullOrWhiteSpace(compound)) sb.AppendLine($"**Structure source:** [PubChem record](https://pubchem.ncbi.nlm.nih.gov/#query={Uri.EscapeDataString(compound)})\n");
        foreach (var name in new[]{"MW","Molecular_Weight","ALogP","XLogP","TopoPSA","HBD","HBA","RotB","Rotatable_Bond_Count"})
        {
            if (TryGetNumber(root, name, out string val)) sb.AppendLine($"- **{PrettyDescriptor(name)}:** {val}");
        }
        sb.AppendLine();
        string mw = ReadFirstNumber(root,"MW","Molecular_Weight");
        string logp = ReadFirstNumber(root,"ALogP","XLogP");
        string tpsa = ReadFirstNumber(root,"TopoPSA");
        string hbd = ReadFirstNumber(root,"HBD");
        string hba = ReadFirstNumber(root,"HBA");
        string rotb = ReadFirstNumber(root,"RotB","Rotatable_Bond_Count");
        sb.AppendLine("**Rule checks (from returned PaDEL descriptors):**");
        if (double.TryParse(logp, NumberStyles.Float, CultureInfo.InvariantCulture, out var lp)) sb.AppendLine($"- Lipinski LogP ≤ 5: {(lp <= 5 ? "PASS" : "FAIL")}");
        if (double.TryParse(hbd, NumberStyles.Float, CultureInfo.InvariantCulture, out var hd)) sb.AppendLine($"- Lipinski HBD ≤ 5: {(hd <= 5 ? "PASS" : "FAIL")}");
        if (double.TryParse(hba, NumberStyles.Float, CultureInfo.InvariantCulture, out var ha)) sb.AppendLine($"- Lipinski HBA ≤ 10: {(ha <= 10 ? "PASS" : "FAIL")}");
        if (double.TryParse(mw, NumberStyles.Float, CultureInfo.InvariantCulture, out var mwd)) sb.AppendLine($"- Lipinski MW ≤ 500 Da: {(mwd <= 500 ? "PASS" : "FAIL")}");
        if (double.TryParse(tpsa, NumberStyles.Float, CultureInfo.InvariantCulture, out var ps)) sb.AppendLine($"- Veber TPSA ≤ 140 Å²: {(ps <= 140 ? "PASS" : "FAIL")}");
        if (double.TryParse(rotb, NumberStyles.Float, CultureInfo.InvariantCulture, out var rb)) sb.AppendLine($"- Veber rotatable bonds ≤ 10: {(rb <= 10 ? "PASS" : "FAIL")}");
        sb.AppendLine("\n**Source:** PaDEL-Descriptor executed locally via `padelpy`.");
        sb.AppendLine("**Manual follow-up tools (not executed by JARVIS):**");
        sb.AppendLine("- [SwissADME](http://www.swissadme.ch/) — broader physicochemical/ADME report");
        sb.AppendLine("- [SwissTargetPrediction](http://www.swisstargetprediction.ch/) — put the verified SMILES into the web form");
        sb.AppendLine("- [SwissSimilarity](http://www.swisssimilarity.ch/) — similarity searching");
        sb.AppendLine("- [SwissBioisostere](http://www.swissbioisostere.ch/) — bioisostere exploration");
        sb.AppendLine("- [pkCSM](http://biosig.unimelb.edu.au/pkcsm/) — ADMET prediction web form");
        sb.AppendLine("- [ADMETlab 3.0](https://admetmesh.scbdd.com/) — ADMET prediction web platform");
        return sb.ToString().Trim();
    }

    string BuildZincLink(JarvisResearchRoute route)
    {
        string entity = route.Entity.Trim();
        string query = string.IsNullOrWhiteSpace(entity) ? "" : Uri.EscapeDataString(entity);
        string url = "https://zinc.docking.org/" + (query.Length == 0 ? "" : "substances/search/?q=" + query);
        return $"### ZINC compound-library search\n\nUse ZINC to search for purchasable compounds relevant to **{(string.IsNullOrWhiteSpace(entity) ? "your query" : entity)}**. This is a link-out only; JARVIS does not claim to have queried a single-compound ZINC REST record here.\n\n**Source:** ZINC\n[Open ZINC search]({url})";
    }

    async Task<string> FetchPubChemSmilesAsync(string compound)
    {
        string url = "https://pubchem.ncbi.nlm.nih.gov/rest/pug/compound/name/" + Uri.EscapeDataString(compound) + "/property/CanonicalSMILES/JSON";
        JsonDocument doc = await GetJsonAsync(url);
        if (!doc.RootElement.TryGetProperty("PropertyTable", out var pt) || !pt.TryGetProperty("Properties", out var props) || props.GetArrayLength() == 0)
            return "";
        return GetString(props[0], "ConnectivitySMILES") ?? GetString(props[0], "CanonicalSMILES") ?? GetString(props[0], "SMILES") ?? "";
    }

    async Task<string> LookupUniProtAccessionAsync(string entity)
    {
        string url = "https://rest.uniprot.org/uniprotkb/search?query=" + Uri.EscapeDataString(BuildUniProtSearch(entity)) + "&format=json&size=1&fields=accession";
        JsonDocument doc = await GetJsonAsync(url);
        if (doc.RootElement.TryGetProperty("results", out var r) && r.ValueKind == JsonValueKind.Array && r.GetArrayLength() > 0)
            return GetString(r[0], "primaryAccession") ?? "";
        return "";
    }

    static string BuildUniProtSearch(string entity) =>
        entity.Length <= 20 && entity.All(ch => char.IsLetterOrDigit(ch) || ch == '_' || ch == '-')
            ? $"(gene:{entity} OR protein:{entity} OR id:{entity}) AND organism_id:9606"
            : $"({entity}) AND organism_id:9606";

    static bool LooksLikeUniProtAccession(string s) => System.Text.RegularExpressions.Regex.IsMatch(s, @"^[A-NR-Z][0-9][A-Z0-9]{3}[0-9]$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    static string ExtractSmiles(string q)
    {
        var quoted = System.Text.RegularExpressions.Regex.Match(q ?? "", "[\"'](?<s>[^\"']{4,400})[\"']");
        if (quoted.Success && LooksLikeSmiles(quoted.Groups["s"].Value)) return quoted.Groups["s"].Value.Trim();
        var match = System.Text.RegularExpressions.Regex.Match(q ?? "", @"(?<![A-Za-z0-9])(?:C|N|O|S|P|c|n|o|s|\[)[A-Za-z0-9@+\-\[\]\(\)=#$%\\/.]{4,}(?![A-Za-z0-9])", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success && LooksLikeSmiles(match.Value) ? match.Value : "";
    }

    static bool LooksLikeSmiles(string s) => s.Count(ch => "()[]=#@+-".Contains(ch)) > 0 || s.Length >= 5 && s.Any(char.IsDigit);

    async Task<JsonDocument> GetJsonAsync(string url)
    {
        if (Cache.TryGetValue(url, out var hit) && DateTimeOffset.UtcNow - hit.At < TimeSpan.FromSeconds(45)) return JsonDocument.Parse(hit.Value);
        await ApiGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Cache.TryGetValue(url, out hit) && DateTimeOffset.UtcNow - hit.At < TimeSpan.FromSeconds(45)) return JsonDocument.Parse(hit.Value);
            await Task.Delay(120).ConfigureAwait(false);
            using var response = await Http.GetAsync(url).ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw new HttpRequestException($"HTTP {(int)response.StatusCode} from live source.");
            Cache[url] = (DateTimeOffset.UtcNow, body);
            return JsonDocument.Parse(body);
        }
        finally { ApiGate.Release(); }
    }

    async Task<string> GetStringAsync(string url)
    {
        if (Cache.TryGetValue(url, out var hit) && DateTimeOffset.UtcNow - hit.At < TimeSpan.FromSeconds(45)) return hit.Value;
        await ApiGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Cache.TryGetValue(url, out hit) && DateTimeOffset.UtcNow - hit.At < TimeSpan.FromSeconds(45)) return hit.Value;
            await Task.Delay(120).ConfigureAwait(false);
            string body = await Http.GetStringAsync(url).ConfigureAwait(false);
            Cache[url] = (DateTimeOffset.UtcNow, body);
            return body;
        }
        finally { ApiGate.Release(); }
    }

    static string? GetString(JsonElement root, string path)
    {
        JsonElement cur = root;
        foreach (var p in path.Split('/'))
        {
            if (cur.ValueKind == JsonValueKind.Object)
            {
                if (!cur.TryGetProperty(p, out cur)) return null;
            }
            else if (cur.ValueKind == JsonValueKind.Array && int.TryParse(p, out int index) && index >= 0 && index < cur.GetArrayLength())
            {
                cur = cur[index];
            }
            else return null;
        }
        return cur.ValueKind == JsonValueKind.String ? cur.GetString() : cur.ToString();
    }

    static string? GetArrayFirst(JsonElement root, string path)
    {
        JsonElement cur = root;
        foreach (var p in path.Split('/'))
        {
            if (cur.ValueKind == JsonValueKind.Object)
            {
                if (!cur.TryGetProperty(p, out cur)) return null;
            }
            else if (cur.ValueKind == JsonValueKind.Array && int.TryParse(p, out int index) && index >= 0 && index < cur.GetArrayLength())
                cur = cur[index];
            else return null;
        }
        if (cur.ValueKind == JsonValueKind.Array && cur.GetArrayLength() > 0) cur = cur[0];
        return cur.ValueKind == JsonValueKind.String ? cur.GetString() : cur.ToString();
    }

    static string FindCommentText(JsonElement root, string topic)
    {
        if (!root.TryGetProperty("comments", out var comments) || comments.ValueKind != JsonValueKind.Array) return "";
        foreach (var c in comments.EnumerateArray())
            if (string.Equals(GetString(c, "commentType"), topic, StringComparison.OrdinalIgnoreCase))
                return GetString(c, "texts/0/value") ?? GetString(c, "texts/0") ?? "";
        return "";
    }

    static bool TryGetNumber(JsonElement root, string key, out string value)
    {
        value = "";
        foreach (var p in root.EnumerateObject())
            if (p.Name.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                value = p.Value.ToString();
                return value.Length > 0;
            }
        return false;
    }

    static string ReadFirstNumber(JsonElement root, params string[] keys)
    {
        foreach (var k in keys) if (TryGetNumber(root, k, out var v)) return v;
        return "";
    }

    static string PrettyDescriptor(string s) => s switch
    {
        "MW" or "Molecular_Weight" => "Molecular weight (Da)", "ALogP" or "XLogP" => "LogP", "TopoPSA" => "TPSA (Å²)",
        "HBD" => "H-bond donors", "HBA" => "H-bond acceptors", "RotB" or "Rotatable_Bond_Count" => "Rotatable bonds", _ => s
    };

    static string FirstSentence(string s, string fallback)
    {
        string x = System.Text.RegularExpressions.Regex.Replace(s ?? "", @"\s+", " ").Trim();
        if (string.IsNullOrWhiteSpace(x)) return fallback;
        int p = x.IndexOfAny(new[]{'.',';'});
        return p > 80 ? x[..p] + "." : x.Length > 420 ? x[..420] + "…" : x;
    }
}
