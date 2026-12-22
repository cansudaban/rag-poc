// Deney 6: Hybrid search. Vektör ve kelime aramasının sıralamalarını RRF ile birleştirmek.
//
//   dotnet run                 → BM25 için kelime tablosunu (cv_terim) kurar
//   dotnet run -- I18          → bir ilan için adayları ve her kaynaktaki sıralarını gösterir
//
// 03-veri-yukleme tekrar çalıştırılırsa cv_terim de yeniden kurulmalı.

using System.Text;
using RagPoc.Ortak;

Console.OutputEncoding = Encoding.UTF8;
await using var db = await Veritabani.AcAsync();

if (args.Length == 0)
{
    // Ters index: hangi kelime kökü hangi CV'de kaç kez geçiyor?
    // 'turkish' ayarı kökleri bulur ("faturaları" → "fatura") ve "ve, ile, bir" gibi kelimeleri atar.
    await using var cmd = db.CreateCommand("""
        DROP TABLE IF EXISTS cv_terim;
        CREATE TABLE cv_terim (
            id               bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            cv_id            bigint      NOT NULL,
            terim            text        NOT NULL,
            adet             int         NOT NULL,
            creation_date    timestamptz NOT NULL DEFAULT now(),
            last_modify_date timestamptz NOT NULL DEFAULT now()
        );
        INSERT INTO cv_terim (cv_id, terim, adet)
        SELECT c.id, t.lexeme, cardinality(t.positions)
        FROM cv c, unnest(to_tsvector('turkish', c.metin)) t;
        CREATE INDEX ix_cv_terim_terim ON cv_terim (terim);
        """);
    await cmd.ExecuteNonQueryAsync();

    await using var say = db.CreateCommand("SELECT count(*), count(DISTINCT terim), count(DISTINCT cv_id) FROM cv_terim");
    await using var r = await say.ExecuteReaderAsync();
    await r.ReadAsync();
    Console.WriteLine($"cv_terim kuruldu: {r.GetInt64(0)} satır, {r.GetInt64(1)} farklı terim, {r.GetInt64(2)} CV.");
    return;
}

const string Kaynaklar = "ham+ozet+bm25";
var adaylar = await Arama.SiralaAsync(db, args[0], Kaynaklar, filtreli: false);
Console.WriteLine($"{args[0]} için ilk 10 ({Kaynaklar}, filtresiz)\n");
Console.WriteLine("  #  CV     rol                  zor vaka                ham  ozet  bm25");
foreach (var (a, n) in adaylar.Take(10).Select((a, n) => (a, n + 1)))
    Console.WriteLine($" {n,2}  {a.Kod}  {a.Rol,-20} {a.ZorVaka,-22} {string.Join(" ", a.KaynakSiralari.Select(s => $"{s?.ToString() ?? "-",5}"))}");