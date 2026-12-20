using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;

namespace ELB_DockTool;

/// <summary>
/// Renders the supplied IMPPAT 2D-coordinate V2000 SDF records.
/// The renderer deliberately uses the x/y coordinates from the dedicated 2D archive;
/// it does not project the 3D conformer into the preview panel.
/// </summary>
public static class ImppatStructureRenderer
{
    private sealed record Atom(double X, double Y, string Element);
    private sealed record Bond(int A, int B, int Order, int Stereo);

    public static Bitmap? RenderSdf(string sdfPath, int width = 300, int height = 220)
    {
        if (string.IsNullOrWhiteSpace(sdfPath) || !File.Exists(sdfPath) || width < 80 || height < 80)
            return null;

        string text = File.ReadAllText(sdfPath);
        string firstRecord = text.Split(new[] { "$$$$" }, StringSplitOptions.None)[0];
        string[] lines = firstRecord.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        if (lines.Length < 5) return null;

        int countsLine = Array.FindIndex(lines.Take(Math.Min(lines.Length, 8)).ToArray(),
            line => line.Contains("V2000", StringComparison.OrdinalIgnoreCase));
        if (countsLine < 0) return null;

        if (!TryIntField(lines[countsLine], 0, 3, out int atomCount) ||
            !TryIntField(lines[countsLine], 3, 3, out int bondCount) ||
            atomCount < 1 || atomCount > 5000 || bondCount < 0 || bondCount > 10000)
            return null;
        if (lines.Length < countsLine + 1 + atomCount + bondCount) return null;

        var atoms = new List<Atom>(atomCount);
        for (int i = 0; i < atomCount; i++)
        {
            string line = lines[countsLine + 1 + i];
            if (line.Length < 34) return null;
            if (!TryDoubleField(line, 0, 10, out double x) ||
                !TryDoubleField(line, 10, 10, out double y))
                return null;

            string element = line.Substring(31, 3).Trim().ToUpperInvariant();
            if (string.IsNullOrWhiteSpace(element)) return null;
            atoms.Add(new Atom(x, y, element));
        }

        var bonds = new List<Bond>(bondCount);
        int bondStart = countsLine + 1 + atomCount;
        for (int i = 0; i < bondCount; i++)
        {
            string line = lines[bondStart + i];
            if (!TryIntField(line, 0, 3, out int a) ||
                !TryIntField(line, 3, 3, out int b) ||
                !TryIntField(line, 6, 3, out int order))
                continue;
            TryIntField(line, 9, 3, out int stereo);
            a--; b--;
            if (a < 0 || b < 0 || a >= atoms.Count || b >= atoms.Count || a == b) continue;
            // Retain the MDL bond type and stereo code; do not clamp aromatic or
            // stereochemical bond values into triple bonds.
            bonds.Add(new Bond(a, b, order, stereo));
        }
        if (bonds.Count == 0) return null;

        double minX = atoms.Min(a => a.X), maxX = atoms.Max(a => a.X);
        double minY = atoms.Min(a => a.Y), maxY = atoms.Max(a => a.Y);
        double spanX = Math.Max(0.001, maxX - minX);
        double spanY = Math.Max(0.001, maxY - minY);

        const float margin = 23f;
        float availableWidth = Math.Max(10f, width - 2f * margin);
        float availableHeight = Math.Max(10f, height - 2f * margin);
        float scale = (float)Math.Min(availableWidth / spanX, availableHeight / spanY);
        // Avoid tiny linework for very elongated records while preserving aspect ratio.
        if (!float.IsFinite(scale) || scale <= 0) return null;

        double centerX = (minX + maxX) / 2.0;
        double centerY = (minY + maxY) / 2.0;
        var points = atoms.Select(a => new PointF(
            width / 2f + (float)(a.X - centerX) * scale,
            height / 2f - (float)(a.Y - centerY) * scale)).ToList();
        PointF molecularCenter = new(width / 2f, height / 2f);

        var bitmap = new Bitmap(width, height);
        using Graphics g = Graphics.FromImage(bitmap);
        g.Clear(Color.White);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        using var bondPen = new Pen(Color.FromArgb(43, 47, 54), 1.75f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };
        using var secondaryPen = new Pen(Color.FromArgb(43, 47, 54), 1.45f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };
        using var dashedPen = new Pen(Color.FromArgb(43, 47, 54), 1.5f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            DashStyle = DashStyle.Dash
        };
        using var labelFont = new Font("Segoe UI", 9.5f, FontStyle.Bold, GraphicsUnit.Point);
        using var hydrogenFont = new Font("Segoe UI", 8.5f, FontStyle.Regular, GraphicsUnit.Point);

        foreach (Bond bond in bonds)
        {
            PointF p1 = points[bond.A];
            PointF p2 = points[bond.B];
            float dx = p2.X - p1.X;
            float dy = p2.Y - p1.Y;
            float length = Math.Max(0.01f, (float)Math.Sqrt(dx * dx + dy * dy));
            float nx = -dy / length;
            float ny = dx / length;
            float midX = (p1.X + p2.X) / 2f;
            float midY = (p1.Y + p2.Y) / 2f;

            // Direct the second line of a double/aromatic bond toward the inside
            // of the molecular drawing whenever the centroid gives a clear choice.
            float toCenter = (molecularCenter.X - midX) * nx + (molecularCenter.Y - midY) * ny;
            if (toCenter < 0) { nx = -nx; ny = -ny; }
            const float offset = 2.8f;

            if (bond.Stereo == 1)
            {
                DrawSolidWedge(g, p1, p2, 5.2f);
                continue;
            }
            if (bond.Stereo == 6)
            {
                DrawHashedWedge(g, p1, p2, 5.2f, bondPen);
                continue;
            }
            if (bond.Stereo == 3 || bond.Stereo == 4)
            {
                g.DrawLine(dashedPen, p1, p2);
                continue;
            }

            switch (bond.Order)
            {
                case 2:
                    g.DrawLine(bondPen, p1, p2);
                    g.DrawLine(secondaryPen,
                        p1.X + nx * offset, p1.Y + ny * offset,
                        p2.X + nx * offset, p2.Y + ny * offset);
                    break;
                case 3:
                    g.DrawLine(bondPen, p1, p2);
                    g.DrawLine(secondaryPen,
                        p1.X + nx * offset, p1.Y + ny * offset,
                        p2.X + nx * offset, p2.Y + ny * offset);
                    g.DrawLine(secondaryPen,
                        p1.X - nx * offset, p1.Y - ny * offset,
                        p2.X - nx * offset, p2.Y - ny * offset);
                    break;
                case 4: // aromatic bond type in MDL V2000
                case 6: // single-or-aromatic
                    g.DrawLine(bondPen, p1, p2);
                    g.DrawLine(dashedPen,
                        p1.X + nx * offset, p1.Y + ny * offset,
                        p2.X + nx * offset, p2.Y + ny * offset);
                    break;
                case 5: // single-or-double
                case 7: // double-or-aromatic
                    g.DrawLine(bondPen, p1, p2);
                    g.DrawLine(dashedPen,
                        p1.X + nx * offset, p1.Y + ny * offset,
                        p2.X + nx * offset, p2.Y + ny * offset);
                    break;
                default:
                    g.DrawLine(bondPen, p1, p2);
                    break;
            }
        }

        // Standard skeletal convention: carbon and ordinary hydrogen labels are
        // omitted; heteroatoms remain explicit and colour-coded.
        foreach (int i in Enumerable.Range(0, atoms.Count))
        {
            string element = atoms[i].Element;
            if (element == "C") continue;
            if (element == "H")
            {
                // Retain hydrogens attached to heteroatoms (e.g. OH and NH groups),
                // but omit ordinary carbon-bound hydrogens as in skeletal notation.
                bool bondedToHeteroatom = bonds.Any(b =>
                    (b.A == i && atoms[b.B].Element != "C" && atoms[b.B].Element != "H") ||
                    (b.B == i && atoms[b.A].Element != "C" && atoms[b.A].Element != "H"));
                if (!bondedToHeteroatom) continue;
            }

            Color color = element switch
            {
                "O" => Color.Firebrick,
                "N" => Color.RoyalBlue,
                "S" or "SE" => Color.DarkGoldenrod,
                "P" => Color.DarkOrange,
                "F" or "CL" or "BR" or "I" => Color.SeaGreen,
                "B" => Color.DarkGreen,
                _ => Color.DarkSlateGray
            };
            using var elementBrush = new SolidBrush(color);
            string label = element.Length > 2 ? element[..2] : element;
            Font atomFont = element == "H" ? hydrogenFont : labelFont;
            SizeF size = g.MeasureString(label, atomFont);
            PointF point = points[i];
            var rect = new RectangleF(point.X - size.Width / 2f - 1.5f,
                point.Y - size.Height / 2f - 1f, size.Width + 3f, size.Height + 2f);
            g.FillRectangle(Brushes.White, rect);
            g.DrawString(label, atomFont, elementBrush,
                point.X - size.Width / 2f, point.Y - size.Height / 2f);
        }

        return bitmap;
    }

    private static void DrawSolidWedge(Graphics graphics, PointF narrow, PointF wide, float width)
    {
        float dx = wide.X - narrow.X;
        float dy = wide.Y - narrow.Y;
        float length = Math.Max(0.01f, (float)Math.Sqrt(dx * dx + dy * dy));
        float nx = -dy / length * width / 2f;
        float ny = dx / length * width / 2f;
        using var brush = new SolidBrush(Color.FromArgb(43, 47, 54));
        graphics.FillPolygon(brush, new[]
        {
            narrow,
            new PointF(wide.X + nx, wide.Y + ny),
            new PointF(wide.X - nx, wide.Y - ny)
        });
    }

    private static void DrawHashedWedge(Graphics graphics, PointF narrow, PointF wide, float width, Pen pen)
    {
        float dx = wide.X - narrow.X;
        float dy = wide.Y - narrow.Y;
        float length = Math.Max(0.01f, (float)Math.Sqrt(dx * dx + dy * dy));
        float nx = -dy / length;
        float ny = dx / length;
        for (int i = 1; i <= 7; i++)
        {
            float t = i / 8f;
            float half = width * t / 2f;
            float cx = narrow.X + dx * t;
            float cy = narrow.Y + dy * t;
            graphics.DrawLine(pen, cx - nx * half, cy - ny * half, cx + nx * half, cy + ny * half);
        }
    }

    private static bool TryIntField(string line, int start, int length, out int value)
    {
        value = 0;
        return line.Length >= start + length &&
               int.TryParse(line.Substring(start, length).Trim(), NumberStyles.Integer,
                   CultureInfo.InvariantCulture, out value);
    }

    private static bool TryDoubleField(string line, int start, int length, out double value)
    {
        value = 0;
        return line.Length >= start + length &&
               double.TryParse(line.Substring(start, length).Trim(), NumberStyles.Float,
                   CultureInfo.InvariantCulture, out value);
    }
}
