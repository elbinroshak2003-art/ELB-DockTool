using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ELB_DockTool;

internal sealed class DataClearSummary
{
    public int DeletedDirectories { get; set; }
    public int DeletedFiles { get; set; }
    public List<string> Warnings { get; } = new();
}

/// <summary>
/// Removes ELB DockTool-generated project data only. Installation files, bundled
/// scientific reference datasets, dependency environments, and external user files
/// are deliberately excluded from the deletion allow-list.
/// </summary>
internal static class AppDataCleaner
{
    public static DataClearSummary ClearGeneratedData()
    {
        var result = new DataClearSummary();
        string baseDir = Path.GetFullPath(AppServices.BaseDir)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string roamingRoot = Path.GetFullPath(AppServices.ConfigDir)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string localRoot = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        // Only dedicated ELB output/project locations belong here. Do not add the
        // application root, Data, assets, JARVIS, Dependencies, or a user-selected path.
        var managedDirectories = new List<string>
        {
            Path.Combine(baseDir, "receptors"),
            Path.Combine(baseDir, "ligands"),
            Path.Combine(baseDir, "phytochemical_library"),
            Path.Combine(baseDir, "workspace"),
            Path.Combine(baseDir, "output"),
            Path.Combine(baseDir, "IMPPAT_OUTPUT"),
            Path.Combine(baseDir, "validation"),
            Path.Combine(roamingRoot, "workspace"),
            Path.Combine(Path.GetTempPath(), "ELB-DockTool")
        };

        if (!string.IsNullOrWhiteSpace(localRoot))
        {
            managedDirectories.Add(Path.Combine(localRoot, "ELB DockTool", "IMPPAT", "StructureCache"));
            managedDirectories.Add(Path.Combine(localRoot, "ELB DockTool", "SwissADME"));
        }

        foreach (string path in managedDirectories.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                string full = Path.GetFullPath(path)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string volumeRoot = Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) ?? "";

                // Defense in depth: never recursively delete a drive root, the app
                // directory itself, the whole roaming settings root, or the temp root.
                if (string.IsNullOrWhiteSpace(full) ||
                    full.Equals(volumeRoot, StringComparison.OrdinalIgnoreCase) ||
                    full.Equals(baseDir, StringComparison.OrdinalIgnoreCase) ||
                    full.Equals(roamingRoot, StringComparison.OrdinalIgnoreCase) ||
                    full.Equals(Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                {
                    result.Warnings.Add("Safety check blocked deletion of: " + path);
                    continue;
                }

                if (!Directory.Exists(full)) continue;

                int filesInFolder = 0;
                try
                {
                    filesInFolder = Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories).Count();
                }
                catch
                {
                    // Deletion is still attempted; any access failure is reported below.
                }

                Directory.Delete(full, recursive: true);
                result.DeletedDirectories++;
                result.DeletedFiles += filesInFolder;
            }
            catch (Exception ex)
            {
                result.Warnings.Add(Path.GetFileName(path) + ": " + ex.Message);
            }
        }

        // Remove only known ELB/JARVIS scratch files from the current user's TEMP
        // root. Avoid broad patterns such as *.pdb, *.csv, *.wav, or *.log.
        string tempRoot = Path.GetFullPath(Path.GetTempPath());
        string[] tempFilePatterns =
        {
            "ELB_DockTool_*.pdbqt",
            "ELB_JARVIS_*.wav",
            "ELB_JARVIS_SPEECH_*",
            "ELB_JARVIS_TXT_*",
            "ELB_JARVIS_CAPTURE_*.wav",
            "whisper_cpp_*.zip"
        };

        foreach (string pattern in tempFilePatterns)
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(tempRoot, pattern, SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        File.Delete(file);
                        result.DeletedFiles++;
                    }
                    catch (Exception ex)
                    {
                        result.Warnings.Add(Path.GetFileName(file) + ": " + ex.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                result.Warnings.Add(pattern + ": " + ex.Message);
            }
        }

        // JARVIS voice setup uses a uniquely named extraction folder in TEMP.
        // Delete only folders created with that application-specific prefix.
        try
        {
            foreach (string directory in Directory.EnumerateDirectories(tempRoot, "whisper_cpp_extract_*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    Directory.Delete(directory, recursive: true);
                    result.DeletedDirectories++;
                }
                catch (Exception ex)
                {
                    result.Warnings.Add(Path.GetFileName(directory) + ": " + ex.Message);
                }
            }
        }
        catch (Exception ex)
        {
            result.Warnings.Add("JARVIS voice temporary folders: " + ex.Message);
        }

        // JARVIS command memory writes this one diagnostic file. Keep the voice
        // runtime and its models intact, but clear the command history log.
        try
        {
            string commandLog = Path.Combine(localRoot, "ELB-DockTool", "JARVIS", "command_snap.log");
            if (File.Exists(commandLog))
            {
                File.Delete(commandLog);
                result.DeletedFiles++;
            }
        }
        catch (Exception ex)
        {
            result.Warnings.Add("JARVIS command history: " + ex.Message);
        }

        return result;
    }
}
