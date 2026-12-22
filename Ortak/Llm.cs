using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RagPoc.Ortak;

/// <summary>Ollama üzerinden lokal bir LLM ile sohbet eder. Veri makineden çıkmaz.</summary>
public sealed class Llm(string model = "qwen2.5:7b", string adres = "http://localhost:11434") : IDisposable
{
    private readonly HttpClient _http = new() { BaseAddress = new Uri(adres), Timeout = TimeSpan.FromMinutes(5) };

    private static readonly JsonSerializerOptions NullAtla = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string Model { get; } = model;

    /// <summary>Temperature 0 ile, yani mümkün olduğunca tekrarlanabilir bir cevap üretir.</summary>
    public async Task<string> SorAsync(string sistem, string kullanici, int maksToken, object? jsonSema = null)
    {
        var yanit = await _http.PostAsJsonAsync("/api/chat", new
        {
            model = Model,
            stream = false,
            format = jsonSema,   // verilirse model yalnızca bu şemaya uyan JSON üretebilir
            keep_alive = "30m",
            messages = new[]
            {
                new { role = "system", content = sistem },
                new { role = "user", content = kullanici },
            },
            options = new { temperature = 0, num_predict = maksToken, num_ctx = 2048 },
        }, NullAtla);
        yanit.EnsureSuccessStatusCode();
        return (await yanit.Content.ReadFromJsonAsync<SohbetYaniti>())!.Message.Content.Trim();
    }

    public void Dispose() => _http.Dispose();

    private record SohbetYaniti(Mesaj Message);
    private record Mesaj(string Content);
}
