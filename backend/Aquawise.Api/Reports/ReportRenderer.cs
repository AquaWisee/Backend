using System.Globalization;
using System.Text;
using Aquawise.Api.Data;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace Aquawise.Api.Reports;

public sealed record ReportTable(string Heading, IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<string>> Rows);

/// <summary>What a report says, independent of PDF or CSV (FR-9.7: both carry the same figures).</summary>
public sealed record ReportDocument(string Title, string FacilityName, DateOnly From, DateOnly To,
    string GeneratedAtLocal, string RequestedBy, IReadOnlyList<string> Notes, IReadOnlyList<ReportTable> Tables);

public static class ReportRenderer
{
    public static (byte[] Bytes, string MimeType, string Extension) Render(ReportDocument doc, ReportFormat format) =>
        format == ReportFormat.Csv ? (Csv(doc), "text/csv", "csv") : (Pdf(doc), "application/pdf", "pdf");

    /// <summary>One CSV for the whole report: each table under its heading, a blank line between. UTF-8 with BOM for Excel.</summary>
    public static byte[] Csv(ReportDocument doc)
    {
        var sb = new StringBuilder();
        Line(sb, [$"AQUAWISE {doc.Title}"]);
        Line(sb, ["Facility", doc.FacilityName]);
        Line(sb, ["Period", $"{doc.From:yyyy-MM-dd}", $"{doc.To:yyyy-MM-dd}"]);
        Line(sb, ["Generated", doc.GeneratedAtLocal, doc.RequestedBy]);
        foreach (var note in doc.Notes) Line(sb, ["Note", note]);
        foreach (var t in doc.Tables)
        {
            sb.Append("\r\n");
            Line(sb, [t.Heading]);
            Line(sb, t.Columns);
            foreach (var row in t.Rows) Line(sb, row);
        }
        return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(sb.ToString())];
    }

    private static void Line(StringBuilder sb, IEnumerable<string> cells)
    {
        sb.Append(string.Join(',', cells.Select(Cell)));
        sb.Append("\r\n");
    }

    // RFC 4180 quoting, and no spreadsheet formulas: a text cell starting with = + - @ gets a leading '.
    internal static string Cell(string value)
    {
        if (value.Length > 0 && "=+-@\t\r".Contains(value[0]) &&
            !decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out _))
            value = "'" + value;
        return value.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? $"\"{value.Replace("\"", "\"\"")}\"" : value;
    }

    public static byte[] Pdf(ReportDocument doc) => Document.Create(c => c.Page(page =>
    {
        page.Size(PageSizes.A4.Landscape());
        page.Margin(28);
        page.DefaultTextStyle(x => x.FontSize(9));

        page.Header().Column(col =>
        {
            col.Item().Text($"AQUAWISE · {doc.Title}").FontSize(16).Bold().FontColor(Colors.Blue.Darken3);
            col.Item().Text($"{doc.FacilityName}  ·  {doc.From:yyyy-MM-dd} to {doc.To:yyyy-MM-dd}").FontSize(11);
            col.Item().Text($"Generated {doc.GeneratedAtLocal} by {doc.RequestedBy}").FontColor(Colors.Grey.Darken1);
        });

        page.Content().PaddingVertical(8).Column(col =>
        {
            foreach (var note in doc.Notes)
                col.Item().PaddingBottom(2).Text(note).Italic().FontColor(Colors.Grey.Darken2);

            foreach (var t in doc.Tables)
            {
                col.Item().PaddingTop(12).PaddingBottom(4).Text(t.Heading).FontSize(11).Bold();
                if (t.Rows.Count == 0)
                {
                    col.Item().Text("No data for this period.").FontColor(Colors.Grey.Darken1);
                    continue;
                }
                col.Item().Table(table =>
                {
                    table.ColumnsDefinition(cd =>
                    {
                        foreach (var _ in t.Columns) cd.RelativeColumn();
                    });
                    table.Header(h =>
                    {
                        foreach (var name in t.Columns)
                            h.Cell().Background(Colors.Grey.Lighten3).Padding(3).Text(name).Bold();
                    });
                    foreach (var row in t.Rows)
                    foreach (var cell in row)
                        table.Cell().BorderBottom(0.5f).BorderColor(Colors.Grey.Lighten2).Padding(3).Text(cell);
                });
            }
        });

        page.Footer().AlignRight().Text(x =>
        {
            x.Span("Page ");
            x.CurrentPageNumber();
            x.Span(" of ");
            x.TotalPages();
        });
    })).GeneratePdf();
}
