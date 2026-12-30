using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using UglyToad.PdfPig;

namespace ScreenAgent.Core.Infrastructure;

public static class DocumentTextExtractor
{
    public static string ExtensionOf(string path) => Path.GetExtension(path).TrimStart('.').ToLowerInvariant();

    public static async Task<string> ExtractAsync(string path, CancellationToken ct = default)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Document not found", path);
        var ext = ExtensionOf(path);
        return ext switch
        {
            "txt" or "md" or "markdown" or "json" or "csv" or "log" => await File.ReadAllTextAsync(path, ct).ConfigureAwait(false),
            "pdf" => ExtractPdf(path),
            "docx" => ExtractDocx(path),
            _ => await File.ReadAllTextAsync(path, ct).ConfigureAwait(false)
        };
    }

    public static string ExtractPdf(string path)
    {
        var sb = new StringBuilder();
        using var doc = PdfDocument.Open(path);
        foreach (var page in doc.GetPages())
            sb.AppendLine(page.Text);
        return sb.ToString().Trim();
    }

    public static string ExtractDocx(string path)
    {
        using var doc = WordprocessingDocument.Open(path, false);
        var body = doc.MainDocumentPart?.Document?.Body;
        if (body is null) return string.Empty;
        var sb = new StringBuilder();
        foreach (var para in body.Descendants<Paragraph>())
        {
            var line = string.Concat(para.Descendants<Text>().Select(t => t.Text));
            if (!string.IsNullOrWhiteSpace(line)) sb.AppendLine(line);
        }
        return sb.ToString().Trim();
    }

    public static void WriteDocx(string path, string title, IEnumerable<string> paragraphs)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var doc = WordprocessingDocument.Create(path, DocumentFormat.OpenXml.WordprocessingDocumentType.Document);
        var main = doc.AddMainDocumentPart();
        main.Document = new Document(new Body());
        var body = main.Document.Body!;
        body.Append(new Paragraph(new Run(new Text(title) { Space = SpaceProcessingModeValues.Preserve })));
        foreach (var text in paragraphs)
            body.Append(new Paragraph(new Run(new Text(text) { Space = SpaceProcessingModeValues.Preserve })));
        main.Document.Save();
    }

    public static string SafeFileName(string? name, string fallback = "document")
    {
        var cleaned = Regex.Replace(name ?? string.Empty, @"[^\w\-. ]+", "_").Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned[..Math.Min(cleaned.Length, 80)];
    }
}
