using System.Globalization;
using DocumentFormat.OpenXml.Spreadsheet;
using static BuildingEngine.Companies.ExcelFile;

namespace BuildingEngine.Companies;

/// <summary>The files a company prints, sends to its suppliers or gives to a buyer.</summary>
public static class Files
{
    private const string NoSupplier = "Pa furnitor";

    /// <summary>Numbers as people here write them: 1.234,50.</summary>
    private static readonly NumberFormatInfo Here = new() { NumberDecimalSeparator = ",", NumberGroupSeparator = "." };

    private static string N(decimal? value, string format = "#,##0.##") => value?.ToString(format, Here) ?? "";

    private static string Euro(decimal? value) => value is null ? "" : N(value, "#,##0.00") + " €";

    /// <summary>The lines that are bought, by supplier; those without one last.</summary>
    private static IEnumerable<IGrouping<string, CostLine>> Purchases(Cost cost, string? supplier) => cost.Lines.Where(l => !l.Work)
        .GroupBy(l => l.Supplier.Length > 0 ? l.Supplier : NoSupplier).Where(g => supplier is null || g.Key.Equals(supplier, StringComparison.OrdinalIgnoreCase))
        .OrderBy(g => g.Key == NoSupplier).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

    private static string Packs(CostLine l) => l is { Pack: { } pack and > 0, Quantity: { } q } && pack != 1 ? $"{N(q / pack, "#,##0")} × {N(pack)} {l.Unit}" : l.Quantity is null ? "" : $"{N(l.Quantity)} {l.Unit}";

    private static IEnumerable<(string Name, decimal Value)> Sums(Cost c)
    {
        var rates = c.Rates ?? new Rates(0, 0, 0);
        yield return ("Materiale dhe punë", c.Total);
        yield return ($"Shpenzime të përgjithshme, {N(rates.Overhead)} %", c.Overhead);
        yield return ($"Rezervë, {N(rates.Contingency)} %", c.Contingency);
        yield return ("Pa TVSH", c.Net);
        yield return ($"TVSH, {N(rates.Vat)} %", c.Vat);
        yield return (c.Vat > 0 ? "Gjithsej me TVSH" : "Gjithsej", c.Gross);
    }

    public static byte[] CostPdf(string company, Project project, Cost cost)
    {
        using var pdf = new TablePdf($"Kostoja e ndërtimit: {project.Name}", $"{company}{(project.Location.Length > 0 ? " · " + project.Location : "")} · {N(cost.GrossArea, "#,##0.0")} m² bruto");
        foreach (var missing in cost.Missing)
        {
            pdf.Paragraph("Mungon: " + missing);
        }

        IReadOnlyList<PdfColumn> columns = [new("Materiali ose puna", 0, 235), new("Sasia", 330, 90, true), new("Humbja", 390, 55, true), new("Për të blerë", 510, 115, true), new("Çmimi", 620, 100, true), new("Gjithsej", 765, 135, true)];
        foreach (var group in cost.Lines.GroupBy(l => l.Category))
        {
            pdf.Table(group.Key, columns, group.Select(l => (IReadOnlyList<string>)
                [l.Name, l.Measured > 0 ? N(l.Measured * (l.Norm ?? 1)) + " " + l.Unit : "", l.Waste > 0 ? N(l.Waste) + " %" : "", Packs(l), Euro(l.Price), Euro(l.Total)]),
                ["Gjithsej", "", "", "", "", Euro(group.Sum(l => l.Total ?? 0))]);
        }

        var sums = Sums(cost).ToList();
        pdf.Table("Përmbledhja", [new("", 0, 300), new("", 765, 200, true)], sums.SkipLast(1).Select(s => (IReadOnlyList<string>)[s.Name, Euro(s.Value)]), [sums[^1].Name, Euro(sums[^1].Value)]);
        return pdf.Build(project.Name);
    }

    public static byte[] CostExcel(Project project, Cost cost)
    {
        List<Cell[]> lines = [Row(Text("Kategoria", Heading), Text("Materiali ose puna", Heading), Text("E matur", Heading), Text("Norma", Heading), Text("Humbja %", Heading), Text("Duhet", Heading),
            Text("Paketimi", Heading), Text("Për të blerë", Heading), Text("Njësia", Heading), Text("Çmimi", Heading), Text("Gjithsej", Heading), Text("Furnitori", Heading))];
        lines.AddRange(cost.Lines.Select(l => Row(Text(l.Category), Text(l.Name), Number(l.Measured), Number(l.Norm), Number(l.Waste), Number(l.Needed ?? l.Quantity), Number(l.Pack), Number(l.Quantity), Text(l.Unit),
            Number(l.Price), l.Total is { } t ? Money(t) : Text(""), Text(l.Supplier))));
        List<Cell[]> sums = [Row(Text(project.Name, Heading)), .. Sums(cost).Select(s => Row(Text(s.Name), Money(s.Value))), Row(Text("Sipërfaqja bruto, m²"), Number(cost.GrossArea)), .. cost.Missing.Select(m => Row(Text("Mungon: " + m)))];
        return Make(new SheetOf("Përmbledhja", sums, [46, 18]), new SheetOf("Kostoja", lines, [20, 36, 12, 10, 10, 12, 10, 12, 8, 12, 14, 20]), Shopping(cost, null));
    }

    /// <summary>What to buy, for all suppliers or for one: an order to send.</summary>
    public static byte[] ShoppingExcel(Cost cost, string? supplier) => Make(Shopping(cost, supplier));

    private static SheetOf Shopping(Cost cost, string? supplier)
    {
        List<Cell[]> rows = [Row(Text("Furnitori", Heading), Text("Materiali", Heading), Text("Duhet", Heading), Text("Paketimi", Heading), Text("Paketa", Heading), Text("Për të blerë", Heading), Text("Njësia", Heading), Text("Çmimi", Heading), Text("Gjithsej", Heading))];
        foreach (var group in Purchases(cost, supplier))
        {
            rows.AddRange(group.Select(l => Row(Text(group.Key), Text(l.Name), Number(l.Needed ?? l.Quantity), Number(l.Pack), Number(l is { Pack: { } p, Quantity: { } q } ? q / p : null), Number(l.Quantity), Text(l.Unit),
                Number(l.Price), l.Total is { } t ? Money(t) : Text(""))));
            rows.Add(Row(Text(group.Key, Heading), Text("Gjithsej", Heading), Text(""), Text(""), Text(""), Text(""), Text(""), Text(""), Money(group.Sum(l => l.Total ?? 0), Sum)));
        }

        return new SheetOf("Lista e blerjes", rows, [20, 36, 12, 10, 10, 12, 8, 12, 14]);
    }

    /// <summary>One apartment on one page, for a buyer to take along.</summary>
    internal static byte[] HomePdf(string company, string project, string location, Floor floor, Apartment apartment, Snapshot part, decimal? price, string link)
    {
        using var pdf = new TablePdf($"Banesa {apartment.Code}, {project}", string.Join(" · ", new[] { company, location, floor.Name }.Where(t => t.Length > 0)));
        pdf.Table("Dhomat", [new("Dhoma", 0, 180), new("Sipërfaqja", 290, 100, true)], part.Rooms.Select(r => (IReadOnlyList<string>)[r.Name ?? Costs.RoomName(r), N((decimal)r.Area, "0.0") + " m²"]),
            ["Gjithsej", N((decimal)part.Rooms.Sum(r => r.Area), "0.0") + " m²"]);
        pdf.Paragraph(price is { } p ? $"Çmimi: {N(p, "#,##0")} €" : "Çmimi me kërkesë", 290);
        pdf.Paragraph("Shihni banesën në 3D dhe kërkoni ndryshime te faqja e kompanisë, me linkun në fund të fletës.", 290);
        pdf.Plan(part);
        return pdf.Build($"{link} · {project} · {apartment.Code}");
    }
}
