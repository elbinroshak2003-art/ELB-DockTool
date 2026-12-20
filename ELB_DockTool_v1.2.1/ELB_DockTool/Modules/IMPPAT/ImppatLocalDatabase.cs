using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace ELB_DockTool;

/// <summary>
/// Read-only access to the IMPPAT datasets bundled with ELB DockTool.
/// Plant searches, plant profiles, therapeutic uses, formulations, target/bioactivity
/// records plus separate 2D and 3D SDF structure archives are served locally.
/// No website request, WebView2 instance, Python process or manual import is needed
/// for plant lookup and molecular structure preview.
/// </summary>
public static class ImppatLocalDatabase
{
    private static readonly string DataDirectory = Path.Combine(AppContext.BaseDirectory, "Data");
    private static readonly string DatabasePath = Path.Combine(DataDirectory, "IMPPAT_Bundle.sqlite");
    private static readonly string SdfArchivePath = Path.Combine(DataDirectory, "3D_Structures_IMPPAT_Phytochemicals.sdf");
    private static readonly string Sdf2DArchivePath = Path.Combine(DataDirectory, "2D_Structures_IMPPAT_Phytochemicals.sdf");
    private static readonly string CacheRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ELB DockTool", "IMPPAT", "StructureCache");
    private static readonly Regex SafeId = new(@"^(?:IMPPAT3_PHYID\d+|IMPHY\d+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool IsBundleAvailable =>
        File.Exists(DatabasePath) && File.Exists(SdfArchivePath) && File.Exists(Sdf2DArchivePath);
    public static string BundledDatabasePath => DatabasePath;

    private static SqliteConnection OpenConnection()
    {
        if (!File.Exists(DatabasePath))
            throw new FileNotFoundException(
                "The bundled IMPPAT database is missing. Re-extract the complete ELB DockTool package, including its Data folder.",
                DatabasePath);

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        };
        var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        return connection;
    }

    public static int GetAssociationCount() => ReadCount("SELECT COUNT(*) FROM plant_phytochemical;");
    public static int GetPlantCount() => ReadCount("SELECT COUNT(*) FROM plant;");
    public static int GetTherapeuticUseCount() => ReadCount("SELECT COUNT(*) FROM plant_therapeutic_use;");
    public static int GetTargetCount() => ReadCount("SELECT COUNT(*) FROM target;");
    public static int GetBioactivityCount() => ReadCount("SELECT COUNT(*) FROM bioactivity;");
    public static int GetFormulationCount() => ReadCount("SELECT COUNT(*) FROM formulation;");
    public static int GetStructureCount() => ReadCount("SELECT COUNT(*) FROM structure_index;");
    public static int Get2DStructureCount() => ReadCount("SELECT COUNT(*) FROM structure_2d_index;");

    private static int ReadCount(string sql)
    {
        try
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        catch { return 0; }
    }

    public static string GetDatabaseSummary() =>
        $"Bundled plant profiles: {GetPlantCount():N0}\r\n" +
        $"Plant–phytochemical associations: {GetAssociationCount():N0}\r\n" +
        $"Therapeutic-use associations: {GetTherapeuticUseCount():N0}\r\n" +
        $"Target records: {GetTargetCount():N0}\r\n" +
        $"Bioactivity records: {GetBioactivityCount():N0}\r\n" +
        $"Herbal formulation ingredient rows: {GetFormulationCount():N0}\r\n" +
        $"Bundled 2D SDF structures: {Get2DStructureCount():N0}\r\n" +
        $"Bundled 3D SDF structures: {GetStructureCount():N0}";

    private static string NormalizePlant(string value)
    {
        string decomposed = (value ?? string.Empty).Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (char ch in decomposed)
        {
            var category = System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch);
            if (category == UnicodeCategory.NonSpacingMark) continue;
            builder.Append(char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : ' ');
        }
        return Regex.Replace(builder.ToString(), @"\s+", " ").Trim();
    }

    public sealed record PlantProfile(
        string PlantId, string PlantName, string Synonyms, string Kingdom,
        string Family, string Group, string CommonName, string IucnCategory,
        string SystemOfMedicine);

    public sealed record PlantUseRecord(string PlantPart, string UseId, string TherapeuticUse);
    public sealed record FormulationRecord(
        string FormulationType, string FormulationId, string FormulationName,
        string IngredientOriginal, string PlantPartOriginal, string TraditionalUses,
        string IngredientStandardized, string PlantPart, string StandardizedUses,
        string ImppatIdentifiers, string References);
    public sealed record PlantCompoundRecord(
        string PhytochemicalId, string PubChemCids, string PlantPart,
        string ReferenceId, bool Has3DStructure);

    /// <summary>Offline RDKit properties precomputed from the supplied 2D SDF archive.</summary>
    public sealed record MolecularPropertyRecord(
        string PhytochemicalId, string CanonicalSmiles,
        double MolecularWeight, double LogP, double MolarRefractivity, double Tpsa,
        int Hba, int Hbd, int RotatableBonds, int HeavyAtoms,
        double AromaticAtomFraction, double EsollogS,
        bool LipinskiPass, bool GhosePass, bool VeberPass, bool EganPass,
        bool GskPass, bool PfizerPass, string GiAbsorptionScreen,
        string BbbPhysicochemicalScreen, string DescriptorEngine, string DescriptorVersion);

    public sealed record DrugFilterResult(
        List<ImppatDownloader.Compound> FilteredCompounds, int MissingPropertyCount);

    public static PlantProfile? FindPlantProfile(string plantQuery)
    {
        string query = NormalizePlant(plantQuery);
        if (query.Length == 0) return null;

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT p.plant_id, p.plant_name, p.synonyms, p.kingdom, p.family, p.plant_group,
       p.common_name, p.iucn_category, p.system_of_medicine
FROM plant p
WHERE p.plant_norm = $q
   OR p.common_norm = $q
   OR EXISTS (SELECT 1 FROM plant_alias a WHERE a.plant_id = p.plant_id AND a.alias_norm = $q)
ORDER BY CASE WHEN p.plant_norm = $q THEN 0 WHEN p.common_norm = $q THEN 1 ELSE 2 END,
         p.plant_name COLLATE NOCASE
LIMIT 1;";
        command.Parameters.AddWithValue("$q", query);
        using var reader = command.ExecuteReader();
        if (reader.Read()) return ReadProfile(reader);

        // Helpful partial matching for a user who enters an incomplete scientific name.
        using var partial = connection.CreateCommand();
        partial.CommandText = @"
SELECT p.plant_id, p.plant_name, p.synonyms, p.kingdom, p.family, p.plant_group,
       p.common_name, p.iucn_category, p.system_of_medicine
FROM plant p
WHERE instr(p.plant_norm, $q) > 0
   OR EXISTS (SELECT 1 FROM plant_alias a WHERE a.plant_id = p.plant_id AND instr(a.alias_norm, $q) > 0)
ORDER BY CASE WHEN p.plant_norm LIKE $prefix THEN 0 ELSE 1 END, p.plant_name COLLATE NOCASE
LIMIT 1;";
        partial.Parameters.AddWithValue("$q", query);
        partial.Parameters.AddWithValue("$prefix", query + "%");
        using var partialReader = partial.ExecuteReader();
        return partialReader.Read() ? ReadProfile(partialReader) : null;
    }

    private static PlantProfile ReadProfile(SqliteDataReader reader) => new(
        reader.GetString(0), reader.GetString(1), SafeString(reader, 2), SafeString(reader, 3),
        SafeString(reader, 4), SafeString(reader, 5), SafeString(reader, 6),
        SafeString(reader, 7), SafeString(reader, 8));

    private static string SafeString(SqliteDataReader reader, int index) =>
        reader.IsDBNull(index) ? string.Empty : reader.GetString(index);

    public static List<ImppatDownloader.Compound> SearchPlant(string plantQuery)
    {
        PlantProfile? plant = FindPlantProfile(plantQuery);
        return plant == null ? new List<ImppatDownloader.Compound>() : SearchPlantById(plant.PlantId);
    }

    public static List<ImppatDownloader.Compound> SearchPlantById(string plantId)
    {
        var results = new List<ImppatDownloader.Compound>();
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT a.phyto_id, COALESCE(p.pubchem_cid, '') AS pubchem_cids
FROM plant_phytochemical a
LEFT JOIN phytochemical p ON p.phyto_id = a.phyto_id
WHERE a.plant_id = $plant_id
GROUP BY a.phyto_id, p.pubchem_cid
ORDER BY a.phyto_id;";
        command.Parameters.AddWithValue("$plant_id", plantId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            string id = reader.GetString(0);
            string cids = SafeString(reader, 1);
            string display = string.IsNullOrWhiteSpace(cids)
                ? "Chemical name not included in supplied dataset"
                : string.Join("  /  ", cids.Split('|', StringSplitOptions.RemoveEmptyEntries)
                    .Select(cid => "CID" + cid.Trim()));
            results.Add(new ImppatDownloader.Compound(id, display));
        }
        return results;
    }

    public static List<PlantCompoundRecord> GetPlantCompounds(string plantId)
    {
        var result = new List<PlantCompoundRecord>();
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT a.phyto_id, COALESCE(p.pubchem_cid,''), a.plant_part, a.reference_id,
       CASE WHEN s.phyto_id IS NULL THEN 0 ELSE 1 END
FROM plant_phytochemical a
LEFT JOIN phytochemical p ON p.phyto_id = a.phyto_id
LEFT JOIN structure_index s ON s.phyto_id = a.phyto_id
WHERE a.plant_id = $plant_id
ORDER BY a.phyto_id, a.plant_part;";
        command.Parameters.AddWithValue("$plant_id", plantId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result.Add(new PlantCompoundRecord(reader.GetString(0), SafeString(reader, 1),
                SafeString(reader, 2), SafeString(reader, 3), reader.GetInt32(4) != 0));
        return result;
    }

    public static List<PlantUseRecord> GetTherapeuticUses(string plantId)
    {
        var rows = new List<PlantUseRecord>();
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT DISTINCT plant_part, use_id, therapeutic_use
FROM plant_therapeutic_use WHERE plant_id = $plant_id
ORDER BY therapeutic_use COLLATE NOCASE, plant_part COLLATE NOCASE;";
        command.Parameters.AddWithValue("$plant_id", plantId);
        using var reader = command.ExecuteReader();
        while (reader.Read()) rows.Add(new PlantUseRecord(SafeString(reader, 0), SafeString(reader, 1), SafeString(reader, 2)));
        return rows;
    }

    public static List<FormulationRecord> GetFormulations(string plantId)
    {
        var rows = new List<FormulationRecord>();
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT f.formulation_type, f.formulation_id, f.formulation_name, f.ingredient_original,
       f.plant_part_original, f.traditional_uses, f.ingredient_standardized, f.plant_part,
       f.uses_standardized, f.imppat_identifiers, f.references_text
FROM formulation f
WHERE f.plant_norm IN (SELECT alias_norm FROM plant_alias WHERE plant_id = $plant_id)
ORDER BY f.formulation_type, f.formulation_name COLLATE NOCASE;";
        command.Parameters.AddWithValue("$plant_id", plantId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            rows.Add(new FormulationRecord(SafeString(reader, 0), SafeString(reader, 1), SafeString(reader, 2),
                SafeString(reader, 3), SafeString(reader, 4), SafeString(reader, 5), SafeString(reader, 6),
                SafeString(reader, 7), SafeString(reader, 8), SafeString(reader, 9), SafeString(reader, 10)));
        return rows;
    }

    public static List<ImppatDownloader.DetailRow> GetLocalTargetRows(string phytochemicalId)
    {
        var rows = new List<ImppatDownloader.DetailRow>();
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT hgnc_symbol, gene_identifier, entrez_gene_id, source
FROM target WHERE phyto_id = $id ORDER BY hgnc_symbol COLLATE NOCASE, gene_identifier;";
        command.Parameters.AddWithValue("$id", phytochemicalId.Trim().ToUpperInvariant());
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            string symbol = SafeString(reader, 0);
            string value = $"Gene ID: {SafeString(reader, 1)}  •  Entrez: {SafeString(reader, 2)}  •  Source: {SafeString(reader, 3)}";
            rows.Add(new ImppatDownloader.DetailRow(string.IsNullOrWhiteSpace(symbol) ? "Target" : symbol, value));
        }
        return rows;
    }

    public static List<ImppatDownloader.DetailRow> GetLocalBioactivityRows(string phytochemicalId)
    {
        var rows = new List<ImppatDownloader.DetailRow>();
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT target_name, target_organism, uniprot_id, ec50, ic50, kd, ki, source
FROM bioactivity WHERE phyto_id = $id ORDER BY target_name COLLATE NOCASE;";
        command.Parameters.AddWithValue("$id", phytochemicalId.Trim().ToUpperInvariant());
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            string target = SafeString(reader, 0);
            string organism = SafeString(reader, 1);
            string uniprot = SafeString(reader, 2);
            string ec50 = SafeString(reader, 3);
            string ic50 = SafeString(reader, 4);
            string kd = SafeString(reader, 5);
            string ki = SafeString(reader, 6);
            string source = SafeString(reader, 7);

            var lines = new List<string>();
            if (!string.IsNullOrWhiteSpace(organism)) lines.Add($"Test organism: {organism}");
            if (!string.IsNullOrWhiteSpace(uniprot)) lines.Add($"UniProt accession: {uniprot}");
            if (!string.IsNullOrWhiteSpace(ec50)) lines.Add($"EC₅₀ — half-maximal effective concentration: {ec50}");
            if (!string.IsNullOrWhiteSpace(ic50)) lines.Add($"IC₅₀ — half-maximal inhibitory concentration: {ic50}");
            if (!string.IsNullOrWhiteSpace(kd)) lines.Add($"Kᴅ — binding dissociation constant: {kd}");
            if (!string.IsNullOrWhiteSpace(ki)) lines.Add($"Kᵢ — inhibition constant: {ki}");
            if (!string.IsNullOrWhiteSpace(source)) lines.Add($"Source: {source}");
            if (lines.Count == 0) lines.Add("The source record contains no assay values.");
            rows.Add(new ImppatDownloader.DetailRow(
                string.IsNullOrWhiteSpace(target) ? "Bioactivity record" : target,
                string.Join(Environment.NewLine, lines)));
        }
        return rows;
    }

    public static string GetPubChemCids(string phytochemicalId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT pubchem_cid FROM phytochemical WHERE phyto_id = $id LIMIT 1;";
        command.Parameters.AddWithValue("$id", phytochemicalId.Trim().ToUpperInvariant());
        return command.ExecuteScalar()?.ToString() ?? string.Empty;
    }

    public static MolecularPropertyRecord? GetMolecularProperties(string phytochemicalId)
    {
        string id = (phytochemicalId ?? string.Empty).Trim().ToUpperInvariant();
        if (!SafeId.IsMatch(id)) return null;

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT phyto_id, canonical_smiles, mw, clogp, mr, tpsa, hba, hbd, rotatable_bonds,
       heavy_atoms, aromatic_atom_fraction, log_s_esol, lipinski_pass, ghose_pass,
       veber_pass, egan_pass, gsk_pass, pfizer_pass, gi_absorption_screen,
       bbb_screen, descriptor_engine, descriptor_version
FROM molecular_properties WHERE phyto_id = $id LIMIT 1;";
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;

        double D(int index) => reader.IsDBNull(index) ? 0d : reader.GetDouble(index);
        int I(int index) => reader.IsDBNull(index) ? 0 : reader.GetInt32(index);
        string S(int index) => SafeString(reader, index);
        return new MolecularPropertyRecord(
            S(0), S(1), D(2), D(3), D(4), D(5), I(6), I(7), I(8), I(9),
            D(10), D(11), I(12) != 0, I(13) != 0, I(14) != 0, I(15) != 0,
            I(16) != 0, I(17) != 0, S(18), S(19), S(20), S(21));
    }

    /// <summary>
    /// Applies all selected drug-likeness rules using the bundled local descriptor cache.
    /// Multiple selected rules are combined with AND, matching the downloader's documented behavior.
    /// Compounds with no local 2D descriptor record are counted and excluded, never silently treated as failures.
    /// </summary>
    public static DrugFilterResult FilterCompoundsByRules(
        IReadOnlyList<ImppatDownloader.Compound> compounds,
        IEnumerable<string> selectedRules,
        CancellationToken cancellationToken = default)
    {
        var rules = (selectedRules ?? Array.Empty<string>())
            .Select(x => (x ?? string.Empty).Trim().ToLowerInvariant())
            .Where(x => x.Length > 0).Distinct().ToList();
        if (rules.Count == 0)
            return new DrugFilterResult(compounds.ToList(), 0);

        var validRules = new HashSet<string>(new[] { "lipinski", "ghose", "veber", "egan", "gsk", "pfizer" }, StringComparer.OrdinalIgnoreCase);
        string? invalid = rules.FirstOrDefault(x => !validRules.Contains(x));
        if (invalid != null) throw new ArgumentException("Unknown drug-likeness rule: " + invalid);

        var ids = compounds.Select(c => c.Id.Trim().ToUpperInvariant()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (ids.Count == 0) return new DrugFilterResult(new List<ImppatDownloader.Compound>(), 0);

        var flags = new Dictionary<string, bool[]>(StringComparer.OrdinalIgnoreCase);
        using var connection = OpenConnection();
        // Keep each parameterized query below SQLite's conservative parameter limit.
        const int chunkSize = 800;
        for (int offset = 0; offset < ids.Count; offset += chunkSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var chunk = ids.Skip(offset).Take(chunkSize).ToList();
            using var command = connection.CreateCommand();
            var parameters = new List<string>();
            for (int i = 0; i < chunk.Count; i++)
            {
                string parameter = "$id" + i.ToString(CultureInfo.InvariantCulture);
                parameters.Add(parameter);
                command.Parameters.AddWithValue(parameter, chunk[i]);
            }
            command.CommandText = @"
SELECT phyto_id, lipinski_pass, ghose_pass, veber_pass, egan_pass, gsk_pass, pfizer_pass
FROM molecular_properties WHERE phyto_id IN (" + string.Join(",", parameters) + ");";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                flags[reader.GetString(0)] = new[]
                {
                    reader.GetInt32(1) != 0, reader.GetInt32(2) != 0,
                    reader.GetInt32(3) != 0, reader.GetInt32(4) != 0,
                    reader.GetInt32(5) != 0, reader.GetInt32(6) != 0
                };
            }
        }

        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["lipinski"] = 0, ["ghose"] = 1, ["veber"] = 2,
            ["egan"] = 3, ["gsk"] = 4, ["pfizer"] = 5
        };
        var filtered = new List<ImppatDownloader.Compound>();
        int missing = 0;
        foreach (var compound in compounds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!flags.TryGetValue(compound.Id, out bool[]? values))
            {
                missing++;
                continue;
            }
            if (rules.All(rule => values[index[rule]]))
                filtered.Add(compound);
        }
        return new DrugFilterResult(filtered, missing);
    }

    /// <summary>Extracts one 3D SDF record from the bundled master archive.</summary>
    public static bool TryGetLocalStructureFile(string imppatId, string format, out string path)
    {
        string id = (imppatId ?? string.Empty).Trim().ToUpperInvariant();
        string ext = (format ?? string.Empty).Trim().TrimStart('.').ToLowerInvariant();
        path = string.Empty;
        if (!SafeId.IsMatch(id)) return false;

        if (ext != "sdf")
        {
            string cachedOther = Path.Combine(CacheRoot, id + "." + ext);
            if (File.Exists(cachedOther)) { path = cachedOther; return true; }
            return false;
        }

        return TryExtractIndexedSdf(id, SdfArchivePath, "structure_index", id + "_3D.sdf", out path);
    }

    /// <summary>Extracts the true 2D-coordinate SDF record supplied by the user.</summary>
    public static string? GetLocal2DSdfPath(string imppatId)
    {
        string id = (imppatId ?? string.Empty).Trim().ToUpperInvariant();
        return TryExtractIndexedSdf(id, Sdf2DArchivePath, "structure_2d_index", id + "_2D.sdf", out string path)
            ? path : null;
    }

    private static bool TryExtractIndexedSdf(
        string id, string archivePath, string indexTable, string cacheFileName, out string path)
    {
        path = string.Empty;
        if (!SafeId.IsMatch(id) || !File.Exists(archivePath)) return false;

        long offset, length;
        try
        {
            using (var connection = OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = $"SELECT byte_offset, byte_length FROM {indexTable} WHERE phyto_id = $id LIMIT 1;";
                command.Parameters.AddWithValue("$id", id);
                using var reader = command.ExecuteReader();
                if (!reader.Read()) return false;
                offset = reader.GetInt64(0);
                length = reader.GetInt64(1);
            }
        }
        catch { return false; }

        Directory.CreateDirectory(CacheRoot);
        string destination = Path.Combine(CacheRoot, cacheFileName);
        if (File.Exists(destination) && new FileInfo(destination).Length == length)
        {
            path = destination;
            return true;
        }

        if (offset < 0 || length <= 0) return false;
        string temporary = destination + ".tmp";
        try
        {
            using (var input = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                if (offset + length > input.Length)
                    throw new InvalidDataException("The bundled SDF index points outside its structure archive.");
                input.Seek(offset, SeekOrigin.Begin);
                byte[] buffer = new byte[64 * 1024];
                long remaining = length;
                while (remaining > 0)
                {
                    int read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                    if (read <= 0) throw new EndOfStreamException("The bundled SDF structure ended unexpectedly.");
                    output.Write(buffer, 0, read);
                    remaining -= read;
                }
            }
            if (File.Exists(destination)) File.Delete(destination);
            File.Move(temporary, destination);
            path = destination;
            return true;
        }
        catch
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
            return false;
        }
    }

    public static string? GetLocal2DImagePath(string imppatId) => null;
}
