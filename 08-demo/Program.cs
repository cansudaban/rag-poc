// Deney 8: Demo ekranı. http://localhost:5080
// Kararlar varsayılan olarak 07-rag'in kaydettiği sonuçlardan gelir; "Canlı değerlendir" LLM'i o an çalıştırır.

using RagPoc.Ortak;

const string Kaynaklar = "ham+ozet";
const int AdaySayisi = 10;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:5080"); // yalnızca bu makineden erişilebilir
var app = builder.Build();

await using var db = await Veritabani.AcAsync();
using var degerlendirici = new Degerlendirici();
var ilanlar = VeriSeti.Ilanlar().ToDictionary(i => i.Kod);
var cvler = VeriSeti.Cvler().ToDictionary(c => c.Kod);

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/ilanlar", () => ilanlar.Values.Select(i => new { i.Kod, i.Baslik, i.Metin, i.Sehir, i.MinDeneyim }));

app.MapGet("/api/ilanlar/{kod}/adaylar", async (string kod) =>
{
    if (!ilanlar.TryGetValue(kod, out var ilan)) return Results.NotFound();
    var kayitlar = Degerlendirici.KayitlariOku().Where(k => k.Ilan == kod).ToDictionary(k => k.Cv);
    var adaylar = (await Arama.SiralaAsync(db, kod, Kaynaklar, filtreli: true)).Take(AdaySayisi);
    return Results.Ok(adaylar.Select((a, n) => new
    {
        Sira = n + 1,
        a.Kod,
        a.Sehir,
        a.DeneyimYili,
        cvler[a.Kod].Metin,
        HamSira = a.KaynakSiralari[0],
        OzetSira = a.KaynakSiralari[1],
        // Yalnızca ölçüm için: ekranda "Doğru cevabı göster" açılınca görünür, LLM'e verilmez.
        GercekRol = a.Rol,
        Eslesme = a.Rol == ilan.Rol ? "ayni" : ilan.YakinRoller.Contains(a.Rol) ? "yakin" : "farkli",
        Karar = kayitlar.GetValueOrDefault(a.Kod),
    }));
});

app.MapPost("/api/ilanlar/{ilanKod}/adaylar/{cvKod}/degerlendir", async (string ilanKod, string cvKod) =>
    ilanlar.TryGetValue(ilanKod, out var ilan) && cvler.TryGetValue(cvKod, out var cv)
        ? Results.Ok(await degerlendirici.DegerlendirAsync(ilan, cv))
        : Results.NotFound());

app.Run();