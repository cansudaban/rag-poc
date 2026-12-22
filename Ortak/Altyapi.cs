using System.Net.Http.Json;
using Npgsql;
using Pgvector.Npgsql;

namespace RagPoc.Ortak;

/// <summary>Ollama üzerinden embedding üretir (varsayılan model: bge-m3, 1024 boyut).</summary>
public sealed class Embedder(string model = "bge-m3", string adres = "http://localhost:11434") : IDisposable
{
    private readonly HttpClient _http = new() { BaseAddress = new Uri(adres), Timeout = TimeSpan.FromMinutes(5) };

    public string Model { get; } = model;

    /// <summary>Metinleri küçük gruplar halinde embed eder; sıra korunur.</summary>
    public async Task<float[][]> EmbedAsync(IReadOnlyList<string> metinler, int grupBoyutu = 16, Action<int>? ilerleme = null)
    {
        var sonuc = new List<float[]>(metinler.Count);
        foreach (var grup in metinler.Chunk(grupBoyutu))
        {
            var yanit = await _http.PostAsJsonAsync("/api/embed", new { model = Model, input = grup });
            yanit.EnsureSuccessStatusCode();
            sonuc.AddRange((await yanit.Content.ReadFromJsonAsync<EmbedYaniti>())!.Embeddings);
            ilerleme?.Invoke(sonuc.Count);
        }
        return sonuc.ToArray();
    }

    public async Task<float[]> EmbedAsync(string metin) => (await EmbedAsync([metin]))[0];

    public void Dispose() => _http.Dispose();

    private record EmbedYaniti(float[][] Embeddings);
}

public static class Veritabani
{
    // Yalnızca lokal Docker'daki geliştirme veritabanı (docker-compose.yml).
    public const string BaglantiCumlesi = "Host=localhost;Port=5433;Username=ragpoc;Password=ragpoc_local_dev;Database=ragpoc";

    /// <summary>vector extension'ını açar ve Pgvector tipini tanıyan bir data source döner.</summary>
    public static async Task<NpgsqlDataSource> AcAsync()
    {
        await using (var conn = new NpgsqlConnection(BaglantiCumlesi))
        {
            await conn.OpenAsync();
            await new NpgsqlCommand("CREATE EXTENSION IF NOT EXISTS vector;", conn).ExecuteNonQueryAsync();
        }

        var dsb = new NpgsqlDataSourceBuilder(BaglantiCumlesi);
        dsb.UseVector();
        return dsb.Build();
    }
}
