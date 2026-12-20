using System.Text.Json;

namespace ELB_DockTool;

public sealed class SwissAdmeImportResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = string.Empty;
    public string MoleculeLabel { get; init; } = string.Empty;
    public string Smiles { get; init; } = string.Empty;
    public List<KeyValuePair<string, string>> Properties { get; init; } = new();
    public int ImportedCount { get; init; }
}

/// <summary>Reads bundled reference records and stores results the user manually exports and imports.</summary>
public static class SwissAdmeResultStore
{
    private sealed class ReferenceFile
    {
        // System.Text.Json needs a public parameterless constructor to materialize
        // the cached JSON DTO, even though the DTO type itself is private to this class.
        public ReferenceFile() { }
        public List<ReferenceRecord> Records { get; set; } = new();
    }
    private sealed class ReferenceRecord
    {
        public ReferenceRecord() { }
        public string Id { get; set; } = "";
        public string CompoundName { get; set; } = "";
        public string CanonicalSmiles { get; set; } = "";
        public List<string> SmilesAliases { get; set; } = new();
        public List<PropertyRecord> Properties { get; set; } = new();
    }
    private sealed class PropertyRecord
    {
        public PropertyRecord() { }
        public string Key { get; set; } = "";
        public string Value { get; set; } = "";
    }
    private sealed class StoredResult
    {
        public StoredResult() { }
        public string Smiles { get; set; } = "";
        public List<string> SmilesAliases { get; set; } = new();
        public string MoleculeLabel { get; set; } = "";
        public DateTime ImportedUtc { get; set; }
        public List<PropertyRecord> Properties { get; set; } = new();
    }
    private sealed class PendingRequest
    {
        public PendingRequest() { }
        public string Tag { get; set; } = "";
        public string Smiles { get; set; } = "";
        public DateTime CreatedUtc { get; set; }
    }

    private static readonly object Sync = new();
    private static string referenceLoadError = string.Empty;
    public static string GetReferenceLoadError() => referenceLoadError;
    private static string UserStoreFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ELB DockTool", "SwissADME");
    private static string ImportedPath => Path.Combine(UserStoreFolder, "ImportedResults.json");
    private static string PendingPath => Path.Combine(UserStoreFolder, "PendingRequests.json");
    private static string ReferencePath => Path.Combine(AppContext.BaseDirectory, "Data", "SwissADME_ReferenceResults.json");
    private static string ReferenceTsvPath => Path.Combine(AppContext.BaseDirectory, "Data", "SwissADME_Information.tsv");

    public static List<KeyValuePair<string, string>> GetRowsForCompound(string imppatId, string smiles)
    {
        // User-imported reports take priority. Then match the canonical structure,
        // followed by the direct IMPPAT identifier for structures without a SMILES match.
        if (TryGetImportedBySmiles(smiles, out var imported)) return imported;
        if (TryGetBundledBySmiles(smiles, out string bundledName, out var bundledRows))
        {
            var rows = new List<KeyValuePair<string, string>>();
            if (!string.IsNullOrWhiteSpace(bundledName)) rows.Add(new("Compound name", bundledName));
            rows.AddRange(bundledRows);
            if (rows.Count > 0) return rows;
        }
        var reference = LoadReference().FirstOrDefault(x => x.Id.Equals(imppatId ?? "", StringComparison.OrdinalIgnoreCase));
        if (reference != null)
        {
            var rows = new List<KeyValuePair<string, string>>();
            if (!string.IsNullOrWhiteSpace(reference.CompoundName)) rows.Add(new("Compound name", reference.CompoundName));
            rows.AddRange(reference.Properties.Select(p => new KeyValuePair<string, string>(p.Key, p.Value)));
            return rows;
        }
        return new();
    }

    public static bool TryGetBundledBySmiles(string smiles, out string compoundName, out List<KeyValuePair<string, string>> properties)
    {
        string key = NormalizeSmiles(smiles);
        var record = LoadReference().FirstOrDefault(x => key.Length > 0 &&
            (NormalizeSmiles(x.CanonicalSmiles) == key || x.SmilesAliases.Any(a => NormalizeSmiles(a) == key)));
        if (record == null) { compoundName = ""; properties = new(); return false; }
        compoundName = record.CompoundName;
        properties = record.Properties.Select(p => new KeyValuePair<string, string>(p.Key, p.Value)).ToList();
        return properties.Count > 0;
    }

    public static bool TryGetImportedBySmiles(string smiles, out List<KeyValuePair<string, string>> properties)
    {
        string key = NormalizeSmiles(smiles);
        if (key.Length == 0) { properties = new(); return false; }
        lock (Sync)
        {
            var record = ReadJson<StoredResult>(ImportedPath).LastOrDefault(x =>
                NormalizeSmiles(x.Smiles) == key || x.SmilesAliases.Any(alias => NormalizeSmiles(alias) == key));
            if (record == null) { properties = new(); return false; }
            properties = record.Properties.Select(p => new KeyValuePair<string, string>(p.Key, p.Value)).ToList();
            return properties.Count > 0;
        }
    }

    public static string CreatePendingRequest(string smiles)
    {
        string tag = "ELB_" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        lock (Sync)
        {
            Directory.CreateDirectory(UserStoreFolder);
            var pending = ReadJson<PendingRequest>(PendingPath);
            pending.RemoveAll(x => DateTime.UtcNow - x.CreatedUtc > TimeSpan.FromDays(3));
            pending.Add(new PendingRequest { Tag = tag, Smiles = smiles.Trim(), CreatedUtc = DateTime.UtcNow });
            WriteJson(PendingPath, pending);
        }
        return tag;
    }

    public static SwissAdmeImportResult ImportCsv(string csvPath, string preferredTag = "")
    {
        if (string.IsNullOrWhiteSpace(csvPath) || !File.Exists(csvPath))
            return new() { Message = "CSV file not found. Select a SwissADME/PK_ADME CSV export." };

        List<SwissAdmeExchange.CsvRecord> parsed;
        try { parsed = SwissAdmeExchange.ParseSwissAdmeCsv(File.ReadAllText(csvPath)); }
        catch (Exception ex) { return new() { Message = "Could not read the CSV file: " + ex.Message }; }
        if (parsed.Count == 0)
            return new() { Message = "The selected file did not contain a readable SwissADME header and result row." };

        lock (Sync)
        {
            var pending = ReadJson<PendingRequest>(PendingPath);
            PendingRequest? request = null;
            if (!string.IsNullOrWhiteSpace(preferredTag))
                request = pending.LastOrDefault(x => x.Tag.Equals(preferredTag.Trim(), StringComparison.OrdinalIgnoreCase));

            // Prefer a pending request whose exact SMILES appears in the exported file.
            // A multi-compound PK_ADME CSV is imported as a complete dataset and must
            // not accidentally be attached to an unrelated pending single-molecule job.
            if (request != null && parsed.Count > 1 && !parsed.Any(record =>
                !string.IsNullOrWhiteSpace(record.Smiles) &&
                NormalizeSmiles(record.Smiles) == NormalizeSmiles(request.Smiles)))
                request = null;

            if (request == null)
            {
                request = pending.OrderByDescending(x => x.CreatedUtc).FirstOrDefault(p =>
                    parsed.Any(record => !string.IsNullOrWhiteSpace(record.Smiles) &&
                        NormalizeSmiles(record.Smiles) == NormalizeSmiles(p.Smiles)));
            }
            if (request == null && parsed.Count == 1)
                request = pending.OrderByDescending(x => x.CreatedUtc).FirstOrDefault();

            SwissAdmeExchange.CsvRecord selected = request == null
                ? parsed.FirstOrDefault(record => !string.IsNullOrWhiteSpace(record.Smiles)) ?? parsed[0]
                : parsed.FirstOrDefault(record => !string.IsNullOrWhiteSpace(record.Smiles) &&
                    NormalizeSmiles(record.Smiles) == NormalizeSmiles(request.Smiles)) ?? parsed[0];

            var imported = ReadJson<StoredResult>(ImportedPath);
            int importedCount = 0;
            DateTime importedUtc = DateTime.UtcNow;
            foreach (SwissAdmeExchange.CsvRecord record in parsed)
            {
                string rowSmiles = (record.Smiles ?? string.Empty).Trim();
                bool isSelected = ReferenceEquals(record, selected) ||
                    (record.MoleculeLabel == selected.MoleculeLabel && record.Smiles == selected.Smiles);
                if (rowSmiles.Length == 0 && isSelected && request != null)
                    rowSmiles = request.Smiles.Trim();
                if (rowSmiles.Length == 0) continue;

                var aliases = new List<string> { rowSmiles };
                if (isSelected && request != null && !string.IsNullOrWhiteSpace(request.Smiles))
                    aliases.Add(request.Smiles.Trim());
                aliases = aliases.Select(NormalizeSmiles).Where(x => x.Length > 0)
                    .Distinct(StringComparer.Ordinal).ToList();

                // Replace the previous entry for any exact alias, preserving one current result per structure.
                imported.RemoveAll(existing => aliases.Any(alias =>
                    NormalizeSmiles(existing.Smiles) == alias || existing.SmilesAliases.Any(a => NormalizeSmiles(a) == alias)));
                imported.Add(new StoredResult
                {
                    Smiles = rowSmiles,
                    SmilesAliases = aliases,
                    MoleculeLabel = string.IsNullOrWhiteSpace(record.MoleculeLabel)
                        ? (request?.Tag ?? "Imported molecule") : record.MoleculeLabel,
                    ImportedUtc = importedUtc,
                    Properties = record.Properties.Select(property => new PropertyRecord
                    {
                        Key = property.Key,
                        Value = property.Value
                    }).ToList()
                });
                importedCount++;
            }

            if (importedCount == 0)
                return new() { Message = "The CSV contained SwissADME fields, but no row could be associated with a SMILES structure." };

            Directory.CreateDirectory(UserStoreFolder);
            WriteJson(ImportedPath, imported);
            if (request != null)
            {
                pending.Remove(request);
                WriteJson(PendingPath, pending);
            }

            string selectedSmiles = !string.IsNullOrWhiteSpace(selected.Smiles)
                ? selected.Smiles.Trim() : request?.Smiles ?? string.Empty;
            string selectedLabel = string.IsNullOrWhiteSpace(selected.MoleculeLabel)
                ? request?.Tag ?? "Imported molecule" : selected.MoleculeLabel;
            return new SwissAdmeImportResult
            {
                Success = true,
                Message = $"Imported {importedCount} SwissADME/PK_ADME record(s) and saved them locally.",
                MoleculeLabel = selectedLabel,
                Smiles = selectedSmiles,
                Properties = selected.Properties,
                ImportedCount = importedCount
            };
        }
    }

    private static List<ReferenceRecord> LoadReference()
    {
        try
        {
            // The JSON reference file carries IMPPAT identifier links and alternative
            // canonical-SMILES spellings generated from the supplied PK_ADME dataset.
            // Load it before the legacy TSV, which has no IMPPAT ID column and would
            // otherwise mask those structure-to-compound links.
            if (File.Exists(ReferencePath))
            {
                var data = JsonSerializer.Deserialize<ReferenceFile>(File.ReadAllText(ReferencePath),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (data?.Records != null && data.Records.Count > 0)
                {
                    foreach (var record in data.Records)
                    {
                        if (record.CanonicalSmiles.Length > 0 && !record.SmilesAliases.Contains(record.CanonicalSmiles, StringComparer.Ordinal))
                            record.SmilesAliases.Add(record.CanonicalSmiles);
                    }
                    referenceLoadError = string.Empty;
                    return data.Records;
                }
            }

            // Backward-compatible fallback for releases that only contain the TSV.
            if (File.Exists(ReferenceTsvPath))
            {
                var lines = File.ReadAllLines(ReferenceTsvPath);
                if (lines.Length >= 2)
                {
                    string[] headers = lines[0].TrimStart('\uFEFF').Split('\t');
                    int nameIndex = Array.FindIndex(headers, h => h.Trim().Equals("Chemical_Name", StringComparison.OrdinalIgnoreCase));
                    int smilesIndex = Array.FindIndex(headers, h => h.Trim().Equals("Canonical SMILES", StringComparison.OrdinalIgnoreCase));
                    if (nameIndex >= 0 && smilesIndex >= 0)
                    {
                        var records = new Dictionary<string, ReferenceRecord>(StringComparer.Ordinal);
                        foreach (string line in lines.Skip(1))
                        {
                            if (string.IsNullOrWhiteSpace(line)) continue;
                            string[] cells = line.Split('\t');
                            string smiles = smilesIndex < cells.Length ? cells[smilesIndex].Trim() : string.Empty;
                            if (smiles.Length == 0 || records.ContainsKey(smiles)) continue;
                            string compoundName = nameIndex < cells.Length ? cells[nameIndex].Trim() : string.Empty;
                            var properties = new List<PropertyRecord>();
                            for (int i = 0; i < headers.Length; i++)
                            {
                                if (i == nameIndex || i == smilesIndex) continue;
                                string key = headers[i].Trim();
                                if (key.Length == 0) continue;
                                string value = i < cells.Length && !string.IsNullOrWhiteSpace(cells[i]) ? cells[i].Trim() : "Not reported";
                                properties.Add(new PropertyRecord { Key = key, Value = value });
                            }
                            records.Add(smiles, new ReferenceRecord
                            {
                                Id = string.Empty,
                                CompoundName = compoundName,
                                CanonicalSmiles = smiles,
                                SmilesAliases = new List<string> { smiles },
                                Properties = properties
                            });
                        }
                        referenceLoadError = string.Empty;
                        return records.Values.ToList();
                    }
                    referenceLoadError = "SwissADME_Information.tsv is missing the required Chemical_Name or Canonical SMILES column.";
                }
            }

            if (string.IsNullOrEmpty(referenceLoadError))
                referenceLoadError = "No bundled SwissADME/PK_ADME reference table was found beside the application.";
            return new();
        }
        catch (Exception ex)
        {
            referenceLoadError = ex.GetBaseException().Message;
            return new();
        }
    }

    private static List<T> ReadJson<T>(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<List<T>>(File.ReadAllText(path)) ?? new() : new(); }
        catch { return new(); }
    }

    private static void WriteJson<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));
        File.Copy(temp, path, true);
        File.Delete(temp);
    }

    private static string NormalizeSmiles(string? smiles) => (smiles ?? string.Empty).Trim();
}
