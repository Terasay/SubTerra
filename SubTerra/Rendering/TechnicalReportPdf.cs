using System.Globalization;
using System.IO;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Shapes;
using MigraDoc.Rendering;

namespace SubTerra.Rendering;

internal sealed record ReportPicture(byte[] Png, double AspectRatio);
internal sealed record ReportSection(string Title, string[] Lines);
internal sealed record TechnicalReport(string ProjectName, DateTimeOffset ExportedAt, string[] Overview,
    ReportSection[] Sections, ReportPicture? View, byte[]? PlanPng);

internal static class TechnicalReportPdf
{
    internal static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("ru-RU");
    private static readonly Color Ink = Color.FromRgb(24, 40, 57);
    private static readonly Color Secondary = Color.FromRgb(68, 87, 107);
    private static readonly Color Accent = Color.FromRgb(22, 91, 128);
    private static readonly Color Rule = Color.FromRgb(188, 204, 216);

    public static void Write(Stream output, TechnicalReport report, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var document = new Document();
        document.Info.Title = $"SubTerra - технический отчёт - {report.ProjectName}";
        document.Info.Author = "SubTerra";
        var normal = document.Styles[StyleNames.Normal]!;
        normal.Font.Name = "Segoe UI";
        normal.Font.Size = 10;
        normal.Font.Color = Ink;
        normal.ParagraphFormat.SpaceAfter = Unit.FromPoint(6);
        normal.ParagraphFormat.LineSpacing = Unit.FromPoint(15);
        normal.ParagraphFormat.LineSpacingRule = LineSpacingRule.AtLeast;
        var title = document.Styles[StyleNames.Heading1]!;
        title.Font.Size = 25;
        title.Font.Bold = true;
        title.Font.Color = Ink;
        title.ParagraphFormat.SpaceAfter = Unit.FromPoint(9);
        title.ParagraphFormat.KeepWithNext = true;
        var heading = document.Styles[StyleNames.Heading2]!;
        heading.Font.Size = 14;
        heading.Font.Bold = true;
        heading.Font.Color = Accent;
        heading.ParagraphFormat.SpaceBefore = Unit.FromPoint(11);
        heading.ParagraphFormat.SpaceAfter = Unit.FromPoint(5);
        heading.ParagraphFormat.KeepWithNext = true;

        var overview = StartSection(document);
        overview.AddParagraph("Технический отчёт", StyleNames.Heading1);
        var identity = overview.AddParagraph();
        identity.AddFormattedText(report.ProjectName, TextFormat.Bold);
        identity.AddLineBreak();
        identity.AddText(report.ExportedAt.ToString("dd.MM.yyyy HH:mm zzz", Culture));
        identity.Format.Font.Color = Secondary;
        overview.AddParagraph("Сводка проекта", StyleNames.Heading2);
        foreach (var line in report.Overview) overview.AddParagraph(line);
        overview.AddParagraph("Вид проекта в 3D", StyleNames.Heading2);
        if (report.View is { } view)
        {
            AddImage(overview, view, maxWidthMm: 174, maxHeightMm: 135);
            overview.AddParagraph("Ракурс и слои на момент экспорта.").Format.Font.Color = Secondary;
        }
        else overview.AddParagraph("Снимок 3D-вида недоступен.");

        if (report.PlanPng is { } plan)
        {
            token.ThrowIfCancellationRequested();
            var sheet = StartSection(document, landscape: true);
            // Use the PNG's native print dimensions so its stated scale stays accurate at 100%.
            var drawing = sheet.AddImage("base64:" + Convert.ToBase64String(plan));
            drawing.LockAspectRatio = true;
            drawing.Width = Unit.FromInch(RoomPlanPng.PixelWidth / RoomPlanPng.Dpi);
            drawing.RelativeHorizontal = RelativeHorizontal.Page;
            drawing.RelativeVertical = RelativeVertical.Page;
            drawing.Left = ShapePosition.Center;
            drawing.Top = ShapePosition.Center;
            drawing.WrapFormat.Style = WrapStyle.Through;
        }

        var details = StartSection(document);
        details.AddParagraph("Данные и результаты", StyleNames.Heading1);
        foreach (var section in report.Sections)
        {
            token.ThrowIfCancellationRequested();
            details.AddParagraph(section.Title, StyleNames.Heading2);
            foreach (var line in section.Lines) details.AddParagraph(line);
        }

        token.ThrowIfCancellationRequested();
        var renderer = new PdfDocumentRenderer { Document = document };
        renderer.RenderDocument();
        using var pdf = renderer.PdfDocument;
        token.ThrowIfCancellationRequested();
        pdf.Save(output, closeStream: false);
    }

    private static Section StartSection(Document document, bool landscape = false)
    {
        var section = document.AddSection();
        section.PageSetup.PageFormat = PageFormat.A4;
        section.PageSetup.Orientation = landscape ? Orientation.Landscape : Orientation.Portrait;
        section.PageSetup.LeftMargin = section.PageSetup.RightMargin = Unit.FromMillimeter(18);
        section.PageSetup.TopMargin = Unit.FromMillimeter(18);
        section.PageSetup.BottomMargin = Unit.FromMillimeter(16);
        section.PageSetup.HeaderDistance = Unit.FromMillimeter(8);
        section.PageSetup.FooterDistance = Unit.FromMillimeter(7);

        var header = section.Headers.Primary.AddParagraph();
        var footer = section.Footers.Primary.AddParagraph();
        if (landscape) return section;

        header.AddText("SUBTERRA  /  ТЕХНИЧЕСКИЙ ОТЧЁТ");
        header.Format.Font.Size = 8;
        header.Format.Font.Bold = true;
        header.Format.Font.Color = Accent;
        header.Format.Borders.Bottom.Color = Rule;
        header.Format.Borders.Bottom.Width = Unit.FromPoint(.5);

        footer.Format.Alignment = ParagraphAlignment.Right;
        footer.Format.Font.Size = 8;
        footer.Format.Font.Color = Secondary;
        footer.AddText("SubTerra  |  ");
        footer.AddPageField();
        footer.AddText(" / ");
        footer.AddNumPagesField();
        return section;
    }

    private static void AddImage(Section section, ReportPicture picture, double maxWidthMm, double maxHeightMm)
    {
        var frame = section.AddParagraph();
        frame.Format.Alignment = ParagraphAlignment.Center;
        var image = frame.AddImage("base64:" + Convert.ToBase64String(picture.Png));
        image.LockAspectRatio = true;
        image.Width = Unit.FromMillimeter(Math.Min(maxWidthMm, maxHeightMm * picture.AspectRatio));
    }
}
