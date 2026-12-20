using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ELB_DockTool
{
    /// <summary>
    /// IMPPAT phytochemical search and structure downloader.
    /// Keeps the existing filtering, property display and download behavior while
    /// using the current plant-profile/Basic Search result tables for lookup.
    /// </summary>
    public sealed class ImppatDownloader
    {
        private const string BaseUrl = "https://cb.imsc.res.in/imppat";
        private const string DruglikeUrl = BaseUrl + "/druglikeproperties/{0}";
        private const string PhyschemUrl = BaseUrl + "/physicochemicalproperties/{0}";
        private const string AdmetUrl = BaseUrl + "/admetproperties/{0}";
        private const double DefaultDelay = 0.5;

        private static readonly Dictionary<string, (string Keyword, string Pass)> FilterRows =
            new(StringComparer.OrdinalIgnoreCase)
            {
                ["lipinski"] = ("lipinski", "passed"),
                ["ghose"] = ("ghose", "passed"),
                ["veber"] = ("veber", "good"),
                ["egan"] = ("egan", "good"),
                ["gsk"] = ("gsk", "good"),
                ["pfizer"] = ("pfizer", "good")
            };

        private static readonly Dictionary<string, string> ShowLabels =
            new(StringComparer.OrdinalIgnoreCase)
            {
                ["physchem"] = "Physicochemical",
                ["druglike"] = "Drug-likeness",
                ["admet"] = "ADMET"
            };

        private static readonly Dictionary<string, string> ShowUrls =
            new(StringComparer.OrdinalIgnoreCase)
            {
                ["physchem"] = PhyschemUrl,
                ["druglike"] = DruglikeUrl,
                ["admet"] = AdmetUrl
            };

        private readonly HttpClient _http;

        public ImppatDownloader()
        {
            // HTTP is retained only for optional detailed-property and structure-page
            // requests. Plant association lookup is local-only through ImppatLocalDatabase.
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = System.Net.DecompressionMethods.GZip |
                                         System.Net.DecompressionMethods.Deflate |
                                         System.Net.DecompressionMethods.Brotli
            };
            _http = new HttpClient(handler);
            _http.Timeout = TimeSpan.FromSeconds(30);
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/140 Safari/537.36");
            _http.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
            _http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
        }

        public async Task<Dictionary<string, string>?> ParsePropertyTableAsync(string url, CancellationToken cancellationToken = default)
        {
            try
            {
                using var response = await _http.GetAsync(url, cancellationToken);
                response.EnsureSuccessStatusCode();
                string html = await response.Content.ReadAsStringAsync();
                return ParsePropertyTable(html);
            }
            catch
            {
                return null;
            }
        }

        private static Dictionary<string, string> ParsePropertyTable(string html)
        {
            var data = new Dictionary<string, string>();
            foreach (Match row in Regex.Matches(html, @"<tr\b[^>]*>(.*?)</tr>", RegexOptions.Singleline | RegexOptions.IgnoreCase))
            {
                var cells = Regex.Matches(row.Groups[1].Value, @"<td\b[^>]*>(.*?)</td>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
                if (cells.Count < 3) continue;

                string key = StripHtml(cells[0].Groups[1].Value).Trim();
                string val = StripHtml(cells[2].Groups[1].Value).Trim();

                if (!string.IsNullOrWhiteSpace(key))
                    data[key] = val;
            }
            return data;
        }

        public async Task ShowPropertiesAsync(string imphyId, IEnumerable<string> showOpts)
        {
            foreach (string tab in showOpts)
            {
                if (!ShowLabels.TryGetValue(tab, out string? label) ||
                    !ShowUrls.TryGetValue(tab, out string? template))
                    continue;

                string url = string.Format(template, Uri.EscapeDataString(imphyId));
                var data = await ParsePropertyTableAsync(url);

                Console.WriteLine($"\n  -- {label} --");
                if (data == null || data.Count == 0)
                {
                    Console.WriteLine("    (no data)");
                    continue;
                }

                foreach (var kv in data)
                    Console.WriteLine($"    {kv.Key,-55} {kv.Value}");
            }
        }

        /// <summary>
        /// Searches the read-only IMPPAT database bundled with ELB DockTool.
        /// Plant search intentionally makes no HTTP request and never opens WebView2.
        /// </summary>
        public async Task<List<Compound>> FetchPhytochemicalIdsAsync(
            string plantName, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(plantName))
                throw new ArgumentException("Enter a plant species name before searching IMPPAT.", nameof(plantName));

            int associationCount = ImppatLocalDatabase.GetAssociationCount();
            if (!ImppatLocalDatabase.IsBundleAvailable || associationCount == 0)
                throw new InvalidOperationException(
                    "The bundled IMPPAT data files are missing. Re-extract the complete ELB DockTool package and keep the Data folder beside the application executable.");

            string query = Regex.Replace(plantName.Trim(), @"\s+", " ");
            cancellationToken.ThrowIfCancellationRequested();
            List<Compound> compounds = await Task.Run(
                () => ImppatLocalDatabase.SearchPlant(query), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            Console.WriteLine($"[*] Local IMPPAT search: {query}");
            Console.WriteLine($"[+] Found {compounds.Count} unique phytochemicals from {associationCount:N0} local association rows.");
            return compounds;
        }

        public static string BuildDownloadUrl(string imphyId, string format)
        {
            return format.ToLowerInvariant() switch
            {
                "pdbqt" => $"{BaseUrl}/images/3D/PDBQT/{imphyId}_3D.pdbqt",
                "sdf" => $"{BaseUrl}/images/3D/SDF/{imphyId}_3D.sdf",
                _ => throw new ArgumentException($"Unsupported format: {format}")
            };
        }

        public async Task<string> DownloadFileAsync(string url, string dest, string? format = null, CancellationToken cancellationToken = default)
        {
            format ??= Path.GetExtension(dest).TrimStart('.').ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(format))
            {
                Console.WriteLine($"    [ERR]  {Path.GetFileName(dest)}  - structure format could not be determined");
                return "err";
            }
            if (File.Exists(dest))
            {
                Console.WriteLine($"    [skip] {Path.GetFileName(dest)}  (already downloaded)");
                return "skip";
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                string requestedId = Path.GetFileNameWithoutExtension(dest);
                if (ImppatLocalDatabase.TryGetLocalStructureFile(requestedId, format, out string localStructure))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dest))!);
                    File.Copy(localStructure, dest, overwrite: false);
                    Console.WriteLine($"    [LOCAL] {Path.GetFileName(dest)}");
                    return "ok";
                }

                using var response = await _http.GetAsync(url, cancellationToken);
                if ((int)response.StatusCode == 404)
                {
                    Console.WriteLine($"    [miss] {Path.GetFileName(dest)}  (404 - not on server)");
                    return "miss";
                }

                response.EnsureSuccessStatusCode();
                byte[] bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);

                if (!LooksLikeImppatStructure(bytes, format))
                {
                    Console.WriteLine($"    [ERR]  {Path.GetFileName(dest)}  - IMPPAT returned an invalid {format} structure");
                    return "err";
                }

                await File.WriteAllBytesAsync(dest, bytes, cancellationToken);
                Console.WriteLine($"    [OK]   {Path.GetFileName(dest)}");
                return "ok";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"    [ERR]  {Path.GetFileName(dest)}  - {ex.Message}");
                return "err";
            }
        }

        private static bool LooksLikeImppatStructure(byte[] bytes, string format)
        {
            if (bytes == null || bytes.Length < 32) return false;

            string text;
            try
            {
                text = Encoding.UTF8.GetString(bytes);
            }
            catch
            {
                return false;
            }

            // Reject HTML/error pages even if the server returned HTTP 200.
            if (Regex.IsMatch(text, @"<\s*html\b|<!doctype\s+html|<\s*body\b", RegexOptions.IgnoreCase))
                return false;

            if (string.Equals(format, "sdf", StringComparison.OrdinalIgnoreCase))
            {
                // IMPPAT 3D SDF files contain a molfile block ending in M  END
                // and a record separator.  This prevents saving an error page
                // under an .sdf filename.
                return text.Contains("M  END", StringComparison.Ordinal) &&
                       text.Contains("$$$$", StringComparison.Ordinal);
            }

            if (string.Equals(format, "pdbqt", StringComparison.OrdinalIgnoreCase))
            {
                // IMPPAT 3D PDBQT contains atom records and/or ROOT/REMARK data.
                return Regex.IsMatch(text, @"(?m)^(?:ATOM  |HETATM|ROOT|REMARK)", RegexOptions.CultureInvariant);
            }

            return false;
        }

        public async Task<Dictionary<string, bool>?> CheckDruglikenessAsync(
            string imphyId, IEnumerable<string> filters)
        {
            string url = string.Format(DruglikeUrl, Uri.EscapeDataString(imphyId));

            try
            {
                using var response = await _http.GetAsync(url);
                response.EnsureSuccessStatusCode();
                string html = await response.Content.ReadAsStringAsync();

                var results = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

                foreach (Match row in Regex.Matches(html, @"<tr\b[^>]*>(.*?)</tr>", RegexOptions.Singleline | RegexOptions.IgnoreCase))
                {
                    var cells = Regex.Matches(row.Groups[1].Value, @"<td\b[^>]*>(.*?)</td>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
                    if (cells.Count < 3) continue;

                    string propName = StripHtml(cells[0].Groups[1].Value).Trim().ToLowerInvariant();
                    string propVal = StripHtml(cells[2].Groups[1].Value).Trim().ToLowerInvariant();

                    if (propName.StartsWith("number of"))
                        continue;

                    foreach (string key in filters)
                    {
                        if (results.ContainsKey(key) || !FilterRows.TryGetValue(key, out var rule))
                            continue;

                        if (propName.Contains(rule.Keyword, StringComparison.OrdinalIgnoreCase))
                            results[key] = propVal.Contains(rule.Pass, StringComparison.OrdinalIgnoreCase);
                    }
                }

                return results;
            }
            catch
            {
                return null;
            }
        }

        private static string StripHtml(string value)
        {
            string s = Regex.Replace(value, @"<script\b[^>]*>.*?</script>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"<style\b[^>]*>.*?</style>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"<[^>]+>", " ");
            s = System.Net.WebUtility.HtmlDecode(s);
            return Regex.Replace(s, @"\s+", " ");
        }

        public async Task RunAsync(
            string? plant,
            string? id,
            IEnumerable<string>? show,
            IEnumerable<string>? filters,
            IEnumerable<string>? formats,
            bool noDownload,
            double delaySeconds = DefaultDelay)
        {
            var showOpts = (show ?? Array.Empty<string>()).Select(x => x.ToLowerInvariant()).ToList();
            var activeFilters = (filters ?? Array.Empty<string>()).Select(x => x.ToLowerInvariant()).ToList();
            var fmts = (formats ?? new[] { "pdbqt" }).Select(x => x.ToLowerInvariant()).ToList();

            if (!string.IsNullOrWhiteSpace(id))
            {
                string imphyId = id.Trim().ToUpperInvariant();
                Console.WriteLine($"\n[*] Single compound: {imphyId}");

                if (showOpts.Count > 0)
                    await ShowPropertiesAsync(imphyId, showOpts);

                if (!noDownload)
                {
                    string outDir = "IMPPAT_OUTPUT";
                    Directory.CreateDirectory(outDir);
                    Console.WriteLine();

                    foreach (string fmt in fmts)
                    {
                        string url = BuildDownloadUrl(imphyId, fmt);
                        string dest = Path.Combine(outDir, $"{imphyId}.{fmt}");
                        await DownloadFileAsync(url, dest, fmt);
                        await Delay(delaySeconds);
                    }
                }
                return;
            }

            if (string.IsNullOrWhiteSpace(plant))
                throw new ArgumentException("Either plant or id must be provided.");

            List<Compound> compounds = await FetchPhytochemicalIdsAsync(plant);
            if (compounds.Count == 0)
            {
                Console.WriteLine("[!] No compounds found. Check the plant name spelling.");
                return;
            }

            string outFolder = $"IMPPAT_{plant.Replace(' ', '_')}";
            if (!noDownload)
                Directory.CreateDirectory(outFolder);

            int ok = 0, fail = 0, skipFilter = 0;

            Console.WriteLine($"\n[*] Output folder : {outFolder}/");
            if (activeFilters.Count > 0)
                Console.WriteLine($"[*] Active filters: {string.Join(", ", activeFilters)}");
            if (showOpts.Count > 0)
                Console.WriteLine($"[*] Show tabs     : {string.Join(", ", showOpts)}");
            Console.WriteLine($"[*] Formats       : {string.Join(", ", fmts)}");
            if (noDownload)
                Console.WriteLine("[*] --no-download : structure files will NOT be saved");

            Console.WriteLine($"\n{new string('─', 55)}");

            for (int i = 0; i < compounds.Count; i++)
            {
                Compound compound = compounds[i];
                Console.WriteLine($"\n[{i + 1}/{compounds.Count}] {compound.Id}  {compound.Name}");

                if (activeFilters.Count > 0)
                {
                    var props = await CheckDruglikenessAsync(compound.Id, activeFilters);
                    await Delay(delaySeconds);

                    if (props == null)
                    {
                        Console.WriteLine("    [skip] could not fetch drug-likeness page");
                        skipFilter++;
                        continue;
                    }

                    var failed = activeFilters.Where(f => !props.TryGetValue(f, out bool passed) || !passed).ToList();
                    if (failed.Count > 0)
                    {
                        Console.WriteLine($"    [skip] failed: {string.Join(", ", failed)}");
                        skipFilter++;
                        continue;
                    }

                    Console.WriteLine($"    [pass] {string.Join(", ", activeFilters)}");
                }

                if (showOpts.Count > 0)
                {
                    await ShowPropertiesAsync(compound.Id, showOpts);
                    await Delay(delaySeconds);
                }

                if (!noDownload)
                {
                    foreach (string fmt in fmts)
                    {
                        string url = BuildDownloadUrl(compound.Id, fmt);
                        string dest = Path.Combine(outFolder, $"{compound.Id}.{fmt}");
                        string result = await DownloadFileAsync(url, dest, fmt);
                        if (result == "ok") ok++;
                        else if (result is "miss" or "err") fail++;
                        await Delay(delaySeconds);
                    }
                }
            }

            Console.WriteLine($"\n{new string('=', 55)}");
            Console.WriteLine($"Plant      : {plant}");
            if (!noDownload)
            {
                Console.WriteLine($"Downloaded : {ok}");
                Console.WriteLine($"Missing    : {fail}");
            }
            Console.WriteLine($"Filtered   : {skipFilter}");
            Console.WriteLine(new string('=', 55));
        }

        private static Task Delay(double seconds)
        {
            if (seconds <= 0) return Task.CompletedTask;
            return Task.Delay(TimeSpan.FromSeconds(seconds));
        }


        public sealed record DetailRow(string Topic, string Value);
        public sealed class DetailedCompoundInfo
        {
            public List<KeyValuePair<string, string>> Summary { get; } = new();
            public List<KeyValuePair<string, string>> Physicochemical { get; } = new();
            public List<KeyValuePair<string, string>> DrugLikeness { get; } = new();
            public List<KeyValuePair<string, string>> ADMET { get; } = new();
            public List<DetailRow> PaDEL { get; } = new();
            public List<DetailRow> Targets { get; } = new();
            public List<DetailRow> Bioactivity { get; } = new();
            public string SourceNote { get; set; } = "Source: bundled IMPPAT datasets";
        }

        public Task<DetailedCompoundInfo> FetchDetailedCompoundInfoAsync(string imphyId)
        {
            string id = (imphyId ?? string.Empty).Trim().ToUpperInvariant();
            if (!Regex.IsMatch(id, @"^(?:IMPHY\d+|IMPPAT3_PHYID\d+)$", RegexOptions.IgnoreCase))
                throw new ArgumentException("Invalid IMPPAT phytochemical identifier.");

            var result = new DetailedCompoundInfo
            {
                SourceNote = "Offline analysis from the bundled IMPPAT datasets and RDKit-calculated descriptors. " +
                             "SwissADME result rows are shown only when a structure-matched bundled reference result or a previously saved local report is available; no ADME values are fabricated. " +
                             "PaDEL descriptors are calculated separately by the PaDEL-Descriptor engine when configured."
            };

            string cids = ImppatLocalDatabase.GetPubChemCids(id);
            result.Summary.Add(new KeyValuePair<string, string>("IMPPAT identifier", id));
            result.Summary.Add(new KeyValuePair<string, string>("PubChem CID reference(s)",
                string.IsNullOrWhiteSpace(cids) ? "Not present in supplied association data" : cids.Replace("|", ", ")));
            result.Summary.Add(new KeyValuePair<string, string>("Bundled 2D structure",
                ImppatLocalDatabase.GetLocal2DSdfPath(id) != null ? "Available (true 2D coordinates)" : "Not included for this identifier"));
            result.Summary.Add(new KeyValuePair<string, string>("Bundled 3D structure",
                ImppatLocalDatabase.TryGetLocalStructureFile(id, "sdf", out _) ? "Available" : "Not included for this identifier"));

            var cached = ImppatLocalDatabase.GetMolecularProperties(id);
            if (cached != null)
            {
                if (!string.IsNullOrWhiteSpace(cached.CanonicalSmiles))
                    result.Summary.Add(new KeyValuePair<string, string>("Canonical SMILES (RDKit)", cached.CanonicalSmiles));

                result.Physicochemical.AddRange(new[]
                {
                    new KeyValuePair<string, string>("Molecular weight (g/mol)", cached.MolecularWeight.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                    new KeyValuePair<string, string>("cLogP (RDKit)", cached.LogP.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                    new KeyValuePair<string, string>("Molar refractivity", cached.MolarRefractivity.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                    new KeyValuePair<string, string>("Topological polar surface area (A^2)", cached.Tpsa.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                    new KeyValuePair<string, string>("Hydrogen-bond acceptors", cached.Hba.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    new KeyValuePair<string, string>("Hydrogen-bond donors", cached.Hbd.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    new KeyValuePair<string, string>("Rotatable bonds", cached.RotatableBonds.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    new KeyValuePair<string, string>("Heavy atoms", cached.HeavyAtoms.ToString(System.Globalization.CultureInfo.InvariantCulture))
                });
                result.DrugLikeness.AddRange(BuildDrugLikenessRows(cached));
                var swissAdmeRows = SwissAdmeResultStore.GetRowsForCompound(id, cached.CanonicalSmiles);
                if (swissAdmeRows.Count > 0)
                    result.ADMET.AddRange(swissAdmeRows);
                else
                {
                    string cacheError = SwissAdmeResultStore.GetReferenceLoadError();
                    string status = string.IsNullOrWhiteSpace(cacheError)
                        ? "No SwissADME report is stored for this compound."
                        : "The bundled SwissADME reference cache could not be read: " + cacheError;
                    result.ADMET.Add(new KeyValuePair<string, string>("SwissADME report status", status));
                }
            }
            else
            {
                result.Summary.Add(new KeyValuePair<string, string>("Descriptor availability", "No bundled 2D descriptor record for this identifier."));
            }

            result.Targets.AddRange(ImppatLocalDatabase.GetLocalTargetRows(id));
            result.Bioactivity.AddRange(ImppatLocalDatabase.GetLocalBioactivityRows(id));
            return Task.FromResult(result);
        }

        private static List<KeyValuePair<string, string>> BuildDrugLikenessRows(
            ImppatLocalDatabase.MolecularPropertyRecord p)
        {
            string pass(bool value) => value ? "PASS" : "FAIL";
            string f(double value) => value.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
            return new List<KeyValuePair<string, string>>
            {
                new("Lipinski Rule of Five",
                    $"{pass(p.LipinskiPass)} - Strict screen (0 violations required). Actual: molecular weight {f(p.MolecularWeight)} g/mol (limit <= 500); cLogP {f(p.LogP)} (<= 5); H-bond donors {p.Hbd} (<= 5); H-bond acceptors {p.Hba} (<= 10)."),
                new("Ghose filter",
                    $"{pass(p.GhosePass)} - Actual: MW {f(p.MolecularWeight)} g/mol; cLogP {f(p.LogP)}; molar refractivity {f(p.MolarRefractivity)}; heavy atoms {p.HeavyAtoms}. Required ranges: MW 160-480; cLogP -0.4 to 5.6; refractivity 40-130; heavy atoms 20-70."),
                new("Veber filter",
                    $"{pass(p.VeberPass)} - Actual: rotatable bonds {p.RotatableBonds}; polar surface area (TPSA) {f(p.Tpsa)} A^2. Required: rotatable bonds <= 10 and TPSA <= 140 A^2."),
                new("Egan filter",
                    $"{pass(p.EganPass)} - Actual: cLogP {f(p.LogP)}; polar surface area (TPSA) {f(p.Tpsa)} A^2. Required: cLogP -1.0 to 5.88 and TPSA <= 131.6 A^2."),
                new("GSK 4/400 rule",
                    $"{pass(p.GskPass)} - Actual: molecular weight {f(p.MolecularWeight)} g/mol and cLogP {f(p.LogP)}. Required: MW <= 400 g/mol and cLogP <= 4."),
                new("Pfizer 3/75 alert",
                    $"{(p.PfizerPass ? "NO ALERT (PASS)" : "ALERT (FAIL)")} | Actual: cLogP {f(p.LogP)}, TPSA {f(p.Tpsa)} A^2. Alert region: cLogP > 3 AND TPSA < 75 A^2.")
            };
        }


        private async Task<string> GetStringAsync(string url)
        {
            Exception? last = null;
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.Referrer = new Uri(BaseUrl + "/");
                    using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead);
                    response.EnsureSuccessStatusCode();
                    return await response.Content.ReadAsStringAsync();
                }
                catch (Exception ex)
                {
                    last = ex;
                    // HTTP 403 is an explicit access denial (often an automated-request
                    // challenge), not a transient network error. Do not waste time retrying it.
                    if (ex is HttpRequestException httpEx &&
                        httpEx.StatusCode == System.Net.HttpStatusCode.Forbidden)
                        break;
                    if (attempt < 3)
                        await Task.Delay(350 * attempt);
                }
            }
            throw new HttpRequestException($"Unable to retrieve IMPPAT page: {url}", last);
        }

        private readonly record struct PropertyRow(string Key, string Value, string Tool);

        private static List<PropertyRow> ParseSectionRows(string html, string sectionHeading)
        {
            var rows = new List<PropertyRow>();
            if (string.IsNullOrWhiteSpace(html) || string.IsNullOrWhiteSpace(sectionHeading))
                return rows;

            // IMPPAT pages place each property table immediately after a visible
            // section heading. Restrict parsing to that section so hidden tables,
            // navigation tables, or unrelated metadata cannot contaminate results.
            var heading = Regex.Match(
                html,
                $@"<h[1-6][^>]*>\s*{Regex.Escape(sectionHeading)}\s*</h[1-6]>",
                RegexOptions.Singleline | RegexOptions.IgnoreCase);

            string section = heading.Success
                ? html[(heading.Index + heading.Length)..]
                : html;

            if (heading.Success)
            {
                var nextHeading = Regex.Match(
                    section,
                    @"<h[1-6][^>]*>.*?</h[1-6]>",
                    RegexOptions.Singleline | RegexOptions.IgnoreCase);
                if (nextHeading.Success)
                    section = section[..nextHeading.Index];
            }

            foreach (Match row in Regex.Matches(section, @"<tr\b[^>]*>(.*?)</tr>", RegexOptions.Singleline | RegexOptions.IgnoreCase))
            {
                var cells = Regex.Matches(
                    row.Groups[1].Value,
                    @"<(?:td|th)\b[^>]*>(.*?)</(?:td|th)>",
                    RegexOptions.Singleline | RegexOptions.IgnoreCase);

                if (cells.Count < 2) continue;

                var values = new List<string>();
                foreach (Match cell in cells)
                {
                    string cellValue = StripHtml(cell.Groups[1].Value).Trim();
                    if (!string.IsNullOrWhiteSpace(cellValue))
                        values.Add(cellValue);
                }

                if (values.Count < 2) continue;

                string key = values[0];
                string tool = values.Count >= 3 ? values[1] : "";
                string value = values[^1];

                if (string.Equals(key, "Property name", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, "Tool", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(value, "Property value", StringComparison.OrdinalIgnoreCase))
                    continue;

                rows.Add(new PropertyRow(key, value, tool));
            }

            return rows;
        }

        private static List<PropertyRow> ParseAllThreeColumnRows(string html)
        {
            var rows = new List<PropertyRow>();
            foreach (Match row in Regex.Matches(html, @"<tr\b[^>]*>(.*?)</tr>", RegexOptions.Singleline | RegexOptions.IgnoreCase))
            {
                var cells = Regex.Matches(
                    row.Groups[1].Value,
                    @"<(?:td|th)\b[^>]*>(.*?)</(?:td|th)>",
                    RegexOptions.Singleline | RegexOptions.IgnoreCase);

                if (cells.Count < 3) continue;

                string key = StripHtml(cells[0].Groups[1].Value).Trim();
                string tool = StripHtml(cells[1].Groups[1].Value).Trim();
                string value = StripHtml(cells[cells.Count - 1].Groups[1].Value).Trim();

                // Some IMPPAT tables contain a header cell or an empty helper
                // column. Pick the last non-empty cell as the property value.
                if (string.IsNullOrWhiteSpace(value) && cells.Count > 3)
                {
                    for (int i = cells.Count - 1; i >= 2; i--)
                    {
                        string candidate = StripHtml(cells[i].Groups[1].Value).Trim();
                        if (!string.IsNullOrWhiteSpace(candidate))
                        {
                            value = candidate;
                            break;
                        }
                    }
                }

                if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value))
                    continue;

                if (key.Equals("Property name", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("Tool", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("Descriptor", StringComparison.OrdinalIgnoreCase))
                    continue;

                rows.Add(new PropertyRow(key, value, tool));
            }
            return rows;
        }

        private static bool IsPaDELRow(PropertyRow row) =>
            row.Tool.Equals("PaDEL", StringComparison.OrdinalIgnoreCase);

        private static List<DetailRow> ParseTargetRows(string html)
        {
            var rows = new List<DetailRow>();
            foreach (Match row in Regex.Matches(html, @"<tr\b[^>]*>(.*?)</tr>", RegexOptions.Singleline | RegexOptions.IgnoreCase))
            {
                var cells = Regex.Matches(row.Groups[1].Value, @"<(?:td|th)\b[^>]*>(.*?)</(?:td|th)>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
                if (cells.Count < 3) continue;

                string proteinId = StripHtml(cells[0].Groups[1].Value).Trim();
                string symbol = StripHtml(cells[1].Groups[1].Value).Trim();
                string score = StripHtml(cells[2].Groups[1].Value).Trim();

                if (!proteinId.StartsWith("ENSP", StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(symbol) || string.IsNullOrWhiteSpace(score))
                    continue;

                rows.Add(new DetailRow(
                    symbol,
                    $"Combined score: {score}  •  Protein identifier: {proteinId}"));
            }
            return rows;
        }

        private static List<DetailRow> ParsePaDELRows(string html)
        {
            var rows = new List<DetailRow>();
            foreach (Match row in Regex.Matches(html, @"<tr\b[^>]*>(.*?)</tr>", RegexOptions.Singleline | RegexOptions.IgnoreCase))
            {
                var cells = Regex.Matches(
                    row.Groups[1].Value,
                    @"<(?:td|th)\b[^>]*>(.*?)</(?:td|th)>",
                    RegexOptions.Singleline | RegexOptions.IgnoreCase);

                if (cells.Count < 6) continue;

                string tool = StripHtml(cells[0].Groups[1].Value).Trim();
                if (!tool.Equals("PaDEL", StringComparison.OrdinalIgnoreCase))
                    continue;

                string descriptor = StripHtml(cells[2].Groups[1].Value).Trim();
                string result = StripHtml(cells[cells.Count - 1].Groups[1].Value).Trim();

                if (string.IsNullOrWhiteSpace(descriptor) || string.IsNullOrWhiteSpace(result))
                    continue;

                if (descriptor.Equals("Descriptor", StringComparison.OrdinalIgnoreCase))
                    continue;

                rows.Add(new DetailRow(descriptor, result));
            }
            return rows;
        }

        private static bool IsPhysicochemicalProperty(string key)
        {
            string k = key.ToLowerInvariant();
            return k.Contains("molecular weight") ||
                   k == "log p" ||
                   k.Contains("topological polar surface area") ||
                   k.Contains("hydrogen bond acceptors") ||
                   k.Contains("hydrogen bond donors") ||
                   k.Contains("carbon atoms") ||
                   k.Contains("heavy atoms") ||
                   k.Contains("heteroatoms") ||
                   k.Contains("nitrogen atoms") ||
                   k.Contains("sulfur atoms") ||
                   k.Contains("chiral carbon") ||
                   k.Contains("stereochemical complexity") ||
                   k.Contains("sp hybridized") ||
                   k.Contains("shape complexity") ||
                   k.Contains("rotatable bonds") ||
                   k.Contains("aliphatic carbocycles") ||
                   k.Contains("aliphatic heterocycles") ||
                   k.Contains("aliphatic rings") ||
                   k.Contains("aromatic carbocycles") ||
                   k.Contains("aromatic heterocycles") ||
                   k.Contains("aromatic rings") ||
                   k.Contains("saturated carbocycles") ||
                   k.Contains("saturated heterocycles") ||
                   k.Contains("saturated rings") ||
                   k.Contains("smallest set of smallest rings") ||
                   k.Contains("total number of rings");
        }

        private static bool IsDrugLikenessProperty(string key)
        {
            string k = key.ToLowerInvariant();
            return k.Contains("lipinski") ||
                   k.Contains("ghose") ||
                   k.Contains("veber") ||
                   k.Contains("egan") ||
                   k.Contains("gsk") ||
                   k.Contains("pfizer") ||
                   k.Contains("quantitative estimate of drug-likeness") ||
                   k.Contains("qed");
        }

        private static bool IsAdmetProperty(string key)
        {
            string k = key.ToLowerInvariant();
            return k.Contains("bioavailability score") ||
                   k.Contains("solubility class [esol]") ||
                   k.Contains("solubility class [silicos-it]") ||
                   k.Contains("blood brain barrier") ||
                   k.Contains("gastrointestinal absorption") ||
                   k.Contains("log kp") || k.Contains("skin permeation") ||
                   k.Contains("pains structural alerts") ||
                   k.Contains("brenk structural alerts") ||
                   k.Contains("cyp1a2 inhibitor") ||
                   k.Contains("cyp2c19 inhibitor") ||
                   k.Contains("cyp2c9 inhibitor") ||
                   k.Contains("cyp2d6 inhibitor") ||
                   k.Contains("cyp3a4 inhibitor") ||
                   k.Contains("p-glycoprotein substrate");
        }

        private static void ParseSummaryFromDetailedPage(string html, List<KeyValuePair<string, string>> rows)
        {
            if (rows == null || string.IsNullOrWhiteSpace(html))
                return;

            string text = StripHtmlWithLineBreaks(html);
            var lines = text
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(x => Regex.Replace(x, @"\s+", " ").Trim())
                .Where(x => x.Length > 0)
                .ToList();

            // IMPPAT's detailed page is organized as labeled summary fields.
            // Preserve the published field names and values; do not manufacture
            // values when a field is absent.
            string[] labels =
            {
                "IMPPAT Phytochemical identifier",
                "Phytochemical name",
                "Synonymous chemical names",
                "External chemical identifiers",
                "SMILES",
                "InChI",
                "InChIKey",
                "DeepSMILES",
                "Functional groups",
                "Scaffold Graph/Node/Bond level",
                "Scaffold Graph/Node level",
                "Scaffold Graph level",
                "ClassyFire Kingdom",
                "ClassyFire Superclass",
                "ClassyFire Class",
                "ClassyFire Subclass",
                "NP Classifier Biosynthetic pathway",
                "NP Classifier Superclass",
                "NP Classifier Class",
                "NP-Likeness score"
            };

            foreach (string label in labels)
            {
                string? value = ExtractLabeledValue(lines, label);
                if (!string.IsNullOrWhiteSpace(value))
                    AddUnique(rows, label, value);
            }

            // IMPPAT has used more than one HTML layout for the structure-information
            // block.  In some layouts the stripped text leaves "SMILES:" embedded in
            // another line, so the line-based extractor above can miss it.  Recover
            // SMILES directly from the normalized text as a safe fallback.
            if (!rows.Any(x => x.Key.Equals("SMILES", StringComparison.OrdinalIgnoreCase)))
            {
                Match inlineSmiles = Regex.Match(
                    text,
                    @"(?im)\bSMILES\s*:\s*(?<value>[^\r\n]+)");

                if (inlineSmiles.Success)
                {
                    string value = inlineSmiles.Groups["value"].Value.Trim();
                    if (!string.IsNullOrWhiteSpace(value))
                        AddUnique(rows, "SMILES", value);
                }
                else
                {
                    Match splitSmiles = Regex.Match(
                        text,
                        @"(?ims)\bSMILES\s*:\s*\r?\n\s*(?<value>[^\r\n]+)");

                    if (splitSmiles.Success)
                    {
                        string value = splitSmiles.Groups["value"].Value.Trim();
                        if (!string.IsNullOrWhiteSpace(value))
                            AddUnique(rows, "SMILES", value);
                    }
                }
            }
        }

        private static string? ExtractLabeledValue(List<string> lines, string label)
        {
            for (int i = 0; i < lines.Count; i++)
            {
                string line = lines[i];

                if (line.StartsWith(label + ":", StringComparison.OrdinalIgnoreCase))
                    return line[(label.Length + 1)..].Trim();

                if (line.Equals(label, StringComparison.OrdinalIgnoreCase))
                {
                    // Prefer the following non-heading/non-empty line.
                    for (int j = i + 1; j < lines.Count; j++)
                    {
                        string next = lines[j];
                        if (next.Length == 0) continue;
                        if (next.EndsWith(":", StringComparison.Ordinal)) continue;
                        return next;
                    }
                }
            }

            return null;
        }

        private static void AddUnique(List<KeyValuePair<string, string>> rows, string key, string value)
        {
            if (!rows.Any(x => x.Key.Equals(key, StringComparison.OrdinalIgnoreCase)))
                rows.Add(new KeyValuePair<string, string>(key, value));
        }

        private static string StripHtmlWithLineBreaks(string value)
        {
            string s = Regex.Replace(value, @"<script\b[^>]*>.*?</script>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"<style\b[^>]*>.*?</style>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"<(?:br|/p|/div|/tr|/li|/h[1-6])\s*/?>", "\n", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"<[^>]+>", " ");
            s = System.Net.WebUtility.HtmlDecode(s);
            s = Regex.Replace(s, @"[ \t]+\n", "\n");
            s = Regex.Replace(s, @"\n{3,}", "\n\n");
            return s.Trim();
        }

        private static string CleanInline(string value)
        {
            return Regex.Replace(value.Replace("\r", " ").Replace("\n", " "), @"\s+", " ").Trim();
        }

        public sealed record Compound(string Id, string Name);
    }
}
