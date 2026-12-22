// Deney 5: CV'leri embed etmeden önce LLM ile standart terimlere çevirmek.
//
//   dotnet run -- dene <model> CV012 CV131 ...   → sadece ekrana basar, hiçbir şey kaydetmez
//   dotnet run -- ozetle                         → tüm CV ve ilanları özetler (kaldığı yerden devam eder)
//   dotnet run -- yukle                          → özetleri embed edip embedding_ozet kolonuna yazar
//
// Prompt'ta veri setinden örnek ya da rol listesi YOK: olsaydı cevabı modele sızdırmış olurduk
// ve ölçüm gerçekte olduğundan iyi görünürdü.

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Pgvector;
using RagPoc.Ortak;

Console.OutputEncoding = Encoding.UTF8;

const string Sistem = """
    Sana bir CV ya da iş ilanı metni verilecek. Metni arama motoru için standart terimlerle özetle.
    Kurallar:
    - Dolaylı anlatımları sektörde yaygın kullanılan standart meslek, teknoloji ve süreç adlarına çevir.
    - Hobi, gönüllülük, kişilik özelliği, ehliyet gibi mesleki olmayan bilgileri beceri olarak YAZMA. Mesleki beceri azsa kısa liste yaz.
    - Metinde olmayan ya da metinden kesin olarak çıkmayan bir beceriyi EKLEME.
    - Kişi bir işi yapmadığını söylüyorsa onu beceri olarak yazma.
    - Kişinin şu anki mesleğini yaz, eski mesleğini değil.
    - Türkçe yaz. Sadece şu iki satırı yaz, başka hiçbir şey yazma:
    Meslek: <standart meslek adı>
    Beceriler: <virgülle ayrılmış en fazla 8 beceri>

    Örnek girdi: Dört yıldır bir üniversitede okurların aradığı kitapları bulmasına yardım ediyor, gelen yayınları konularına göre sınıflandırıyorum. Satranç oynar, yüzmeyi severim. Sürücü belgem var, enerjik biriyim.
    Örnek çıktı:
    Meslek: Kütüphaneci
    Beceriler: Kataloglama, Yayın Sınıflandırma, Okuyucu Hizmetleri
    """;
const int MaksToken = 120;
const int Paralellik = 4;   // docker-compose'daki OLLAMA_NUM_PARALLEL ile aynı olmalı

var komut = args.FirstOrDefault();
var girdiler = VeriSeti.Cvler().Select(c => (c.Kod, c.Metin))
    .Concat(VeriSeti.Ilanlar().Select(i => (i.Kod, Metin: $"{i.Baslik}. {i.Metin}")))
    .ToList();
var ozetDosyasi = Path.Combine(VeriSeti.DataKlasoru(), "ozetler.jsonl");

switch (komut)
{
    case "dene": await DeneAsync(args[1], args[2..]); return 0;
    case "ozetle": await OzetleAsync(); return 0;
    case "yukle": await YukleAsync(); return 0;
    default: Console.WriteLine("Kullanım: dene <model> <kod...> | ozetle | yukle"); return 1;
}

async Task DeneAsync(string model, string[] kodlar)
{
    using var llm = new Llm(model);
    var toplam = Stopwatch.StartNew();
    await Parallel.ForEachAsync(girdiler.Where(g => kodlar.Contains(g.Kod)),
        new ParallelOptions { MaxDegreeOfParallelism = Paralellik }, async (g, _) =>
        {
            var ozet = await llm.SorAsync(Sistem, g.Metin, MaksToken);
            Console.WriteLine($"[{g.Kod}]\n{ozet}\n");
        });
    Console.WriteLine($"Toplam {toplam.Elapsed.TotalSeconds:F1} sn, CV başına {toplam.Elapsed.TotalSeconds / kodlar.Length:F1} sn");
}

Dictionary<string, string> OzetleriOku() => File.Exists(ozetDosyasi)
    ? File.ReadLines(ozetDosyasi).Select(s => JsonSerializer.Deserialize<Ozet>(s)!).ToDictionary(o => o.Kod, o => o.Metin)
    : [];

async Task OzetleAsync()
{
    using var llm = new Llm();
    var hazir = OzetleriOku();
    var kalan = girdiler.Where(g => !hazir.ContainsKey(g.Kod)).ToList();
    Console.WriteLine($"Hazır: {hazir.Count}, kalan: {kalan.Count}, model: {llm.Model}");
    var sure = Stopwatch.StartNew();
    using var kilit = new SemaphoreSlim(1);
    var biten = 0;
    await Parallel.ForEachAsync(kalan, new ParallelOptions { MaxDegreeOfParallelism = Paralellik }, async (g, iptal) =>
    {
        var ozet = await llm.SorAsync(Sistem, g.Metin, MaksToken);
        await kilit.WaitAsync(iptal);
        try
        {
            await File.AppendAllTextAsync(ozetDosyasi, JsonSerializer.Serialize(new Ozet(g.Kod, ozet)) + "\n", iptal);
            if (++biten % 20 == 0) Console.WriteLine($"{biten}/{kalan.Count}  {sure.Elapsed.TotalMinutes:F1} dk");
        }
        finally { kilit.Release(); }
    });
    Console.WriteLine($"Bitti: {sure.Elapsed.TotalMinutes:F1} dk");
}

async Task YukleAsync()
{
    var ozetler = OzetleriOku();
    var eksik = girdiler.Where(g => !ozetler.ContainsKey(g.Kod)).Select(g => g.Kod).ToList();
    if (eksik.Count > 0) throw new InvalidOperationException($"Özeti eksik {eksik.Count} kayıt var, önce 'ozetle' çalıştır.");

    await using var db = await Veritabani.AcAsync();
    await using (var sema = db.CreateCommand("""
        ALTER TABLE cv   ADD COLUMN IF NOT EXISTS ozet text, ADD COLUMN IF NOT EXISTS embedding_ozet vector(1024);
        ALTER TABLE ilan ADD COLUMN IF NOT EXISTS ozet text, ADD COLUMN IF NOT EXISTS embedding_ozet vector(1024);
        """))
        await sema.ExecuteNonQueryAsync();

    using var embedder = new Embedder();
    var vektorler = await embedder.EmbedAsync(girdiler.Select(g => ozetler[g.Kod]).ToList());
    for (var i = 0; i < girdiler.Count; i++)
    {
        var tablo = girdiler[i].Kod.StartsWith("CV") ? "cv" : "ilan";
        await using var cmd = db.CreateCommand(
            $"UPDATE {tablo} SET ozet = $1, embedding_ozet = $2, last_modify_date = now() WHERE kod = $3");
        cmd.Parameters.Add(new() { Value = ozetler[girdiler[i].Kod] });
        cmd.Parameters.Add(new() { Value = new Vector(vektorler[i]) });
        cmd.Parameters.Add(new() { Value = girdiler[i].Kod });
        if (await cmd.ExecuteNonQueryAsync() != 1) throw new InvalidOperationException($"{girdiler[i].Kod} veritabanında yok.");
    }
    Console.WriteLine($"{girdiler.Count} özet embed edilip yüklendi.");
}

record Ozet(string Kod, string Metin);
