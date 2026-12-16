using System.Text.RegularExpressions;

namespace CodeAnalyst;

/// <summary>
/// Bir ekran (React) dosyasından kanıt paketine girecek parçaları seçer. Adında "valid" geçen fonksiyonlar
/// tek başına yetmez: ekranın asıl davranışı API'yi çağıran fonksiyonda, o fonksiyonu tetikleyen buton / olayda
/// (ör. <c>disabled={...}</c> koşulu) ve durum / uyarı koşullarındadır. Model kullanılmaz; seçim satır kalıplarıyla
/// yapılır ve dosya başına satır sınırı vardır, böylece büyük bir ekran paketi doldurmaz.
/// </summary>
public static partial class ScreenEvidence
{
    /// <param name="Important">true: API çağrısı ve onu tetikleyen yerler (öncelikli). false: durum / uyarı koşulları.</param>
    public sealed record Part(int Start, int End, string Reason, bool Important);

    /// <summary>Bir ekran dosyasından alınan toplam satır sınırı (doğrulama fonksiyonları hariç).</summary>
    public const int MaxLinesPerFile = 450;
    private const int MaxFunctionLines = 120;
    private const int CallFallbackWindow = 20;
    private const int UsageWindow = 12;
    private const int MaxUsagesPerFunction = 4;
    private const int ConditionWindow = 5;
    private const int MaxConditionWindows = 30;

    // Ekranın davranışını belirleyen satırlar: buton / alan kapalı mı, ihale durumu kontrolleri,
    // dönüştürülmüş süreç bayrakları ve kullanıcıya gösterilen uyarılar.
    [GeneratedRegex(
        @"\b(?:disabled|readOnly|isDisabled|hidden)\s*=\s*\{" +
        @"|[Ss]tatus\w*\s*[!=]==?|[!=]==?\s*[\w.]*[Ss]tatus\b" +
        @"|\b(?:Published|Setup|Draft|Cancelled|Closed|Completed)\b" +
        @"|\bisConverted\w*" +
        @"|\b(?:showWarning|warningMessage|openAlert|Swal\.fire|toast\.\w+|notification\.\w+|message\.(?:warning|error|info))\b")]
    private static partial Regex ConditionRegex();

    /// <summary>
    /// <paramref name="calls"/>: dosyadaki API çağrıları (1'den başlayan satır, çağrının bulunduğu fonksiyonun adı).
    /// Dönen parçalar satır aralığıdır (1'den başlar, iki uç dahil).
    /// </summary>
    public static List<Part> Select(string[] lines, IReadOnlyList<(int Line, string Function)> calls)
    {
        var important = new List<Part>();
        foreach (var (line, function) in calls.DistinctBy(c => (c.Line, c.Function)))
        {
            if (line < 1 || line > lines.Length) continue;
            var def = string.IsNullOrWhiteSpace(function) ? -1 : FindDefinition(lines, function);
            if (def >= 0 && FindBlockEnd(lines, def) is var end && end + 1 >= line && def + 1 <= line)
            {
                important.Add(new Part(def + 1, end + 1, $"ekranın API çağrısı (fonksiyon {function})", true));
                // Fonksiyonu tetikleyen yerler: buton onClick'i, başka bir handler'dan çağrı vb.
                var usages = 0;
                var usage = new Regex($@"(?<![\w$.]){Regex.Escape(function)}\b");
                for (var i = 0; i < lines.Length && usages < MaxUsagesPerFunction; i++)
                {
                    if (i >= def && i <= end) continue;
                    if (!usage.IsMatch(lines[i]) || IsImportOrExport(lines[i])) continue;
                    important.Add(new Part(i + 1 - UsageWindow, i + 1 + UsageWindow, $"{function} burada tetikleniyor", true));
                    usages++;
                }
            }
            else
            {
                important.Add(new Part(line - CallFallbackWindow, line + CallFallbackWindow, "ekranın API çağrısı", true));
            }
        }

        var conditions = new List<Part>();
        for (var i = 0; i < lines.Length && conditions.Count < MaxConditionWindows; i++)
        {
            if (IsImportOrExport(lines[i]) || IsComment(lines[i]) || !ConditionRegex().IsMatch(lines[i])) continue;
            conditions.Add(new Part(i + 1 - ConditionWindow, i + 1 + ConditionWindow, "ekrandaki durum / uyarı koşulu", false));
            i += ConditionWindow;   // aynı pencereye düşen sonraki eşleşmeler ayrıca sayılmasın
        }

        // Satır sınırı: önce öncelikli parçalar, sonra koşullar; sınırı aşacak parça alınmaz.
        var used = new bool[lines.Length + 2];
        var count = 0;
        var result = new List<Part>();
        foreach (var p in important.Concat(conditions))
        {
            var start = Math.Max(1, p.Start);
            var end = Math.Min(lines.Length, p.End);
            if (start > end) continue;
            var added = 0;
            for (var i = start; i <= end; i++) if (!used[i]) added++;
            if (added == 0) continue;
            if (count + added > MaxLinesPerFile) continue;
            for (var i = start; i <= end; i++) used[i] = true;
            count += added;
            result.Add(p with { Start = start, End = end });
        }
        return result;
    }

    /// <summary>Fonksiyonun tanımlandığı satır (0'dan başlar) ya da -1.</summary>
    private static int FindDefinition(string[] lines, string name)
    {
        var n = Regex.Escape(name);
        var def = new Regex(
            $@"\b(?:const|let|var)\s+{n}\s*=\s*(?:async\s*)?(?:\(|function\b|[\w$]+\s*=>)" +
            $@"|\bfunction\s*\*?\s*{n}\s*\(" +
            $@"|^\s*(?:async\s+)?{n}\s*\([^)]*\)\s*\{{" +
            $@"|(?<![\w$.]){n}\s*:\s*(?:async\s*)?(?:\(|function\b)");
        for (var i = 0; i < lines.Length; i++)
            if (def.IsMatch(lines[i])) return i;
        return -1;
    }

    /// <summary>Süslü parantez sayımıyla bloğun bittiği satır (0'dan başlar), en fazla <see cref="MaxFunctionLines"/> satır.</summary>
    private static int FindBlockEnd(string[] lines, int start)
    {
        var depth = 0;
        var opened = false;
        for (var i = start; i < lines.Length && i < start + MaxFunctionLines; i++)
        {
            foreach (var ch in lines[i])
            {
                if (ch == '{') { depth++; opened = true; }
                else if (ch == '}') depth--;
            }
            if (opened && depth <= 0) return i;
        }
        return Math.Min(lines.Length - 1, start + MaxFunctionLines - 1);
    }

    private static bool IsImportOrExport(string line)
    {
        var t = line.TrimStart();
        return t.StartsWith("import ") || t.StartsWith("export {") || t.StartsWith("export default ");
    }

    private static bool IsComment(string line)
    {
        var t = line.TrimStart();
        return t.StartsWith("//") || t.StartsWith("*") || t.StartsWith("/*");
    }
}
