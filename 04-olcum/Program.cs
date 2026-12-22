// Deney 4: Retrieval kalitesini ölçmek.
//
//   dotnet run -- <etiket> [kaynaklar]
//                               → verilen arama kaynaklarını (ör. ham+ozet+bm25, varsayılan: ham) ölçer, sonuçları sonuclar/<etiket>.json'a yazar
//                                 ve önceki tüm sonuçlarla karşılaştırma tablosu basar.
//
// "Doğru cevap" (relevant) = ilanla aynı role sahip CV. Yakın roller (ör. .NET ↔ Java) doğru sayılmaz.
//
// İki bakış açısı:
//   FİLTRELİ  : Ürün gibi; önce şehir + deneyim filtresi, sonra benzerlik sıralaması.
//               Uygun aday sayısı az (2-16), metrikler oynak olabilir.
//   FİLTRESİZ : Saf embedding kalitesi; 200 CV içinde aynı roldeki 16 adayı ne kadar yukarı taşıyabiliyor?

using System.Text;
using System.Text.Json;
using RagPoc.Ortak;

Console.OutputEncoding = Encoding.UTF8;
var etiket = args.FirstOrDefault() ?? "baseline";
var kaynaklar = args.ElementAtOrDefault(1) ?? "ham";

await using var db = await Veritabani.AcAsync();

var ilanlar = new List<IlanSatiri>();
await using (var cmd = db.CreateCommand("SELECT kod, rol, sehir, min_deneyim, baslik FROM ilan ORDER BY kod"))
await using (var r = await cmd.ExecuteReaderAsync())
    while (await r.ReadAsync())
        ilanlar.Add(new(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetInt32(3), r.GetString(4)));

var ilanSonuclari = new List<IlanSonucu>();
var dogruAdayKonumlari = new List<(string ZorVaka, int Sira)>();     // filtresiz: her (ilan, doğru CV) çifti
var yabanciIstilasi = new List<(string Ilan, Aday Aday, int Sira)>(); // filtresiz: ilk 10'a giren başka meslekler

foreach (var ilan in ilanlar)
{
    // LIMIT yok: tüm uygun CV'lerin kesin sıralamasını alıyoruz.
    var tum = await Arama.SiralaAsync(db, ilan.Kod, kaynaklar, filtreli: false);
    var filtreli = await Arama.SiralaAsync(db, ilan.Kod, kaynaklar, filtreli: true);

    var f = Metrikler.Hesapla(filtreli, ilan.Rol);
    var s = Metrikler.Hesapla(tum, ilan.Rol);
    ilanSonuclari.Add(new(ilan.Kod, ilan.Baslik, f.UygunSayisi, f.Recall5, f.Recall10, f.Mrr, s.Recall10, s.RPrecision, s.Mrr));

    for (var i = 0; i < tum.Count; i++)
    {
        if (tum[i].Rol == ilan.Rol) dogruAdayKonumlari.Add((tum[i].ZorVaka, i + 1));
        else if (i < 10) yabanciIstilasi.Add((ilan.Kod, tum[i], i + 1));
    }
}

// ---------------- Rapor ----------------
Console.WriteLine($"Ölçüm: {etiket}   ({ilanlar.Count} ilan)\n");
Console.WriteLine("                                                ── FİLTRELİ ──────────────   ── FİLTRESİZ ──────────");
Console.WriteLine("İlan                                      uygun  rec@5  rec@10   MRR     rec@10  R-prec   MRR");
foreach (var x in ilanSonuclari)
    Console.WriteLine($"{x.Kod} {Kisalt(x.Baslik, 37),-37} {x.UygunSayisi,5}  {Yuzde(x.FRecall5),5} {Yuzde(x.FRecall10),6} {x.FMrr,6:F2}     {Yuzde(x.SRecall10),5} {Yuzde(x.SRPrecision),6} {x.SMrr,6:F2}");

var ozet = new Ozet(
    etiket, DateTime.Now,
    ilanSonuclari.Average(x => x.FRecall5), ilanSonuclari.Average(x => x.FRecall10), ilanSonuclari.Average(x => x.FMrr),
    ilanSonuclari.Average(x => x.SRecall10), ilanSonuclari.Average(x => x.SRPrecision), ilanSonuclari.Average(x => x.SMrr),
    dogruAdayKonumlari.GroupBy(x => x.ZorVaka).ToDictionary(g => g.Key, g => g.Count(x => x.Sira <= 16) / (double)g.Count()));

Console.WriteLine(new string('─', 98));
Console.WriteLine($"{"ORTALAMA",-44} {Yuzde(ozet.FRecall5),7} {Yuzde(ozet.FRecall10),6} {ozet.FMrr,6:F2}     {Yuzde(ozet.SRecall10),5} {Yuzde(ozet.SRPrecision),6} {ozet.SMrr,6:F2}");

Console.WriteLine("\nZor vaka kırılımı (filtresiz): doğru adayın ilk 16'ya girme oranı ve ortanca sırası");
foreach (var g in dogruAdayKonumlari.GroupBy(x => x.ZorVaka).OrderBy(g => g.Count(x => x.Sira <= 16) / (double)g.Count()))
{
    var siralar = g.Select(x => x.Sira).Order().ToList();
    var oran = g.Count(x => x.Sira <= 16) / (double)g.Count();
    Console.WriteLine($"  {g.Key,-22} {g.Count(),3} çift   ilk16: {Yuzde(oran),4}  {Cubuk(oran)}  ortanca sıra: {siralar[siralar.Count / 2]}");
}

Console.WriteLine("\nİlk 10'a en sık sızan başka meslekten CV'ler (filtresiz):");
foreach (var g in yabanciIstilasi.GroupBy(x => x.Aday.Kod).OrderByDescending(g => g.Count()).Take(8))
{
    var a = g.First().Aday;
    Console.WriteLine($"  {a.Kod} ({a.Rol}, {a.ZorVaka}) → {g.Count()} ilanda: {string.Join(", ", g.Select(x => $"{x.Ilan}#{x.Sira}"))}");
}

// ---------------- Kaydet ve karşılaştır ----------------
var klasor = Path.Combine(Path.GetDirectoryName(VeriSeti.DataKlasoru())!, "sonuclar");
Directory.CreateDirectory(klasor);
var jsonAyar = new JsonSerializerOptions { WriteIndented = true };
// Önce geçici dosyaya yazıp taşıyoruz: aynı anda çalışan başka bir ölçüm yarım dosya okumasın.
var gecici = Path.Combine(klasor, $"{etiket}.tmp");
await File.WriteAllTextAsync(gecici, JsonSerializer.Serialize(ozet, jsonAyar));
File.Move(gecici, Path.Combine(klasor, $"{etiket}.json"), overwrite: true);

var tumOzetler = Directory.GetFiles(klasor, "*.json")
    .Select(p => JsonSerializer.Deserialize<Ozet>(File.ReadAllText(p))!)
    .OrderBy(o => o.Tarih).ToList();
Console.WriteLine($"\nSkor tablosu ({klasor}):");
Console.WriteLine("  Deney                     F-rec@5  F-rec@10  F-MRR   S-rec@10  S-R-prec  S-MRR");
foreach (var o in tumOzetler)
    Console.WriteLine($"  {o.Etiket,-24} {Yuzde(o.FRecall5),7} {Yuzde(o.FRecall10),8} {o.FMrr,6:F2} {Yuzde(o.SRecall10),9} {Yuzde(o.SRPrecision),9} {o.SMrr,6:F2}");

static string Yuzde(double d) => $"%{d * 100:F0}";
static string Kisalt(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";
static string Cubuk(double d) => new string('█', (int)Math.Round(d * 20)).PadRight(20, '·');

record IlanSatiri(string Kod, string Rol, string? Sehir, int MinDeneyim, string Baslik);
record IlanSonucu(string Kod, string Baslik, int UygunSayisi,
    double FRecall5, double FRecall10, double FMrr, double SRecall10, double SRPrecision, double SMrr);
record Ozet(string Etiket, DateTime Tarih,
    double FRecall5, double FRecall10, double FMrr, double SRecall10, double SRPrecision, double SMrr,
    Dictionary<string, double> ZorVakaIlk16);

static class Metrikler
{
    /// <summary>
    /// recall@k   : ilk k'ya sığabilecek doğru adayların (min(R, k)) kaçı gerçekten ilk k'da?
    /// R-precision: doğru aday sayısı R ise, ilk R sonucun ne kadarı doğru? (recall@R ile aynı)
    /// MRR        : ilk doğru aday kaçıncı sırada? 1/sıra (1. sırada = 1.0, 4. sırada = 0.25)
    /// </summary>
    public static (int UygunSayisi, double Recall5, double Recall10, double RPrecision, double Mrr) Hesapla(List<Aday> sirali, string rol)
    {
        var dogruMu = sirali.Select(a => a.Rol == rol).ToList();
        var r = dogruMu.Count(d => d);
        if (r == 0) return (0, 0, 0, 0, 0);
        // min(r, k)'ya bölüyoruz: 16 doğru aday varken ilk 5'in hepsi doğruysa bu %100 sayılmalı, %31 değil.
        double RecallAt(int k) => dogruMu.Take(k).Count(d => d) / (double)Math.Min(r, k);
        var ilkDogru = dogruMu.IndexOf(true);
        return (r, RecallAt(5), RecallAt(10), RecallAt(r), 1.0 / (ilkDogru + 1));
    }
}
