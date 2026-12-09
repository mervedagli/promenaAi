using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace CodeAnalyst;

/// <summary>Dokümandan çıkarılan bir bölüm. Cevaplardaki kaynaklar bu kimlikle gösterilir (ör. "3.2" veya PDF'te sayfa "5").</summary>
public sealed record ExtractedSection(string Id, string Heading, int Level, string Text);

public sealed record ExtractedDocument(string Format, string? TitleHint, List<ExtractedSection> Sections, int? PageCount)
{
    public int CharCount => Sections.Sum(s => s.Heading.Length + s.Text.Length);
}

/// <summary>
/// Yüklenen analiz dokümanından metni çıkarır ve bölümlere ayırır. Model kullanılmaz.
/// - Word (.docx): Başlık 1–3 stilleri bölüm olur; numaralar (3.2 gibi) başlık sırasından hesaplanır. Tablolar markdown tabloya çevrilir.
/// - PDF: her sayfa bir bölümdür (başlık tespiti güvenilir olmadığından). Taranmış (resim) PDF'ten metin çıkmaz.
/// - Markdown / metin: "#" başlıkları bölüm olur; başlık yoksa metin parçalara bölünür.
/// </summary>
public static partial class DocumentExtractor
{
    public static readonly string[] SupportedExtensions = [".docx", ".pdf", ".md", ".txt"];
    private const int PlainChunkChars = 6000;

    public static ExtractedDocument Extract(string fileName, Stream content)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        var doc = ext switch
        {
            ".docx" => ExtractWord(content),
            ".pdf" => ExtractPdf(content),
            ".md" or ".txt" => ExtractText(ReadAll(content), ext == ".md" ? "md" : "txt"),
            _ => throw new DocumentExtractException(
                $"Desteklenmeyen dosya türü ({ext}). Desteklenenler: {string.Join(", ", SupportedExtensions)}."),
        };

        var sections = doc.Sections
            .Select(s => s with { Text = NormalizeWhitespace(s.Text) })
            .Where(s => s.Text.Length > 0 || s.Level > 0)
            .ToList();
        if (sections.Sum(s => s.Text.Length) < 20)
            throw new DocumentExtractException(ext == ".pdf"
                ? "PDF'ten metin çıkarılamadı. Dosya taranmış (resim) bir PDF olabilir; şimdilik yalnızca metin içeren PDF'ler destekleniyor."
                : "Dosyadan metin çıkarılamadı (dosya boş görünüyor).");
        return doc with { Sections = sections };
    }

    // ---------------- Word ----------------

    private static ExtractedDocument ExtractWord(Stream content)
    {
        using var ms = new MemoryStream();
        content.CopyTo(ms);
        ms.Position = 0;

        WordprocessingDocument word;
        try { word = WordprocessingDocument.Open(ms, false); }
        catch (Exception ex) when (ex is OpenXmlPackageException or InvalidDataException or FileFormatException)
        {
            throw new DocumentExtractException("Word dosyası açılamadı. Dosya bozuk veya eski .doc biçiminde olabilir; Word'de .docx olarak kaydedip tekrar deneyin.");
        }

        using (word)
        {
            var body = word.MainDocumentPart?.Document?.Body
                ?? throw new DocumentExtractException("Word dosyasında içerik bulunamadı.");
            var styles = new WordStyles(word.MainDocumentPart!.StyleDefinitionsPart?.Styles);

            // 1. geçiş: paragrafları ve tabloları sırayla topla.
            var items = new List<WordItem>();
            foreach (var block in Blocks(body))
            {
                if (block is Paragraph p)
                {
                    var text = ParagraphText(p).Trim();
                    if (text.Length == 0) continue;
                    var styleId = p.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
                    var level = p.ParagraphProperties?.OutlineLevel?.Val?.Value is { } ol && ol < 9 ? ol + 1 : styles.HeadingLevel(styleId);
                    var runs = p.Descendants<Run>().Where(r => r.Descendants<Text>().Any(t => t.Text.Trim().Length > 0)).ToList();
                    var bold = runs.Count > 0 && runs.All(r => r.RunProperties?.Bold is { } b && (b.Val == null || b.Val.Value));
                    var size = runs.Select(r => int.TryParse(r.RunProperties?.FontSize?.Val?.Value, out var hp) ? hp : 0).DefaultIfEmpty(0).Max();
                    items.Add(new WordItem(text, null, level, styles.IsTitle(styleId),
                        p.ParagraphProperties?.NumberingProperties != null || styles.IsList(styleId), bold, size));
                }
                else if (block is Table t)
                {
                    items.Add(new WordItem(TableToMarkdown(t), true, null, false, false, false, 0));
                }
            }

            // Başlık stili hiç kullanılmamışsa (başlıklar elle kalın + büyük yazılmışsa) görünümden tahmin et.
            if (!items.Any(i => i.Level is >= 1 and <= 3))
                GuessVisualHeadings(items);

            // 2. geçiş: bölümlere ayır.
            var builder = new SectionBuilder();
            string? title = null;
            var first = true;
            foreach (var item in items)
            {
                if (item.IsTable == true) { builder.AppendLine(item.Text); first = false; continue; }
                if (item.IsTitle) { title ??= item.Text; builder.AppendLine("**" + item.Text + "**"); first = false; continue; }
                if (item.Level is >= 1 and <= 3)
                {
                    if (first && item.Level == 1) title ??= item.Text;   // doküman bir başlıkla açılıyorsa o başlık dokümanın adıdır
                    builder.StartSection(item.Level.Value, item.Text);
                }
                else if (item.Level is > 3) builder.AppendLine("**" + item.Text + "**");
                else if (item.IsList) builder.AppendLine("- " + item.Text);
                else builder.AppendLine(item.Text);
                first = false;
            }
            return new ExtractedDocument("docx", title, builder.Build(), null);
        }
    }

    private sealed record WordItem(string Text, bool? IsTable, int? Level, bool IsTitle, bool IsList, bool Bold, int Size)
    {
        public int? Level { get; set; } = Level;
    }

    /// <summary>
    /// Kısa, tamamen kalın ve gövde yazısından büyük punto ile yazılmış satırları başlık sayar. Punto büyüklüğüne göre
    /// en büyük üç punto Başlık 1–3 olur.
    /// </summary>
    private static void GuessVisualHeadings(List<WordItem> items)
    {
        var paragraphs = items.Where(i => i.IsTable != true).ToList();
        var bodySize = paragraphs
            .GroupBy(i => i.Size)
            .OrderByDescending(g => g.Sum(i => i.Text.Length))
            .Select(g => g.Key)
            .FirstOrDefault();
        bool Candidate(WordItem i) => i.Bold && i.Size > bodySize && i.Text.Length <= 120 && !i.Text.EndsWith('.') && !i.IsList;
        var sizes = paragraphs.Where(Candidate).Select(i => i.Size).Distinct().OrderByDescending(s => s).Take(3).ToList();
        if (sizes.Count == 0) return;
        foreach (var i in paragraphs.Where(Candidate))
            if (sizes.IndexOf(i.Size) is var rank and >= 0) i.Level = rank + 1;
    }

    /// <summary>Gövdedeki paragraf ve tablolar, belge sırasıyla (içerik denetimlerinin içi dahil).</summary>
    private static IEnumerable<OpenXmlElement> Blocks(OpenXmlElement parent)
    {
        foreach (var child in parent.ChildElements)
        {
            switch (child)
            {
                case Paragraph or Table:
                    yield return child;
                    break;
                case SdtBlock sdt when sdt.SdtContentBlock != null:
                    foreach (var inner in Blocks(sdt.SdtContentBlock)) yield return inner;
                    break;
                case CustomXmlBlock custom:
                    foreach (var inner in Blocks(custom)) yield return inner;
                    break;
            }
        }
    }

    private static string ParagraphText(Paragraph p)
    {
        var sb = new StringBuilder();
        foreach (var el in p.Descendants())
        {
            switch (el)
            {
                case Text t: sb.Append(t.Text); break;
                case TabChar: sb.Append(' '); break;
                case Break or CarriageReturn: sb.Append(' '); break;
            }
        }
        return sb.ToString();
    }

    private static string TableToMarkdown(Table table)
    {
        var rows = table.Elements<TableRow>()
            .Select(r => r.Elements<TableCell>()
                .Select(c => string.Join(" ", c.Elements<Paragraph>().Select(ParagraphText).Where(x => x.Trim().Length > 0))
                    .Replace("|", "\\|").Trim())
                .ToList())
            .Where(r => r.Count > 0 && r.Any(c => c.Length > 0))
            .ToList();
        if (rows.Count == 0) return "";
        var width = rows.Max(r => r.Count);
        var sb = new StringBuilder();
        for (var i = 0; i < rows.Count; i++)
        {
            var cells = rows[i].Concat(Enumerable.Repeat("", width - rows[i].Count));
            sb.Append("| ").Append(string.Join(" | ", cells)).AppendLine(" |");
            if (i == 0) sb.Append('|').Append(string.Concat(Enumerable.Repeat(" --- |", width))).AppendLine();
        }
        return sb.ToString();
    }

    /// <summary>Stil kimliğinden başlık seviyesini bulur. Word stil adları dosyada dilden bağımsız olarak İngilizcedir ("heading 1").</summary>
    private sealed class WordStyles
    {
        private readonly Dictionary<string, Style> _byId = new(StringComparer.OrdinalIgnoreCase);

        public WordStyles(Styles? styles)
        {
            if (styles == null) return;
            foreach (var s in styles.Elements<Style>())
                if (s.StyleId?.Value is { } id) _byId[id] = s;
        }

        private string Name(string? id) => id != null && _byId.TryGetValue(id, out var s)
            ? (s.StyleName?.Val?.Value ?? id).ToLowerInvariant()
            : (id ?? "").ToLowerInvariant();

        public bool IsTitle(string? id) => id != null && Name(id) is "title";
        public bool IsList(string? id) => id != null && Name(id).StartsWith("list", StringComparison.Ordinal);

        public int? HeadingLevel(string? id)
        {
            for (var depth = 0; id != null && depth < 10; depth++)
            {
                var name = Name(id);
                var m = HeadingNameRegex().Match(name);
                if (m.Success) return int.Parse(m.Groups[1].Value);
                if (!_byId.TryGetValue(id, out var style)) return null;
                if (style.StyleParagraphProperties?.OutlineLevel?.Val?.Value is { } ol && ol < 9) return ol + 1;
                id = style.BasedOn?.Val?.Value;   // özel başlık stilleri çoğunlukla "heading N" stilinden türetilir
            }
            return null;
        }
    }

    // ---------------- PDF ----------------

    private static ExtractedDocument ExtractPdf(Stream content)
    {
        using var ms = new MemoryStream();
        content.CopyTo(ms);
        PdfDocument pdf;
        try { pdf = PdfDocument.Open(ms.ToArray()); }
        catch (Exception)
        {
            throw new DocumentExtractException("PDF açılamadı. Dosya bozuk veya şifreli olabilir.");
        }

        using (pdf)
        {
            var sections = new List<ExtractedSection>();
            foreach (var page in pdf.GetPages())
            {
                string text;
                try { text = ContentOrderTextExtractor.GetText(page); }
                catch (Exception) { text = page.Text; }
                sections.Add(new ExtractedSection(page.Number.ToString(), $"Sayfa {page.Number}", 1, text));
            }
            var title = pdf.Information?.Title;
            return new ExtractedDocument("pdf", string.IsNullOrWhiteSpace(title) ? null : title.Trim(), sections, pdf.NumberOfPages);
        }
    }

    // ---------------- Markdown / metin ----------------

    private static ExtractedDocument ExtractText(string text, string format)
    {
        var builder = new SectionBuilder();
        var hasHeadings = false;
        string? title = null;
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var m = MarkdownHeadingRegex().Match(raw);
            if (format == "md" && m.Success)
            {
                var level = m.Groups[1].Value.Length;
                var heading = m.Groups[2].Value.Trim();
                if (level == 1 && title == null && !hasHeadings) title = heading;
                if (level <= 3) { builder.StartSection(level, heading); hasHeadings = true; }
                else builder.AppendLine("**" + heading + "**");
            }
            else builder.AppendLine(raw);
        }

        if (hasHeadings) return new ExtractedDocument(format, title, builder.Build(), null);

        // Başlık yok: paragraf sınırlarında yaklaşık eşit parçalara böl.
        var sections = new List<ExtractedSection>();
        var current = new StringBuilder();
        foreach (var para in Regex.Split(text.Replace("\r\n", "\n"), @"\n\s*\n"))
        {
            if (current.Length > 0 && current.Length + para.Length > PlainChunkChars)
            {
                sections.Add(new ExtractedSection((sections.Count + 1).ToString(), $"Parça {sections.Count + 1}", 1, current.ToString()));
                current.Clear();
            }
            current.AppendLine(para).AppendLine();
        }
        if (current.Length > 0)
            sections.Add(new ExtractedSection((sections.Count + 1).ToString(), $"Parça {sections.Count + 1}", 1, current.ToString()));
        return new ExtractedDocument(format, title, sections, null);
    }

    private static string ReadAll(Stream content)
    {
        using var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string NormalizeWhitespace(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd());
        return MultiBlankRegex().Replace(string.Join("\n", lines), "\n\n").Trim();
    }

    /// <summary>Başlık sırasından "3.2" gibi bölüm numaraları üretir. İlk başlıktan önceki metin "0 · Giriş" olur.</summary>
    private sealed class SectionBuilder
    {
        private readonly List<ExtractedSection> _sections = [];
        private readonly int[] _counters = new int[4];
        private string _id = "0";
        private string _heading = "Giriş";
        private int _level;
        private readonly StringBuilder _text = new();

        public void StartSection(int level, string heading)
        {
            Flush();
            _counters[level]++;
            for (var i = level + 1; i < _counters.Length; i++) _counters[i] = 0;
            // Üst seviye atlanmışsa (ör. doğrudan Başlık 2) eksik seviye 1 sayılır.
            for (var i = 1; i < level; i++) if (_counters[i] == 0) _counters[i] = 1;
            _id = string.Join(".", _counters.Skip(1).Take(level));
            _heading = heading;
            _level = level;
        }

        public void AppendLine(string line) => _text.AppendLine(line);

        private void Flush()
        {
            if (_text.Length > 0 || _level > 0)
            {
                var id = _id;
                for (var n = 2; _sections.Any(s => s.Id == id); n++) id = $"{_id}-{n}";
                _sections.Add(new ExtractedSection(id, _heading, _level, _text.ToString()));
            }
            _text.Clear();
        }

        public List<ExtractedSection> Build()
        {
            Flush();
            return _sections;
        }
    }

    [GeneratedRegex(@"^heading\s*(\d)$")] private static partial Regex HeadingNameRegex();
    [GeneratedRegex(@"^(#{1,6})\s+(.+?)\s*#*\s*$")] private static partial Regex MarkdownHeadingRegex();
    [GeneratedRegex(@"\n{3,}")] private static partial Regex MultiBlankRegex();
}

/// <summary>Dokümandan metin çıkarılamadığında kullanıcıya gösterilecek açıklama.</summary>
public sealed class DocumentExtractException(string message) : Exception(message);
