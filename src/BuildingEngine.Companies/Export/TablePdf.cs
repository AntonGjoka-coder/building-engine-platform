using System.Globalization;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Writer;

namespace BuildingEngine.Companies;

/// <summary>A column of a <see cref="TablePdf"/> table: its header, its left edge (or right edge when right-aligned) and its width.</summary>
internal sealed record PdfColumn(string Header, double X, double Width, bool Right = false);

/// <summary>
/// A landscape A4 PDF of titled tables with page numbers, as Blueprice makes them. Cells are cut with "…" to fit their column. DejaVu Sans is
/// embedded for letters such as "ç" and signs such as "m²".
/// </summary>
internal sealed class TablePdf : IDisposable
{
    public const double Margin = 36;
    public const double PageWidth = 841.89;
    public const double PageHeight = 595.28;
    public const double Width = PageWidth - (2 * Margin);
    private const double Size = 8.5;
    private const double Row = 12;

    private static readonly Lazy<byte[]> Regular = new(() => Font("DejaVuSans.ttf"));
    private static readonly Lazy<byte[]> Bold = new(() => Font("DejaVuSans-Bold.ttf"));

    private readonly PdfDocumentBuilder _builder = new();
    private readonly PdfDocumentBuilder.AddedFont _regular;
    private readonly PdfDocumentBuilder.AddedFont _bold;
    private readonly List<PdfPageBuilder> _pages = [];
    private PdfPageBuilder _page = null!;
    private double _y;

    public TablePdf(string title, string subtitle)
    {
        _regular = _builder.AddTrueTypeFont(Regular.Value);
        _bold = _builder.AddTrueTypeFont(Bold.Value);
        NewPage();
        Text(title, Margin, 15, _bold);
        _y -= 22;
        Text(subtitle, Margin, 10, _regular);
        _y -= Row * 2;
    }

    public void Dispose() => _builder.Dispose();

    /// <summary>A heading and a table; the header row repeats on a new page.</summary>
    public void Table(string heading, IReadOnlyList<PdfColumn> columns, IEnumerable<IReadOnlyList<string>> rows, IReadOnlyList<string>? totals = null)
    {
        Ensure(Row * 4);
        Text(heading, Margin, 11, _bold);
        _y -= Row * 1.4;
        Cells(columns, columns.Select(c => c.Header).ToList(), _bold);
        foreach (var row in rows)
        {
            if (_y - Row < Margin)
            {
                NewPage();
                Cells(columns, columns.Select(c => c.Header).ToList(), _bold);
            }

            Cells(columns, row, _regular);
        }

        if (totals is not null)
        {
            Cells(columns, totals, _bold);
        }

        _y -= Row;
    }

    public void Paragraph(string text, double width = Width)
    {
        var line = string.Empty;
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = line.Length == 0 ? word : line + " " + word;
            if (line.Length > 0 && Measure(candidate, Size, _regular) > width)
            {
                Line(line);
                line = word;
            }
            else
            {
                line = candidate;
            }
        }

        if (line.Length > 0)
        {
            Line(line);
        }
    }

    public byte[] Build(string footer)
    {
        for (var i = 0; i < _pages.Count; i++)
        {
            var label = string.Create(CultureInfo.InvariantCulture, $"{footer} · faqja {i + 1} nga {_pages.Count}");
            _pages[i].AddText(label, 7, new PdfPoint(Margin + Width - Measure(label, 7, _regular), Margin - 14), _regular);
        }

        return _builder.Build();
    }

    /// <summary>An apartment's plan from above, in the free space on the right of the first page.</summary>
    public void Plan(Snapshot part)
    {
        var points = part.Walls.SelectMany(w => new[] { w.Start, w.End }).ToList();
        if (points.Count == 0)
        {
            return;
        }

        const double Left = Margin + 330, Side = Width - 330;
        double x0 = points.Min(p => p.X), x1 = points.Max(p => p.X), y0 = points.Min(p => p.Y), y1 = points.Max(p => p.Y), high = PageHeight - (2 * Margin) - 60;
        var scale = Math.Min(Side / Math.Max(1, x1 - x0 + 0.5), high / Math.Max(1, y1 - y0 + 0.5));
        PdfPoint At(double x, double y) => new(Left + ((x - x0 + 0.25) * scale), PageHeight - Margin - 60 - ((y1 - y + 0.25) * scale));
        var page = _pages[0];
        foreach (var w in part.Walls.Where(w => w.Length > 1e-6))
        {
            double ux = (w.End.X - w.Start.X) / w.Length, uy = (w.End.Y - w.Start.Y) / w.Length;
            PdfPoint On(double s) => At(w.Start.X + (ux * s), w.Start.Y + (uy * s));
            page.SetStrokeColor(44, 58, 77);
            var cursor = -w.Thickness / 2;
            foreach (var o in w.Openings.OrderBy(o => o.Offset))
            {
                page.DrawLine(On(cursor), On(o.Offset), w.Thickness * scale);
                cursor = o.Offset + o.Width;
            }

            page.DrawLine(On(cursor), On(w.Length + (w.Thickness / 2)), w.Thickness * scale);
            page.SetStrokeColor(74, 127, 174);
            foreach (var o in w.Openings.Where(o => o.Kind == "window"))
            {
                page.DrawLine(On(o.Offset), On(o.Offset + o.Width), 1);
            }
        }

        foreach (var r in part.Rooms)
        {
            var middle = Geometry.Middle(r.Outline);
            var at = At(middle.X, middle.Y);
            var name = r.Name ?? Costs.RoomName(r);
            page.AddText(name, 7, new PdfPoint(at.X - (Measure(name, 7, _bold) / 2), at.Y), _bold);
            var area = $"{r.Area.ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',')} m²";
            page.AddText(area, 6.5, new PdfPoint(at.X - (Measure(area, 6.5, _regular) / 2), at.Y - 9), _regular);
        }
    }

    private static byte[] Font(string name)
    {
        using var stream = typeof(TablePdf).Assembly.GetManifestResourceStream("Companies.Fonts." + name) ?? throw new InvalidOperationException($"Embedded font {name} is missing.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private void Line(string text)
    {
        Ensure(Row);
        Text(text, Margin, Size, _regular);
        _y -= Row;
    }

    private void Cells(IReadOnlyList<PdfColumn> columns, IReadOnlyList<string> values, PdfDocumentBuilder.AddedFont font)
    {
        for (var i = 0; i < columns.Count && i < values.Count; i++)
        {
            var c = columns[i];
            var text = Fit(values[i], c.Width, font);
            var x = c.Right ? Margin + c.X - Measure(text, Size, font) : Margin + c.X;
            Text(text, x, Size, font);
        }

        _y -= Row;
    }

    private void NewPage()
    {
        _page = _builder.AddPage(PageWidth, PageHeight);
        _pages.Add(_page);
        _y = PageHeight - Margin;
    }

    private void Ensure(double height)
    {
        if (_y - height < Margin)
        {
            NewPage();
        }
    }

    private string Fit(string text, double width, PdfDocumentBuilder.AddedFont font)
    {
        if (Measure(text, Size, font) <= width)
        {
            return text;
        }

        var fitted = text;
        while (fitted.Length > 1 && Measure(fitted + "…", Size, font) > width)
        {
            fitted = fitted[..^1];
        }

        return fitted.TrimEnd() + "…";
    }

    private void Text(string text, double x, double size, PdfDocumentBuilder.AddedFont font)
    {
        if (text.Length > 0)
        {
            _page.AddText(text, size, new PdfPoint(x, _y), font);
        }
    }

    private double Measure(string text, double size, PdfDocumentBuilder.AddedFont font)
    {
        if (text.Length == 0)
        {
            return 0;
        }

        var letters = _page.MeasureText(text, size, new PdfPoint(0, 0), font);
        return letters.Count == 0 ? 0 : letters.Max(l => l.EndBaseLine.X);
    }
}
