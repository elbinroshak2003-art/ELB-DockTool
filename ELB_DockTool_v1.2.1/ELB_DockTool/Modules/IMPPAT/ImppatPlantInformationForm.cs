using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace ELB_DockTool;

/// <summary>Displays the bundled plant profile and linked IMPPAT datasets for one plant.</summary>
public sealed class ImppatPlantInformationForm : Form
{
    public ImppatPlantInformationForm(ImppatLocalDatabase.PlantProfile plant)
    {
        Text = $"Plant Information — {plant.PlantName}";
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(1120, 740);
        MinimumSize = new Size(900, 600);
        BackColor = Color.FromArgb(248, 249, 252);
        Font = new Font("Segoe UI", 9F);

        var heading = new Label
        {
            Text = plant.PlantName,
            Location = new Point(18, 12),
            AutoSize = true,
            Font = new Font("Segoe UI", 16F, FontStyle.Bold),
            ForeColor = Color.FromArgb(44, 35, 67)
        };
        var subheading = new Label
        {
            Text = $"{plant.CommonName}  •  {plant.Family}  •  {plant.PlantId}",
            Location = new Point(20, 44),
            AutoSize = true,
            ForeColor = Color.FromArgb(90, 96, 108)
        };

        var tabs = new TabControl
        {
            Location = new Point(14, 76),
            Size = new Size(1080, 610),
            Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
        };

        DataGridView MakeGrid()
        {
            return new DataGridView
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                RowHeadersVisible = false,
                AutoGenerateColumns = true,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.DisplayedCellsExceptHeaders,
                BackgroundColor = Color.White,
                ForeColor = Color.FromArgb(35, 42, 54),
                GridColor = Color.FromArgb(218, 221, 229),
                BorderStyle = BorderStyle.FixedSingle,
                EnableHeadersVisualStyles = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
                {
                    BackColor = Color.FromArgb(238, 240, 245),
                    ForeColor = Color.FromArgb(35, 42, 54),
                    Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                    WrapMode = DataGridViewTriState.True
                },
                DefaultCellStyle = new DataGridViewCellStyle
                {
                    BackColor = Color.White,
                    ForeColor = Color.FromArgb(35, 42, 54),
                    SelectionBackColor = Color.FromArgb(220, 205, 245),
                    SelectionForeColor = Color.Black,
                    WrapMode = DataGridViewTriState.True
                }
            };
        }

        void AddTab(string title, DataGridView grid, object data)
        {
            var page = new TabPage(title)
            {
                BackColor = Color.FromArgb(248, 249, 252),
                Padding = new Padding(5)
            };
            grid.DataSource = data;
            page.Controls.Add(grid);
            tabs.TabPages.Add(page);
        }

        var profileRows = new[]
        {
            new { Property = "Plant identifier", Value = plant.PlantId },
            new { Property = "Scientific name", Value = plant.PlantName },
            new { Property = "Common name", Value = plant.CommonName },
            new { Property = "Family", Value = plant.Family },
            new { Property = "Group", Value = plant.Group },
            new { Property = "Kingdom", Value = plant.Kingdom },
            new { Property = "Synonymous names", Value = plant.Synonyms },
            new { Property = "IUCN category", Value = plant.IucnCategory },
            new { Property = "Systems of medicine", Value = plant.SystemOfMedicine }
        };
        AddTab("Plant Profile", MakeGrid(), profileRows);

        var uses = ImppatLocalDatabase.GetTherapeuticUses(plant.PlantId)
            .Select(x => new { PlantPart = x.PlantPart, UseIdentifier = x.UseId, TherapeuticUse = x.TherapeuticUse }).ToList();
        AddTab($"Therapeutic Uses ({uses.Count:N0})", MakeGrid(), uses);

        var formulations = ImppatLocalDatabase.GetFormulations(plant.PlantId)
            .Select(x => new
            {
                Type = x.FormulationType,
                FormulationID = x.FormulationId,
                Formulation = x.FormulationName,
                OriginalIngredient = x.IngredientOriginal,
                OriginalPlantPart = x.PlantPartOriginal,
                StandardizedIngredient = x.IngredientStandardized,
                StandardizedPlantPart = x.PlantPart,
                TraditionalUses = x.TraditionalUses,
                StandardizedUses = x.StandardizedUses,
                IMPPATIdentifiers = x.ImppatIdentifiers,
                References = x.References
            }).ToList();
        AddTab($"Herbal Formulations ({formulations.Count:N0})", MakeGrid(), formulations);

        var compounds = ImppatLocalDatabase.GetPlantCompounds(plant.PlantId)
            .Select(x => new
            {
                IMPPATIdentifier = x.PhytochemicalId,
                PubChemCID = x.PubChemCids,
                PlantPart = x.PlantPart,
                Reference = x.ReferenceId,
                HasBundled3DSDF = x.Has3DStructure ? "Yes" : "No"
            }).ToList();
        AddTab($"Phytochemicals ({compounds.Select(x => x.IMPPATIdentifier).Distinct().Count():N0})", MakeGrid(), compounds);

        var note = new Label
        {
            Text = "Chemical names are not present in the supplied dataset files. Where available, PubChem CIDs are shown as identifiers; the IMPPAT IDs are preserved. No compound names are inferred.",
            Location = new Point(18, 694),
            Size = new Size(1060, 28),
            Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
            ForeColor = Color.FromArgb(110, 90, 45),
            AutoEllipsis = true
        };

        Controls.AddRange(new Control[] { heading, subheading, tabs, note });
    }
}
