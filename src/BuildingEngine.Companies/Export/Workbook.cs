using System.Globalization;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace BuildingEngine.Companies;

/// <summary>A sheet of an Excel file: its name, its rows and how wide its columns are.</summary>
internal sealed record SheetOf(string Name, IReadOnlyList<Cell[]> Rows, double[] Widths);

/// <summary>Excel files, as Blueprice makes them.</summary>
internal static class ExcelFile
{
    public const uint Plain = 0;
    public const uint Heading = 1;
    public const uint Amount = 2;
    public const uint Sum = 3;

    public static byte[] Make(params SheetOf[] sheets)
    {
        using var stream = new MemoryStream();
        using (var workbook = SpreadsheetDocument.Create(stream, DocumentFormat.OpenXml.SpreadsheetDocumentType.Workbook))
        {
            var part = workbook.AddWorkbookPart();
            part.Workbook = new Workbook(new Sheets());
            part.AddNewPart<WorkbookStylesPart>().Stylesheet = Styles();
            foreach (var sheet in sheets)
            {
                AddSheet(part, sheet.Name, [.. sheet.Rows], sheet.Widths);
            }

            part.Workbook!.Save();
        }

        return stream.ToArray();
    }

    private static void AddSheet(WorkbookPart workbook, string name, List<Cell[]> rows, double[] widths)
    {
        var part = workbook.AddNewPart<WorksheetPart>();
        var data = new SheetData();
        for (var i = 0; i < rows.Count; i++)
        {
            var row = new Row { RowIndex = (uint)(i + 1) };
            for (var j = 0; j < rows[i].Length; j++)
            {
                rows[i][j].CellReference = Column(j) + (i + 1).ToString(CultureInfo.InvariantCulture);
                row.Append(rows[i][j]);
            }

            data.Append(row);
        }

        var columns = new Columns(widths.Select((w, i) => new Column { Min = (uint)(i + 1), Max = (uint)(i + 1), Width = w, CustomWidth = true }));
        part.Worksheet = new Worksheet(columns, data);
        var sheets = workbook.Workbook!.Sheets!;
        sheets.Append(new Sheet { Id = workbook.GetIdOfPart(part), SheetId = (uint)(sheets.Count() + 1), Name = name });
    }

    private static string Column(int index)
    {
        var name = string.Empty;
        for (var n = index + 1; n > 0; n = (n - 1) / 26)
        {
            name = (char)('A' + ((n - 1) % 26)) + name;
        }

        return name;
    }

    public static Cell[] Row(params Cell[] cells) => cells;

    public static Cell Text(string text, uint style = Plain) =>
        new() { DataType = CellValues.InlineString, InlineString = new InlineString(new DocumentFormat.OpenXml.Spreadsheet.Text(text)), StyleIndex = style };

    public static Cell Number(decimal? value) => value is { } v
        ? new Cell { DataType = CellValues.Number, CellValue = new CellValue(v.ToString(CultureInfo.InvariantCulture)) }
        : Text(string.Empty);

    public static Cell Money(decimal value, uint style = Amount) =>
        new() { DataType = CellValues.Number, CellValue = new CellValue(value.ToString(CultureInfo.InvariantCulture)), StyleIndex = style };

    /// <summary>0 plain, 1 bold, 2 "#,##0.00", 3 bold "#,##0.00".</summary>
    public static Stylesheet Styles() => new(
        new DocumentFormat.OpenXml.Spreadsheet.Fonts(new Font(), new Font(new Bold())) { Count = 2 },
        new Fills(new Fill(new PatternFill { PatternType = PatternValues.None }), new Fill(new PatternFill { PatternType = PatternValues.Gray125 })) { Count = 2 },
        new Borders(new Border()) { Count = 1 },
        new CellFormats(
            new CellFormat(),
            new CellFormat { FontId = 1, ApplyFont = true },
            new CellFormat { NumberFormatId = 4, ApplyNumberFormat = true },
            new CellFormat { FontId = 1, NumberFormatId = 4, ApplyFont = true, ApplyNumberFormat = true }) { Count = 4 });
}
