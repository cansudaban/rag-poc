using Npgsql;

namespace RagPoc.Ortak;

/// <summary>Aramadan dönen aday. KaynakSiralari: adayın her kaynaktaki sırası (null = o kaynakta hiç eşleşmedi).</summary>
public record Aday(string Kod, string Rol, string ZorVaka, string Sehir, int DeneyimYili, double Skor, int?[] KaynakSiralari);

/// <summary>
/// Bir ya da daha fazla kaynağın sıralamasını RRF ile birleştiren arama.
/// RRF skoru = Σ 1 / (60 + sıra). Cosine (0-1) ile BM25 (0-∞) skorları farklı ölçekte olduğu için
/// skorları değil SIRALARI topluyoruz; ağırlık ayarı gerekmiyor. 60, literatürdeki standart sabit.
/// </summary>
public static class Arama
{
    private const int RrfSabiti = 60;

    // Her kaynak (cv_id, skor) döndürür; büyük skor daha iyi. $1 = ilan kodu.
    private static readonly Dictionary<string, string> Kaynaklar = new()
    {
        ["ham"] = "SELECT u.id AS cv_id, 1 - (u.embedding <=> i.embedding) AS skor FROM uygun u, i",
        ["ozet"] = "SELECT u.id AS cv_id, 1 - (u.embedding_ozet <=> i.embedding) AS skor FROM uygun u, i",
        ["ozet-ozet"] = "SELECT u.id AS cv_id, 1 - (u.embedding_ozet <=> i.embedding_ozet) AS skor FROM uygun u, i",

        // Postgres'in hazır sıralaması. Kelimenin nadirliğini (IDF) hesaba KATMAZ.
        ["tsrank"] = """
            SELECT u.id AS cv_id, ts_rank_cd(to_tsvector('turkish', u.metin), s.sorgu) AS skor
            FROM uygun u,
                 (SELECT string_agg(quote_literal(t.lexeme), ' | ')::tsquery AS sorgu
                  FROM i, unnest(to_tsvector('turkish', i.metin)) t) s
            WHERE to_tsvector('turkish', u.metin) @@ s.sorgu
            """,

        // BM25: nadir kelime çok, sık kelime az puan getirir; uzun metinler cezalandırılır (k1 = 1.2, b = 0.75).
        // IDF ve ortalama uzunluk filtreden bağımsız, tüm CV'ler üzerinden hesaplanır.
        ["bm25"] = """
            SELECT t.cv_id,
                   sum(ln(1 + (g.n - d.df + 0.5) / (d.df + 0.5))
                       * t.adet * 2.2 / (t.adet + 1.2 * (0.25 + 0.75 * l.uzunluk / g.ort_uzunluk))) AS skor
            FROM (SELECT q.lexeme FROM i, unnest(to_tsvector('turkish', i.metin)) q) s
            JOIN cv_terim t ON t.terim = s.lexeme
            JOIN uygun u ON u.id = t.cv_id
            JOIN (SELECT terim, count(*)::float8 AS df FROM cv_terim GROUP BY terim) d ON d.terim = t.terim
            JOIN (SELECT cv_id, sum(adet)::float8 AS uzunluk FROM cv_terim GROUP BY cv_id) l ON l.cv_id = t.cv_id
            CROSS JOIN (SELECT count(DISTINCT cv_id)::float8 AS n,
                               sum(adet)::float8 / count(DISTINCT cv_id) AS ort_uzunluk FROM cv_terim) g
            GROUP BY t.cv_id
            """,
    };

    /// <summary>
    /// Kaynakları "ham+ozet+bm25" biçiminde alır ve uygun tüm CV'leri sıralı döner.
    /// Filtre, sıralamadan ÖNCE uygulanır; RRF sıraları yalnızca uygun adaylar arasında hesaplanır.
    /// </summary>
    public static async Task<List<Aday>> SiralaAsync(NpgsqlDataSource db, string ilanKod, string kaynaklar, bool filtreli)
    {
        // Kaynak adları yalnızca sözlükteki sabit SQL'leri seçer; kullanıcı girdisi SQL'e yazılmaz.
        var adlar = kaynaklar.Split('+');
        var bilinmeyen = adlar.FirstOrDefault(a => !Kaynaklar.ContainsKey(a));
        if (bilinmeyen is not null)
            throw new ArgumentException($"Bilinmeyen kaynak: {bilinmeyen}. Seçenekler: {string.Join(", ", Kaynaklar.Keys)}");

        var cteler = string.Join(",\n", adlar.Select((a, n) =>
            $"k{n} AS (SELECT cv_id, row_number() OVER (ORDER BY skor DESC, cv_id) AS sira FROM ({Kaynaklar[a]}) x)"));
        var toplam = string.Join(" + ", adlar.Select((_, n) => $"coalesce(1.0 / ({RrfSabiti} + k{n}.sira), 0)"));
        var siralar = string.Join(", ", adlar.Select((_, n) => $"k{n}.sira::int"));
        var joinler = string.Join("\n", adlar.Select((_, n) => $"LEFT JOIN k{n} ON k{n}.cv_id = u.id"));

        await using var cmd = db.CreateCommand($"""
            WITH i AS MATERIALIZED (SELECT * FROM ilan WHERE kod = $1),
            uygun AS MATERIALIZED (
                SELECT c.* FROM cv c, i
                WHERE NOT $2 OR ((i.sehir IS NULL OR c.sehir = i.sehir) AND c.deneyim_yili >= i.min_deneyim)),
            {cteler}
            SELECT u.kod, u.rol, coalesce(u.zor_vaka, 'normal'), u.sehir, u.deneyim_yili,
                   ({toplam})::float8 AS rrf, ARRAY[{siralar}]
            FROM uygun u
            {joinler}
            ORDER BY rrf DESC, u.id
            """);
        cmd.Parameters.Add(new() { Value = ilanKod });
        cmd.Parameters.Add(new() { Value = filtreli });

        var liste = new List<Aday>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            liste.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4),
                r.GetDouble(5), r.GetFieldValue<int?[]>(6)));
        return liste;
    }
}
