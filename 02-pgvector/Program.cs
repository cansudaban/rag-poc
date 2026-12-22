// Deney 2: Vektörleri pgvector'a yazıp benzerlik aramasını SQL'e yaptırmak.
//
// Çalıştırma:
//   dotnet run                         → tabloyu kurar, veriyi yükler, örnek aramaları yapar
//   dotnet run -- "serbest metin"      → sadece verilen metne en yakın CV'leri arar

using System.Net.Http.Json;
using System.Text;
using Npgsql;
using Pgvector;
using Pgvector.Npgsql;

Console.OutputEncoding = Encoding.UTF8;

const string BaglantiCumlesi = "Host=localhost;Port=5433;Username=ragpoc;Password=ragpoc_local_dev;Database=ragpoc";

// Deney 1'deki CV'ler, bu sefer metadata (şehir, deneyim yılı) ile birlikte.
var cvler = new (string Kod, string Metin, string Sehir, int DeneyimYili)[]
{
    ("C1", "7 yıldır C# ve ASP.NET Core ile dağıtık sistemler geliştiriyorum, Kafka ve Docker deneyimim var.", "İstanbul", 7),
    ("C2", "Senior backend engineer, built scalable REST APIs with .NET and Azure.",                          "Ankara",   8),
    ("C3", "Java Spring Boot ile bankacılık uygulamaları geliştirdim.",                                       "İstanbul", 5),
    ("C4", "Hazır giyim mağazasında 3 yıl satış ve kasa sorumlusu olarak çalıştım.",                          "İzmir",    3),
    ("C5", "Logo ve Mikro programlarında cari hesap, fatura ve beyanname işlemleri yaptım.",                  "İstanbul", 4),
    ("C6", "Vue.js ve JavaScript ile web arayüzleri geliştiriyorum.",                                          "İstanbul", 2),
    ("C7", "Restoran mutfağında aşçı yardımcısı olarak çalıştım.",                                            "Ankara",   1),
    ("C8", ".NET bilgim yok ama satış ekiplerini yönettim.",                                                  "İstanbul", 10),
};

var ilanlar = new (string Kod, string Metin)[]
{
    ("İ1 .NET",     "Mikroservis mimarisinde .NET Core ile backend geliştirecek kıdemli yazılım mühendisi arıyoruz."),
    ("İ2 Satış",    "Mağazalarımızda müşteri deneyimini yönetecek satış danışmanı aranıyor."),
    ("İ3 Muhasebe", "Ön muhasebe, fatura takibi ve e-defter süreçlerini yürütecek muhasebe uzmanı."),
    ("İ4 Frontend", "React ve TypeScript ile kullanıcı arayüzleri geliştirecek frontend developer."),
};

using var http = new HttpClient { BaseAddress = new Uri("http://localhost:11434") };

async Task<float[][]> EmbedAsync(IEnumerable<string> metinler)
{
    var yanit = await http.PostAsJsonAsync("/api/embed", new { model = "bge-m3", input = metinler.ToArray() });
    yanit.EnsureSuccessStatusCode();
    return (await yanit.Content.ReadFromJsonAsync<EmbedYaniti>())!.Embeddings;
}

// 1) Extension'ı, Npgsql'e "vector" tipini tanıtmadan önce açmamız lazım.
await using (var duzBaglanti = new NpgsqlConnection(BaglantiCumlesi))
{
    await duzBaglanti.OpenAsync();
    await new NpgsqlCommand("CREATE EXTENSION IF NOT EXISTS vector;", duzBaglanti).ExecuteNonQueryAsync();
}

// 2) UseVector(): C# tarafındaki Pgvector.Vector tipini Postgres'in vector tipine eşler.
var dsb = new NpgsqlDataSourceBuilder(BaglantiCumlesi);
dsb.UseVector();
await using var db = dsb.Build();

// Serbest metin modu: tablo zaten dolu varsayılır.
if (args.Length > 0)
{
    var sorgu = string.Join(' ', args);
    var v = (await EmbedAsync([sorgu]))[0];
    await AraVeYazdirAsync($"Serbest arama: {sorgu}", v, filtre: null);
    return;
}

// 3) Şema. Demo olduğu için her çalıştırmada sıfırdan kuruyoruz.
await ExecAsync("""
    DROP TABLE IF EXISTS cv;

    CREATE TABLE cv (
        id               bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
        kod              text         NOT NULL,
        metin            text         NOT NULL,
        sehir            text         NOT NULL,
        deneyim_yili     int          NOT NULL,
        embedding        vector(1024) NOT NULL,          -- bge-m3 çıktı boyutu
        creation_date    timestamptz  NOT NULL DEFAULT now(),
        last_modify_date timestamptz  NOT NULL DEFAULT now()
    );

    -- HNSW: "yaklaşık en yakın komşu" index'i. vector_cosine_ops → cosine mesafesi (<=>) için.
    -- m: her düğümün komşu sayısı, ef_construction: kurulumda taranan aday sayısı (kalite/hız dengesi).
    CREATE INDEX ix_cv_embedding_hnsw ON cv USING hnsw (embedding vector_cosine_ops)
        WITH (m = 16, ef_construction = 64);

    -- Metadata filtresi için klasik index.
    CREATE INDEX ix_cv_sehir ON cv (sehir);
    """);
Console.WriteLine("Tablo ve index'ler oluşturuldu.");

// 4) CV'leri embed edip yaz.
var cvVektorleri = await EmbedAsync(cvler.Select(c => c.Metin));
await using (var batch = db.CreateBatch())
{
    for (var i = 0; i < cvler.Length; i++)
    {
        var cmd = new NpgsqlBatchCommand(
            "INSERT INTO cv (kod, metin, sehir, deneyim_yili, embedding) VALUES ($1, $2, $3, $4, $5)");
        cmd.Parameters.Add(new() { Value = cvler[i].Kod });
        cmd.Parameters.Add(new() { Value = cvler[i].Metin });
        cmd.Parameters.Add(new() { Value = cvler[i].Sehir });
        cmd.Parameters.Add(new() { Value = cvler[i].DeneyimYili });
        cmd.Parameters.Add(new() { Value = new Vector(cvVektorleri[i]) });
        batch.BatchCommands.Add(cmd);
    }
    await batch.ExecuteNonQueryAsync();
}
Console.WriteLine($"{cvler.Length} CV yüklendi.\n");

// 5) Her ilan için top-3: artık sıralamayı Postgres yapıyor.
var ilanVektorleri = await EmbedAsync(ilanlar.Select(i => i.Metin));
for (var i = 0; i < ilanlar.Length; i++)
    await AraVeYazdirAsync($"{ilanlar[i].Kod}: {ilanlar[i].Metin}", ilanVektorleri[i], filtre: null);

// 6) Aynı .NET ilanı, ama sert kriterlerle: İstanbul + en az 5 yıl.
//    Vektör "yumuşak" benzerliği, WHERE "sert" kuralları halleder.
await AraVeYazdirAsync("İ1 .NET + FİLTRE (sehir = 'İstanbul' AND deneyim_yili >= 5)",
    ilanVektorleri[0], filtre: ("İstanbul", 5));

// 7) Postgres bu sorguyu nasıl çalıştırıyor?
//    8 satırda planner haklı olarak tüm tabloyu tarar (seq scan); index'i görmek için onu kapatıyoruz.
await using (var conn = await db.OpenConnectionAsync())
{
    await new NpgsqlCommand("SET enable_seqscan = off;", conn).ExecuteNonQueryAsync();
    var explain = new NpgsqlCommand(
        "EXPLAIN SELECT kod FROM cv ORDER BY embedding <=> $1 LIMIT 3", conn);
    explain.Parameters.Add(new() { Value = new Vector(ilanVektorleri[0]) });
    Console.WriteLine("Sorgu planı (EXPLAIN):");
    await using var r = await explain.ExecuteReaderAsync();
    while (await r.ReadAsync())
    {
        // Plan satırında sorgu vektörünün 1024 sayısı da yazıyor; okunabilsin diye kısaltıyoruz.
        var satir = r.GetString(0);
        Console.WriteLine($"   {(satir.Length > 100 ? satir[..100] + "...]'::vector)" : satir)}");
    }
}

async Task AraVeYazdirAsync(string baslik, float[] sorguVektoru, (string Sehir, int MinDeneyim)? filtre)
{
    // <=> cosine MESAFESİ döner (0 = aynı). Benzerlik = 1 - mesafe, Deney 1'deki sayılarla aynı olmalı.
    var sql = """
        SELECT kod, sehir, deneyim_yili, metin, 1 - (embedding <=> $1) AS benzerlik
        FROM cv
        WHERE ($2::text IS NULL OR sehir = $2)
          AND ($3::int  IS NULL OR deneyim_yili >= $3)
        ORDER BY embedding <=> $1
        LIMIT 3
        """;
    await using var cmd = db.CreateCommand(sql);
    cmd.Parameters.Add(new() { Value = new Vector(sorguVektoru) });
    cmd.Parameters.Add(new() { Value = (object?)filtre?.Sehir ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
    cmd.Parameters.Add(new() { Value = (object?)filtre?.MinDeneyim ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Integer });

    Console.WriteLine(baslik);
    await using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync())
        Console.WriteLine($"   {r.GetDouble(4):F3}  {r.GetString(0)}  [{r.GetString(1)}, {r.GetInt32(2)} yıl]  {r.GetString(3)}");
    Console.WriteLine();
}

async Task ExecAsync(string sql)
{
    await using var cmd = db.CreateCommand(sql);
    await cmd.ExecuteNonQueryAsync();
}

record EmbedYaniti(float[][] Embeddings);
