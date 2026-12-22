using System.Text.Json;

namespace RagPoc.Ortak;

/// <summary>Bir iş ilanı. Rol ve yakın roller, değerlendirmede "doğru cevap" olarak kullanılır.</summary>
public record Ilan(
    string Kod,
    string Rol,
    string[] YakinRoller,
    string? Sehir,          // null = uzaktan çalışma, şehir filtresi yok
    int MinDeneyim,
    string Baslik,
    string Metin);

/// <summary>Sentetik CV. ZorVaka, adayın embedding açısından neden zor olabileceğini etiketler.</summary>
public record Cv(
    string Kod,
    string Rol,
    string Sehir,
    int DeneyimYili,
    string? ZorVaka,
    string Metin);

public static class VeriSeti
{
    private static readonly JsonSerializerOptions Ayarlar = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    /// <summary>Çalışılan klasörden yukarı doğru çıkarak data/ilanlar.json dosyasını bulur.</summary>
    public static string DataKlasoru()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var aday = Path.Combine(d.FullName, "data");
            if (File.Exists(Path.Combine(aday, "ilanlar.json"))) return aday;
        }
        throw new DirectoryNotFoundException("data/ilanlar.json bulunamadı.");
    }

    public static IReadOnlyList<Ilan> Ilanlar() =>
        Oku<List<Ilan>>(Path.Combine(DataKlasoru(), "ilanlar.json"));

    /// <summary>data/cv-parca-*.json dosyalarının hepsini birleştirir.</summary>
    public static IReadOnlyList<Cv> Cvler() =>
        Directory.GetFiles(DataKlasoru(), "cv-parca-*.json")
            .Order()
            .SelectMany(Oku<List<Cv>>)
            .ToList();

    private static T Oku<T>(string yol) =>
        JsonSerializer.Deserialize<T>(File.ReadAllText(yol), Ayarlar)
        ?? throw new InvalidDataException($"{yol} okunamadı.");
}
