using System.Globalization;
using System.Text;

namespace CodeAnalyst;

/// <summary>Sorunun seçimle uyuşmadığı durumda analiste gösterilecek uyarı ve önerilen seçim.</summary>
public sealed record ScopeMismatch(
    string Kind,                      // "scope" (ihale tipi), "topic" (konu uyuşmuyor) veya "no-topic" (konu seçilmedi)
    string Message,
    string? SuggestedScopeId,
    IReadOnlyList<string> SuggestedTopicIds);

/// <summary>
/// Model çağrılmadan önce sorunun seçilen ihale tipi ve konularla uyuşup uyuşmadığını kontrol eder (model kullanılmaz).
/// Soruda başka bir tipi/konuyu açıkça gösteren ifade geçiyor ve seçili olanlardan hiçbiri geçmiyorsa uyuşmazlık sayılır.
/// Soruda hiçbir ifade geçmiyorsa karar verilemez; soru kabul edilir.
/// İfadeler büyük/küçük harf ve Türkçe karakter farkı gözetmeden, kelime başında aranır (ek alabilir: "rfq'da").
/// Uzun ifadeler önce eşleşir: "hızlı rfq" içindeki "rfq" ayrıca sayılmaz.
/// </summary>
public sealed class ScopeGuard(List<ScopeDefinition> scopes, List<ScopeAliasGroup> groups, List<TopicDefinition> topics)
{
    private readonly TopicTree _tree = new(topics);

    // Dönüşüm soruları (ör. "RFQ'dan dönüştürülen ihalede…") doğal olarak iki tipi birden anar; tip kontrolü yapılmaz.
    private static readonly string[] ConversionWords = ["donust", "donusum", "cevril", "aktarilan"];

    private readonly List<(string Alias, HashSet<string> ScopeIds)> _scopeAliases = scopes
        .SelectMany(s => s.Aliases.Select(a => (Normalize(a), new HashSet<string> { s.Id })))
        .Concat(groups.SelectMany(g => g.Aliases.Select(a => (Normalize(a), g.ScopeIds.ToHashSet()))))
        .Where(x => x.Item1.Length > 0)
        .OrderByDescending(x => x.Item1.Length)
        .ToList();

    public ScopeMismatch? Check(string question, ScopeDefinition? scope, IReadOnlyList<TopicDefinition> selectedTopics)
    {
        var text = Normalize(question);
        return CheckScope(text, scope) ?? CheckNoTopic(text, scope, selectedTopics) ?? CheckTopics(text, scope, selectedTopics);
    }

    /// <summary>
    /// Soruda, seçili ihale tipinde tanımlı OLMAYAN ama aynı ailenin başka tiplerinde tanımlı bir konu geçiyorsa
    /// (ör. Japon Usulü'nde "baz fiyat") modele gidecek notları üretir. Soru engellenmez: "bu tipte X var mı?" meşru bir
    /// sorudur. Konu tanımının olmaması özelliğin olmadığını kesin göstermez; not modeli kodda aramaya ve seçili konuyu
    /// sorulan kavramın yerine koymamaya yönlendirir. Uyuşmazlık kontrolü (<see cref="Check"/>) bu konuları görmez,
    /// çünkü yalnızca seçili tipte görünen konulara bakar.
    /// </summary>
    public List<string> QuestionNotes(string question, ScopeDefinition? scope, IReadOnlyList<TopicDefinition> selectedTopics)
    {
        if (scope == null) return [];
        var text = Normalize(question);
        // Seçili tipte görünen bir konuya da ait ifade (ör. "ihale süresi") o tipte zaten anlamlıdır; not üretmez.
        var visibleAliases = topics.Where(t => t.VisibleIn(scope)).SelectMany(t => t.Aliases).Select(Normalize).ToHashSet();
        var aliases = topics.Where(t => t.AppliesTo(scope) && !t.VisibleIn(scope))
            .SelectMany(t => t.Aliases.Select(a => (Alias: Normalize(a), t.Id)))
            .Where(x => x.Alias.Length > 0 && !visibleAliases.Contains(x.Alias))
            .GroupBy(x => x.Alias)
            .Select(g => (Alias: g.Key, Ids: g.Select(x => x.Id).ToHashSet()))
            .OrderByDescending(x => x.Alias.Length)
            .ToList();
        var ids = MostSpecific(FindMentions(text, aliases).SelectMany(m => m).Distinct().ToList());
        // Aynı ifadeyi taşıyan konular (ör. baz fiyat: kalem adımı ve teklif kontrolü) tek kavram olarak yazılır.
        var hidden = topics.Where(t => ids.Contains(t.Id)).GroupBy(t => t.Label.Replace(" kontrolü", "")).ToList();
        if (hidden.Count == 0) return [];

        var notes = new List<string>();
        foreach (var group in hidden)
        {
            var label = group.Key;
            var where = group.SelectMany(t => t.ScopeIds).Distinct()
                .Select(id => scopes.FirstOrDefault(s => s.Id == id)?.Label).OfType<string>().ToList();
            var patterns = group.Select(t => t.SymbolPattern).Where(p => !string.IsNullOrWhiteSpace(p)).Distinct().ToList();
            var search = patterns.Count > 0 ? $"kodda “{label}” izini ({string.Join(" | ", patterns)}) search_code ile ara"
                                             : $"kodda “{label}” ile ilgili kodu search_code ile ara";
            var selected = selectedTopics.Where(t => !group.Any(g => g.Id == t.Id)).Select(t => "“" + t.Label + "”").ToList();
            var separate = selected.Count == 0 ? "" :
                $" Seçili konu ({string.Join(", ", selected)}) ayrı bir kavramdır: “{label}”ı onunla açıklama, ikisini aynı şey sayma ve " +
                "aralarında kodda görmediğin bir bağ kurma.";
            notes.Add($"Not (program tespiti): Soruda geçen “{label}” için {scope.Label} tipinde tanımlı bir konu yok" +
                      (where.Count > 0 ? $"; bu konu yalnızca {string.Join(", ", where)} tiplerinde tanımlı" : "") +
                      ". Bu yüzden bu kavramın kodu başlangıç paketinde yok." + separate +
                      $" Konu tanımının olmaması özelliğin bu tipte olmadığını kesin göstermez: {search}. Bulursan kanıtıyla anlat; " +
                      $"bulamazsan bu ihale tipinde “{label}” olmadığını söyle (kapalı soruda cevap “Hayır”).");
        }
        return notes;
    }

    // Öneriden analist seçer; seçim sınırından (MaxTopics) biraz fazlası gösterilir ki ilgili konu listeden düşmesin.
    private const int MaxSuggestions = 6;

    /// <summary>Sorudaki ifadelere göre seçili tipe uyan konular (en fazla <paramref name="max"/>; model kullanılmaz).</summary>
    public List<TopicDefinition> SuggestTopics(string question, ScopeDefinition? scope, int max = MaxSuggestions)
    {
        var mentioned = MostSpecific(MentionedTopicIds(Normalize(question), scope));
        // Soruda geçiş sırasına göre değil ayar sırasına göre; tipe özgü konular ortak konulardan önce.
        return topics.Where(t => mentioned.Contains(t.Id))
            .OrderBy(t => t.Families.Length == 0 ? 1 : 0)
            .Take(max).ToList();
    }

    /// <summary>Konu seçmeden soru gönderilemez (konusuz incelemede başlangıç paketi yok, model kodu kendisi arar).</summary>
    private ScopeMismatch? CheckNoTopic(string text, ScopeDefinition? scope, IReadOnlyList<TopicDefinition> selected)
    {
        if (selected.Count > 0) return null;
        var mentioned = MostSpecific(MentionedTopicIds(text, scope));
        var suggested = topics.Where(t => mentioned.Contains(t.Id)).OrderBy(t => t.Families.Length == 0 ? 1 : 0)
            .Take(ScopeService.MaxTopics).ToList();
        return new ScopeMismatch("no-topic",
            suggested.Count > 0
                ? $"Soru göndermeden önce konu seçin. Sorunuza uygun görünen konular: {string.Join(", ", suggested.Select(t => "“" + t.Label + "”"))}."
                : "Soru göndermeden önce en az bir konu seçin. Konu, modele hangi kodun verileceğini belirler.",
            null, suggested.Select(t => t.Id).ToList());
    }

    private ScopeMismatch? CheckScope(string text, ScopeDefinition? scope)
    {
        if (scope == null || ConversionWords.Any(text.Contains)) return null;
        var mentioned = FindMentions(text, _scopeAliases);
        if (mentioned.Count == 0 || mentioned.Any(set => set.Contains(scope.Id))) return null;

        var candidates = mentioned.SelectMany(s => s).Distinct()
            .Select(id => scopes.FirstOrDefault(s => s.Id == id)).OfType<ScopeDefinition>().ToList();
        var names = string.Join(" / ", candidates.Select(c => c.Label));
        return new ScopeMismatch("scope",
            $"Sorunuz {names} ile ilgili görünüyor, ancak seçili tip {scope.Label}. Soru modele gönderilmedi; " +
            "doğru tipi seçip yeniden sorun.",
            candidates.Count == 1 ? candidates[0].Id : null, []);
    }

    private ScopeMismatch? CheckTopics(string text, ScopeDefinition? scope, IReadOnlyList<TopicDefinition> selected)
    {
        if (selected.Count == 0) return null;
        var mentioned = MentionedTopicIds(text, scope);
        // Aynı daldaki konu (üst ya da alt dal) seçiliyse uyuşur: "Kalem Bilgileri" seçiliyken baz fiyat sorulabilir.
        var selectedIds = _tree.Branch(selected.Select(t => t.Id));
        if (mentioned.Count == 0 || mentioned.Any(selectedIds.Contains)) return null;

        var specific = MostSpecific(mentioned);
        var suggested = topics.Where(t => specific.Contains(t.Id)).Take(3).ToList();
        return new ScopeMismatch("topic",
            $"Sorunuz {string.Join(", ", suggested.Select(t => "“" + t.Label + "”"))} konusuyla ilgili görünüyor; seçtiğiniz " +
            $"konular: {string.Join(", ", selected.Select(t => "“" + t.Label + "”"))}. Soru modele gönderilmedi; " +
            "ilgili konuyu ekleyip yeniden sorun.",
            null, suggested.Select(t => t.Id).ToList());
    }

    private List<string> MentionedTopicIds(string text, ScopeDefinition? scope)
    {
        // Aynı ifade birden çok dalda olabilir (ör. baz fiyat: kalem adımı ve teklif kontrolü); hepsi sayılır.
        var aliases = topics.Where(t => t.VisibleIn(scope))
            .SelectMany(t => t.Aliases.Select(a => (Alias: Normalize(a), t.Id)))
            .Where(x => x.Alias.Length > 0)
            .GroupBy(x => x.Alias)
            .Select(g => (Alias: g.Key, Ids: g.Select(x => x.Id).ToHashSet()))
            .OrderByDescending(x => x.Alias.Length)
            .ToList();
        return FindMentions(text, aliases).SelectMany(s => s).Distinct().ToList();
    }

    /// <summary>Alt dalı da anılan üst dal önerilmez: alt dalın paketi daha küçük ve soruya daha yakındır.</summary>
    private List<string> MostSpecific(List<string> ids) =>
        ids.Where(id => !_tree.WithDescendants([id]).Any(d => d != id && ids.Contains(d))).ToList();

    /// <summary>Uzun ifadeden kısaya: eşleşen bölge işaretlenir, içindeki kısa ifadeler ayrıca sayılmaz.</summary>
    private static List<HashSet<string>> FindMentions(string text, List<(string Alias, HashSet<string> Ids)> aliases)
    {
        var used = new bool[text.Length];
        var found = new List<HashSet<string>>();
        foreach (var (alias, ids) in aliases)
        {
            for (var i = text.IndexOf(alias, StringComparison.Ordinal); i >= 0; i = text.IndexOf(alias, i + 1, StringComparison.Ordinal))
            {
                if (i > 0 && char.IsLetterOrDigit(text[i - 1])) continue;   // kelime başı değil
                if (Enumerable.Range(i, alias.Length).Any(k => used[k])) continue;
                for (var k = i; k < i + alias.Length; k++) used[k] = true;
                found.Add(ids);
            }
        }
        return found;
    }

    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");

    /// <summary>Küçük harf, Türkçe karakterler sadeleşir (ı→i, ş→s…), noktalama boşluğa döner.</summary>
    internal static string Normalize(string s)
    {
        var lower = s.ToLower(Tr);
        var sb = new StringBuilder(lower.Length);
        var lastSpace = true;
        foreach (var ch in lower)
        {
            var c = ch switch
            {
                'ı' => 'i', 'ş' => 's', 'ğ' => 'g', 'ü' => 'u', 'ö' => 'o', 'ç' => 'c', 'â' => 'a', 'î' => 'i', 'û' => 'u',
                '\'' or '’' => '\0',   // "rfq'da" → "rfqda"
                _ => char.IsLetterOrDigit(ch) || ch == '.' ? ch : ' ',
            };
            if (c == '\0') continue;
            if (c == ' ') { if (!lastSpace) sb.Append(' '); lastSpace = true; }
            else { sb.Append(c); lastSpace = false; }
        }
        return sb.ToString().Trim();
    }
}
