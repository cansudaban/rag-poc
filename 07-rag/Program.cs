// Deney 7: RAG'in tamamı. Retrieval'ın getirdiği adayları LLM ilanla karşılaştırıp gerekçeli karar verir.
//
//   dotnet run -- cift I13:CV169 ...   → verilen ilan-CV çiftlerini değerlendirip basar, kaydetmez
//   dotnet run -- ilan I13             → bir ilan için uçtan uca RAG: adayları bul, değerlendir, listele
//   dotnet run -- hepsi                → ölçüm için tüm çiftleri değerlendirir (kaldığı yerden devam eder)
//   dotnet run -- rapor                → kararları "doğru cevap" ile karşılaştırır

using System.Text;
using RagPoc.Ortak;

Console.OutputEncoding = Encoding.UTF8;

const string Kaynaklar = "ham+ozet";
const int AdaySayisi = 10;
const int Paralellik = 4;


var ilanlar = VeriSeti.Ilanlar().ToDictionary(i => i.Kod);
var cvler = VeriSeti.Cvler().ToDictionary(c => c.Kod);
using var degerlendirici = new Degerlendirici();
await using var db = await Veritabani.AcAsync();

switch (args.FirstOrDefault())
{
    case "cift":
        await CalistirAsync(args[1..].Select(a => (Ilan: a.Split(':')[0], Cv: a.Split(':')[1])).ToList(), Yaz);
        return 0;

    case "ilan":
        var adaylar = await AdaylarAsync(args[1]);
        var kararlar = new List<Kayit>();
        await CalistirAsync(adaylar.Select(a => (args[1], a.Kod)).ToList(), kararlar.Add);
        Console.WriteLine($"{ilanlar[args[1]].Baslik}: {adaylar.Count} aday değerlendirildi\n");
        foreach (var k in kararlar.OrderBy(k => k.Karar switch { "uygun" => 0, "kismen" => 1, _ => 2 })
                     .ThenBy(k => adaylar.FindIndex(a => a.Kod == k.Cv)))
            Yaz(k);
        return 0;

    case "hepsi":
        var ciftler = (await OlcumCiftleriAsync()).Select(c => (c.Ilan, c.Cv)).Distinct().ToList();
        var hazir = Degerlendirici.KayitlariOku().Select(k => (k.Ilan, k.Cv)).ToHashSet();
        var kalan = ciftler.Where(c => !hazir.Contains(c)).ToList();
        Console.WriteLine($"Toplam {ciftler.Count} çift, kalan {kalan.Count}");
        var biten = 0;
        await CalistirAsync(kalan, k =>
        {
            Degerlendirici.Kaydet(k);
            if (++biten % 20 == 0) Console.WriteLine($"{biten}/{kalan.Count}");
        });
        return 0;

    case "rapor":
        await RaporAsync();
        return 0;

    default:
        Console.WriteLine("Kullanım: cift <ilan:cv ...> | ilan <kod> | hepsi | rapor");
        return 1;
}

async Task<List<Aday>> AdaylarAsync(string ilanKod) =>
    (await Arama.SiralaAsync(db, ilanKod, Kaynaklar, filtreli: true)).Take(AdaySayisi).ToList();

// Ölçüm kümesi: (1) her ilanın filtreli ilk 10 adayı, (2) her tuzak CV'nin en üst sıraya çıktığı ilan (filtresiz).
async Task<List<(string Ilan, string Cv, bool Tuzak)>> OlcumCiftleriAsync()
{
    var ciftler = new List<(string, string, bool)>();
    var tuzakEnIyi = new Dictionary<string, (string Ilan, int Sira)>();
    foreach (var ilan in ilanlar.Keys)
    {
        ciftler.AddRange((await AdaylarAsync(ilan)).Select(a => (ilan, a.Kod, false)));
        var tum = await Arama.SiralaAsync(db, ilan, Kaynaklar, filtreli: false);
        for (var n = 0; n < tum.Count; n++)
            if (tum[n].ZorVaka == "anahtar-kelime-tuzagi" && (!tuzakEnIyi.TryGetValue(tum[n].Kod, out var e) || n < e.Sira))
                tuzakEnIyi[tum[n].Kod] = (ilan, n);
    }
    ciftler.AddRange(tuzakEnIyi.Select(t => (t.Value.Ilan, t.Key, true)));
    return ciftler;
}

async Task CalistirAsync(List<(string Ilan, string Cv)> ciftler, Action<Kayit> sonuc)
{
    var kilit = new object();
    await Parallel.ForEachAsync(ciftler, new ParallelOptions { MaxDegreeOfParallelism = Paralellik }, async (c, _) =>
    {
        var kayit = await degerlendirici.DegerlendirAsync(ilanlar[c.Ilan], cvler[c.Cv]);
        lock (kilit) sonuc(kayit);
    });
}

void Yaz(Kayit k) => Console.WriteLine(
    $"[{k.Karar.ToUpperInvariant()}] {k.Ilan} × {k.Cv} (etiket: {cvler[k.Cv].Rol})\n  Meslek : {k.Meslek}\n  Gerekçe: {k.Gerekce}\n  Kanıt  : {(k.KanitGercek ? "✓" : "✗ CV'DE YOK")} \"{k.Kanit}\"\n");

async Task RaporAsync()
{
    var kayitlar = Degerlendirici.KayitlariOku().ToDictionary(k => (k.Ilan, k.Cv));
    var ciftler = await OlcumCiftleriAsync();
    var eksik = ciftler.Count(c => !kayitlar.ContainsKey((c.Ilan, c.Cv)));
    if (eksik > 0) throw new InvalidOperationException($"{eksik} çift henüz değerlendirilmedi, önce 'hepsi' çalıştır.");

    string Etiket(string ilan, string cv) => cvler[cv].Rol == ilanlar[ilan].Rol ? "aynı rol"
        : ilanlar[ilan].YakinRoller.Contains(cvler[cv].Rol) ? "yakın rol" : "başka meslek";

    var ana = ciftler.Where(c => !c.Tuzak).Select(c => kayitlar[(c.Ilan, c.Cv)]).ToList();
    Console.WriteLine($"Filtreli ilk {AdaySayisi} aday, {ana.Count} çift\n");
    Console.WriteLine($"{"Gerçek etiket",-14} {"uygun",7} {"kismen",7} {"degil",7} {"hata",6}");
    foreach (var g in ana.GroupBy(k => Etiket(k.Ilan, k.Cv)).OrderBy(g => g.Key))
        Console.WriteLine($"{g.Key,-14} {g.Count(k => k.Karar == "uygun"),7} {g.Count(k => k.Karar == "kismen"),7} {g.Count(k => k.Karar == "uygun_degil"),7} {g.Count(k => k.Karar == "hata"),6}");

    var dogru = ana.Count(k => Etiket(k.Ilan, k.Cv) == "aynı rol");
    void Satir(string ad, Func<Kayit, bool> sec)
    {
        var s = ana.Where(sec).ToList();
        var d = s.Count(k => Etiket(k.Ilan, k.Cv) == "aynı rol");
        Console.WriteLine($"  {ad,-28} {s.Count,4} aday   precision %{100.0 * d / s.Count:F0}   korunan doğru aday {d}/{dogru} (%{100.0 * d / dogru:F0})");
    }
    Console.WriteLine();
    Satir("Yalnız retrieval", _ => true);
    Satir("LLM: uygun + kismen", k => k.Karar is "uygun" or "kismen");
    Satir("LLM: yalnız uygun", k => k.Karar == "uygun");

    var tuzak = ciftler.Where(c => c.Tuzak).Select(c => kayitlar[(c.Ilan, c.Cv)]).ToList();
    Console.WriteLine($"\nTuzak CV'ler (en çok benzedikleri ilanda): {tuzak.Count(k => k.Karar == "uygun_degil")}/{tuzak.Count} elendi, {tuzak.Count(k => k.Karar == "kismen")} kısmen, {tuzak.Count(k => k.Karar == "uygun")} uygun");
    foreach (var k in tuzak.Where(k => k.Karar != "uygun_degil")) Console.WriteLine($"  {k.Karar}: {k.Ilan} × {k.Cv} ({cvler[k.Cv].Rol}) {k.Gerekce}");

    var hepsi = kayitlar.Values.ToList();
    Console.WriteLine($"\nKanıtı CV'de birebir bulunan: {hepsi.Count(k => k.KanitGercek)}/{hepsi.Count}");
    Console.WriteLine("\nLLM'in elediği aynı roldeki adaylar:");
    foreach (var k in ana.Where(k => Etiket(k.Ilan, k.Cv) == "aynı rol" && k.Karar == "uygun_degil"))
        Console.WriteLine($"  {k.Ilan} × {k.Cv} ({cvler[k.Cv].ZorVaka ?? "normal"}) {k.Gerekce}");
    Console.WriteLine("\nLLM'in 'uygun' dediği başka meslekler:");
    foreach (var k in ana.Where(k => Etiket(k.Ilan, k.Cv) == "başka meslek" && k.Karar == "uygun"))
        Console.WriteLine($"  {k.Ilan} × {k.Cv} ({cvler[k.Cv].Rol}) {k.Gerekce}");
}
