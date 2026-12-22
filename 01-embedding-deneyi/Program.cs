// Deney 1: Embedding "anlamı" yakalıyor mu?
// Birkaç ilan ve CV cümlesini embed edip aralarındaki cosine similarity'ye bakıyoruz.

using System.Net.Http.Json;
using System.Text;

Console.OutputEncoding = Encoding.UTF8;

var ilanlar = new (string Kod, string Metin)[]
{
    ("İ1 .NET",     "Mikroservis mimarisinde .NET Core ile backend geliştirecek kıdemli yazılım mühendisi arıyoruz."),
    ("İ2 Satış",    "Mağazalarımızda müşteri deneyimini yönetecek satış danışmanı aranıyor."),
    ("İ3 Muhasebe", "Ön muhasebe, fatura takibi ve e-defter süreçlerini yürütecek muhasebe uzmanı."),
    ("İ4 Frontend", "React ve TypeScript ile kullanıcı arayüzleri geliştirecek frontend developer."),
};

// Bilerek "zor vakalar" koyduk: farklı kelimelerle aynı anlam, İngilizce metin, anahtar kelime tuzağı.
var cvler = new (string Kod, string Metin)[]
{
    ("C1", "7 yıldır C# ve ASP.NET Core ile dağıtık sistemler geliştiriyorum, Kafka ve Docker deneyimim var."), // İ1: farklı kelimeler
    ("C2", "Senior backend engineer, built scalable REST APIs with .NET and Azure."),                         // İ1: İngilizce
    ("C3", "Java Spring Boot ile bankacılık uygulamaları geliştirdim."),                                      // İ1'e yakın ama .NET değil
    ("C4", "Hazır giyim mağazasında 3 yıl satış ve kasa sorumlusu olarak çalıştım."),                         // İ2
    ("C5", "Logo ve Mikro programlarında cari hesap, fatura ve beyanname işlemleri yaptım."),                 // İ3: "muhasebe" kelimesi yok
    ("C6", "Vue.js ve JavaScript ile web arayüzleri geliştiriyorum."),                                         // İ4'e yakın
    ("C7", "Restoran mutfağında aşçı yardımcısı olarak çalıştım."),                                           // hiçbiri
    ("C8", ".NET bilgim yok ama satış ekiplerini yönettim."),                                                 // tuzak: ".NET" geçiyor
};

using var http = new HttpClient { BaseAddress = new Uri("http://localhost:11434") };

// Ollama /api/embed birden fazla metni tek istekte alabiliyor.
async Task<float[][]> EmbedAsync(IEnumerable<string> metinler)
{
    var yanit = await http.PostAsJsonAsync("/api/embed", new { model = "bge-m3", input = metinler.ToArray() });
    yanit.EnsureSuccessStatusCode();
    var govde = await yanit.Content.ReadFromJsonAsync<EmbedYaniti>();
    return govde!.Embeddings;
}

// Cosine similarity: iki vektör arasındaki açının kosinüsü. 1 = aynı yön (aynı anlam), 0 = alakasız.
static double Cosine(float[] a, float[] b)
{
    double carpim = 0, normA = 0, normB = 0;
    for (var i = 0; i < a.Length; i++)
    {
        carpim += a[i] * b[i];
        normA += a[i] * a[i];
        normB += b[i] * b[i];
    }
    return carpim / (Math.Sqrt(normA) * Math.Sqrt(normB));
}

var ilanVektorleri = await EmbedAsync(ilanlar.Select(x => x.Metin));
var cvVektorleri = await EmbedAsync(cvler.Select(x => x.Metin));

Console.WriteLine($"Vektör boyutu: {ilanVektorleri[0].Length}");
Console.WriteLine($"İlk 5 değer (İ1): [{string.Join(", ", ilanVektorleri[0].Take(5).Select(v => v.ToString("F4")))}, ...]\n");

// Benzerlik matrisi
Console.Write("".PadRight(13));
foreach (var cv in cvler) Console.Write(cv.Kod.PadLeft(7));
Console.WriteLine();

for (var i = 0; i < ilanlar.Length; i++)
{
    Console.Write(ilanlar[i].Kod.PadRight(13));
    var skorlar = cvVektorleri.Select(v => Cosine(ilanVektorleri[i], v)).ToArray();
    var enIyi = Array.IndexOf(skorlar, skorlar.Max());
    for (var j = 0; j < skorlar.Length; j++)
    {
        Console.ForegroundColor = j == enIyi ? ConsoleColor.Green : ConsoleColor.Gray;
        Console.Write(skorlar[j].ToString("F3").PadLeft(7));
    }
    Console.ResetColor();
    Console.WriteLine();
}

// Her ilan için sıralı ilk 3 aday: vector DB'nin "top-k" araması tam olarak bunu yapacak.
Console.WriteLine("\nHer ilan için ilk 3 aday:");
for (var i = 0; i < ilanlar.Length; i++)
{
    var ilk3 = cvler
        .Select((cv, j) => (cv.Kod, cv.Metin, Skor: Cosine(ilanVektorleri[i], cvVektorleri[j])))
        .OrderByDescending(x => x.Skor)
        .Take(3);
    Console.WriteLine($"\n{ilanlar[i].Kod}: {ilanlar[i].Metin}");
    foreach (var (kod, metin, skor) in ilk3)
        Console.WriteLine($"   {skor:F3}  {kod}  {metin}");
}

record EmbedYaniti(float[][] Embeddings);
