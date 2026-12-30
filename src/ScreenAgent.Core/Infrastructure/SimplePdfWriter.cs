using System.Globalization;
using System.Text;

namespace ScreenAgent.Core.Infrastructure;

/// <summary>Writes a small, valid multi-page PDF with Helvetica text without any paid dependency.</summary>
public static class SimplePdfWriter
{
    public static void Write(string path, string title, IEnumerable<string> lines)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var pages = Paginate(title, lines);
        var objects = new List<string>();
        objects.Add("<< /Type /Catalog /Pages 2 0 R >>");
        var pageObjectIds = new List<int>();
        for (var i = 0; i < pages.Count; i++) pageObjectIds.Add(4 + i * 2);
        objects.Add($"<< /Type /Pages /Kids [ {string.Join(" ", pageObjectIds.Select(id => $"{id} 0 R"))} ] /Count {pages.Count} >>");
        objects.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        for (var i = 0; i < pages.Count; i++)
        {
            var pageId = 4 + i * 2;
            var contentId = pageId + 1;
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R >> >> /Contents {contentId} 0 R >>");
            var stream = pages[i];
            objects.Add($"<< /Length {Encoding.Latin1.GetByteCount(stream)} >>\nstream\n{stream}endstream");
        }

        var sb = new StringBuilder();
        sb.Append("%PDF-1.4\n%").Append((char)0xE2).Append((char)0xE3).Append((char)0xCF).Append((char)0xD3).Append('\n');
        var offsets = new List<int>();
        foreach (var obj in objects)
        {
            offsets.Add(Encoding.Latin1.GetByteCount(sb.ToString()));
            sb.Append(offsets.Count).Append(" 0 obj\n").Append(obj).Append("\nendobj\n");
        }
        var xref = Encoding.Latin1.GetByteCount(sb.ToString());
        sb.Append("xref\n0 ").Append(objects.Count + 1).Append('\n');
        sb.Append("0000000000 65535 f \n");
        foreach (var offset in offsets) sb.Append(offset.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        sb.Append("trailer\n<< /Size ").Append(objects.Count + 1).Append(" /Root 1 0 R >>\nstartxref\n").Append(xref).Append("\n%%EOF\n");
        File.WriteAllBytes(path, Encoding.Latin1.GetBytes(sb.ToString()));
    }

    private static List<string> Paginate(string title, IEnumerable<string> lines)
    {
        var all = new List<string> { title, string.Empty };
        foreach (var line in lines)
        {
            if (string.IsNullOrEmpty(line)) { all.Add(string.Empty); continue; }
            all.AddRange(Wrap(line, 92));
        }
        var pages = new List<string>();
        const int linesPerPage = 48;
        for (var i = 0; i < all.Count; i += linesPerPage)
        {
            var pageLines = all.Skip(i).Take(linesPerPage).ToList();
            var stream = new StringBuilder("BT\n/F1 11 Tf\n50 750 Td\n14 TL\n");
            foreach (var line in pageLines)
                stream.Append('(').Append(Escape(line)).Append(") Tj\nT*\n");
            stream.Append("ET\n");
            pages.Add(stream.ToString());
        }
        if (pages.Count == 0) pages.Add("BT\nET\n");
        return pages;
    }

    private static IEnumerable<string> Wrap(string line, int width)
    {
        var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var current = new StringBuilder();
        foreach (var word in words)
        {
            if (current.Length + word.Length + 1 > width && current.Length > 0)
            {
                yield return current.ToString();
                current.Clear();
            }
            if (current.Length > 0) current.Append(' ');
            current.Append(word);
        }
        if (current.Length > 0) yield return current.ToString();
    }

    private static string Escape(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c == '(' || c == ')' || c == '\\') sb.Append('\\').Append(c);
            else if (c == '\t') sb.Append(' ');
            else if (c < 32 || c > 255) sb.Append('?');
            else sb.Append(c);
        }
        return sb.ToString();
    }
}
