namespace CodeAnalyst;

/// <summary>
/// Konu ağacı (ekrandaki yerleşime göre): üst dal – alt dal ilişkileri. Onaylı cevaplar konu kimliğiyle saklandığı için
/// bir üst dalda onaylanan cevap alt dalı seçen analiste de önerilir (ve tersi); kardeş dallar birbirine karışmaz.
/// </summary>
public sealed class TopicTree(IReadOnlyList<TopicDefinition> topics)
{
    private readonly Dictionary<string, TopicDefinition> _byId = topics.ToDictionary(t => t.Id);

    public IReadOnlyList<TopicDefinition> Topics => topics;

    /// <summary>Konunun seçili tipteki üst dalı (kök dalsa null).</summary>
    public TopicDefinition? Parent(TopicDefinition topic, ScopeDefinition? scope) =>
        topic.Parents.Select(_byId.GetValueOrDefault).FirstOrDefault(p => p != null && p.AppliesTo(scope));

    public IEnumerable<TopicDefinition> Children(TopicDefinition topic, ScopeDefinition? scope) =>
        topics.Where(t => t.VisibleIn(scope) && Parent(t, scope) == topic);

    /// <summary>Kökten konuya ekran yolu, ör. "Alıcı › İhale oluşturma ve detay › Kalem Bilgileri › Baz fiyat".</summary>
    public string Path(TopicDefinition topic, ScopeDefinition? scope)
    {
        var parts = new List<string>();
        var side = topic.Side;
        for (var t = topic; t != null && parts.Count < 10; t = Parent(t, scope))
        {
            parts.Insert(0, t.Label);
            side = t.Side ?? side;
        }
        if (side != null) parts.Insert(0, side);
        return string.Join(" › ", parts);
    }

    /// <summary>Verilen konular ve altlarındaki tüm dallar (listeleri süzerken üst dal altındakileri de kapsar).</summary>
    public HashSet<string> WithDescendants(IEnumerable<string> ids)
    {
        var result = new HashSet<string>(ids, StringComparer.Ordinal);
        while (topics.Count(t => t.Parents.Any(result.Contains) && result.Add(t.Id)) > 0) { }
        return result;
    }

    /// <summary>Verilen konular, altları ve üstleri (aynı daldaki konular).</summary>
    public HashSet<string> Branch(IEnumerable<string> ids)
    {
        var start = ids.ToList();
        var result = WithDescendants(start);
        var queue = new Queue<string>(start);
        while (queue.Count > 0)
            if (_byId.TryGetValue(queue.Dequeue(), out var t))
                foreach (var p in t.Parents)
                    if (result.Add(p)) queue.Enqueue(p);
        return result;
    }
}
