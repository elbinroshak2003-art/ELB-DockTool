using System.Text;

namespace ELB_DockTool;

/// <summary>Parses a user-exported SwissADME CSV file without contacting the website.</summary>
public static class SwissAdmeExchange
{
    public sealed record CsvRecord(string MoleculeLabel, string Smiles, List<KeyValuePair<string, string>> Properties);

    public static List<KeyValuePair<string, string>> ParseSwissAdmeTsv(string tsv)
    {
        var lines = (tsv ?? string.Empty).Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length < 2) return new();
        var headers = lines[0].Split('\t');
        var values = lines[1].Split('\t');
        var rows = new List<KeyValuePair<string, string>>();
        for (int i = 0; i < headers.Length && i < values.Length; i++)
        {
            string key = headers[i].Trim().TrimStart('#');
            if (key.Length == 0) continue;
            rows.Add(new(key, string.IsNullOrWhiteSpace(values[i]) ? "Not reported" : values[i].Trim()));
        }
        return rows;
    }

    public static List<CsvRecord> ParseSwissAdmeCsv(string csv)
    {
        var table = ParseCsvMatrix(csv);
        if (table.Count < 2) return new();

        var headers = table[0].Select((h, i) => (Header: (h ?? string.Empty).Trim().TrimStart('\uFEFF').Trim().TrimStart('#').Trim(), Index: i)).ToList();
        int moleculeIndex = FindHeader(headers, "Molecule", "Chemical_Name", "Chemical name", "Chemical", "Compound", "Name");
        int smilesIndex = FindHeader(headers, "SMILES", "Canonical SMILES", "CanonicalSMILES", "SMILES notation", "Canonical SMILE");
        bool hasSwissAdmeFields = headers.Any(h => new[] { "MW", "TPSA", "Consensus Log P", "GI absorption", "BBB permeant", "Synthetic Accessibility" }
            .Any(name => h.Header.Equals(name, StringComparison.OrdinalIgnoreCase)));
        if ((!hasSwissAdmeFields) || (moleculeIndex < 0 && smilesIndex < 0)) return new();
        var output = new List<CsvRecord>();

        foreach (var data in table.Skip(1))
        {
            if (data.All(string.IsNullOrWhiteSpace)) continue;
            string molecule = GetCell(data, moleculeIndex);
            string smiles = GetCell(data, smilesIndex);
            var pairs = new List<KeyValuePair<string, string>>();
            foreach (var header in headers)
            {
                if (header.Header.Length == 0) continue;
                // Molecule labels and canonical SMILES identify the request; they are
                // metadata, not ADME output parameters. Preserve every other column.
                if (header.Index == moleculeIndex || header.Index == smilesIndex) continue;
                string value = GetCell(data, header.Index);
                pairs.Add(new KeyValuePair<string, string>(header.Header,
                    string.IsNullOrWhiteSpace(value) ? "Not reported" : value.Trim()));
            }
            if (pairs.Count > 0)
                output.Add(new CsvRecord(molecule, smiles, pairs));
        }
        return output;
    }

    private static int FindHeader(List<(string Header, int Index)> headers, params string[] names)
    {
        foreach (string name in names)
        {
            var found = headers.FirstOrDefault(x => x.Header.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(found.Header)) return found.Index;
        }
        return -1;
    }

    private static string GetCell(List<string> row, int index) => index >= 0 && index < row.Count ? row[index] ?? string.Empty : string.Empty;

    // RFC-4180-style CSV reader; handles quoted commas, escaped quotes and newlines.
    private static List<List<string>> ParseCsvMatrix(string text)
    {
        var rows = new List<List<string>>();
        if (string.IsNullOrEmpty(text)) return rows;
        var row = new List<string>();
        var field = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (quoted)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                    else quoted = false;
                }
                else field.Append(ch);
                continue;
            }
            if (ch == '"' && field.Length == 0) { quoted = true; continue; }
            if (ch == ',') { row.Add(field.ToString()); field.Clear(); continue; }
            if (ch == '\r' || ch == '\n')
            {
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(field.ToString()); field.Clear();
                if (row.Any(x => x.Length > 0)) rows.Add(row);
                row = new List<string>();
                continue;
            }
            field.Append(ch);
        }
        row.Add(field.ToString());
        if (row.Any(x => x.Length > 0)) rows.Add(row);
        return rows;
    }
}
