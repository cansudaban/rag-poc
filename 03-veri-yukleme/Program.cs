// Deney 3: Sentetik veri setini doğrula, embed et, pgvector'a yükle ve ilk "göz kararı" başarıya bak.

using System.Diagnostics;
using System.Text;
using Npgsql;
using Pgvector;
using RagPoc.Ortak;

Console.OutputEncoding = Encoding.UTF8;

var ilanlar = VeriSeti.Ilanlar();
var cvler = VeriSeti.Cvler();

// ---------- 1) Doğrulama ----------
Console.WriteLine($"İlan: {ilanlar.Count}, CV: {cvler.Count}");
var tekrarlar = cvler.GroupBy(c => c.Kod).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
var bosMetin = cvler.Where(c => string.IsNullOrWhiteSpace(c.Metin)).Select(c => c.Kod).ToList();
if (tekrarlar.Count > 0 || bosMetin.Count > 0)
{
    Console.WriteLine($"HATA: tekrar eden kod: [{string.Join(", ", tekrarlar)}], boş metin: [{string.Join(", ", bosMetin)}]");
    return 1;
}

var ilanRolleri = ilanlar.Select(i => i.Rol).ToHashSet();
Console.WriteLine("\nRol dağılımı (* = ilanı olan rol):");
foreach (var g in cvler.GroupBy(c => c.Rol).OrderByDescending(g => g.Count()).ThenBy(g => g.Key))
    if (ilanRolleri.Contains(g.Key)) Console.WriteLine($"  * {g.Key,-18} {g.Count(),3}");
var digerleri = cvler.Where(c => !ilanRolleri.Contains(c.Rol)).ToList();
Console.WriteLine($"    diğer meslekler    {digerleri.Count,3}  ({digerleri.Select(c => c.Rol).Distinct().Count()} farklı)");

Console.WriteLine("\nZor vaka dağılımı:");
foreach (var g in cvler.GroupBy(c => c.ZorVaka ?? "(normal)").OrderByDescending(g => g.Count()))
    Console.WriteLine($"    {g.Key,-22} {g.Count(),3}");

var kelimeler = cvler.Select(c => c.Metin.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length).ToList();
Console.WriteLine($"\nCV uzunluğu (kelime): min {kelimeler.Min()}, ort {kelimeler.Average():F0}, max {kelimeler.Max()}");

// ---------- 2) Şema ----------
await using var db = await Veritabani.AcAsync();
await using (var cmd = db.CreateCommand("""
    DROP TABLE IF EXISTS cv;
    DROP TABLE IF EXISTS ilan;

    CREATE TABLE ilan (
        id               bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
        kod              text         NOT NULL UNIQUE,
        rol              text         NOT NULL,
        yakin_roller     text[]       NOT NULL,
        sehir            text         NULL,
        min_deneyim      int          NOT NULL,
        baslik           text         NOT NULL,
        metin            text         NOT NULL,
        embedding        vector(1024) NOT NULL,
        creation_date    timestamptz  NOT NULL DEFAULT now(),
        last_modify_date timestamptz  NOT NULL DEFAULT now()
    );

    CREATE TABLE cv (
        id               bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
        kod              text         NOT NULL UNIQUE,
        rol              text         NOT NULL,   -- yalnızca değerlendirme için; aramada KULLANILMAZ
        zor_vaka         text         NULL,
        sehir            text         NOT NULL,
        deneyim_yili     int          NOT NULL,
        metin            text         NOT NULL,
        embedding        vector(1024) NOT NULL,
        creation_date    timestamptz  NOT NULL DEFAULT now(),
        last_modify_date timestamptz  NOT NULL DEFAULT now()
    );

    CREATE INDEX ix_cv_embedding_hnsw ON cv USING hnsw (embedding vector_cosine_ops) WITH (m = 16, ef_construction = 64);
    CREATE INDEX ix_cv_sehir_deneyim ON cv (sehir, deneyim_yili);
    """))
    await cmd.ExecuteNonQueryAsync();

// ---------- 3) Embed + yükle ----------
using var embedder = new Embedder();
var sure = Stopwatch.StartNew();
var cvVektorleri = await embedder.EmbedAsync(cvler.Select(c => c.Metin).ToList(),
    ilerleme: n => Console.Write($"\rCV embed ediliyor: {n}/{cvler.Count}"));
Console.WriteLine($"  ({sure.Elapsed.TotalSeconds:F1} sn, CV başına {sure.Elapsed.TotalMilliseconds / cvler.Count:F0} ms)");
var ilanVektorleri = await embedder.EmbedAsync(ilanlar.Select(i => i.Metin).ToList());

await using (var batch = db.CreateBatch())
{
    for (var i = 0; i < cvler.Count; i++)
    {
        var c = cvler[i];
        batch.BatchCommands.Add(Komut(
            "INSERT INTO cv (kod, rol, zor_vaka, sehir, deneyim_yili, metin, embedding) VALUES ($1,$2,$3,$4,$5,$6,$7)",
            c.Kod, c.Rol, c.ZorVaka, c.Sehir, c.DeneyimYili, c.Metin, new Vector(cvVektorleri[i])));
    }
    for (var i = 0; i < ilanlar.Count; i++)
    {
        var x = ilanlar[i];
        batch.BatchCommands.Add(Komut(
            "INSERT INTO ilan (kod, rol, yakin_roller, sehir, min_deneyim, baslik, metin, embedding) VALUES ($1,$2,$3,$4,$5,$6,$7,$8)",
            x.Kod, x.Rol, x.YakinRoller, x.Sehir, x.MinDeneyim, x.Baslik, x.Metin, new Vector(ilanVektorleri[i])));
    }
    await batch.ExecuteNonQueryAsync();
}
Console.WriteLine($"Yüklendi: {cvler.Count} CV, {ilanlar.Count} ilan.\n");

// ---------- 4) Göz kararı: her ilan için filtreli ilk 5 aday ----------
// ✓ = aynı rol, ~ = yakın rol, ✗ = alakasız. Asıl ölçümü (recall@k) bir sonraki adımda yapacağız.
Console.WriteLine("Her ilan için ilk 5 aday (şehir + deneyim filtresiyle):");
int dogru = 0, yakin = 0, toplam = 0;
var hataliZorVakalar = new List<string>();

foreach (var ilan in ilanlar)
{
    await using var cmd = db.CreateCommand("""
        SELECT c.kod, c.rol, c.zor_vaka, 1 - (c.embedding <=> i.embedding) AS benzerlik
        FROM ilan i
        JOIN cv c ON ($2::text IS NULL OR c.sehir = $2) AND c.deneyim_yili >= $3
        WHERE i.kod = $1
        ORDER BY c.embedding <=> i.embedding
        LIMIT 5
        """);
    cmd.Parameters.Add(new() { Value = ilan.Kod });
    cmd.Parameters.Add(new() { Value = (object?)ilan.Sehir ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
    cmd.Parameters.Add(new() { Value = ilan.MinDeneyim });

    var satir = new StringBuilder($"  {ilan.Kod} {ilan.Baslik,-42}");
    await using var r = await cmd.ExecuteReaderAsync();
    while (await r.ReadAsync())
    {
        var rol = r.GetString(1);
        var isaret = rol == ilan.Rol ? "✓" : ilan.YakinRoller.Contains(rol) ? "~" : "✗";
        if (isaret == "✓") dogru++;
        if (isaret == "~") yakin++;
        if (isaret == "✗") hataliZorVakalar.Add($"{r.GetString(0)} ({rol}, {(r.IsDBNull(2) ? "normal" : r.GetString(2))})");
        toplam++;
        satir.Append($" {isaret}{r.GetString(0)}");
    }
    Console.WriteLine(satir);
}

Console.WriteLine($"\nİlk 5'teki adayların: %{100.0 * dogru / toplam:F0} doğru rol, %{100.0 * yakin / toplam:F0} yakın rol, %{100.0 * (toplam - dogru - yakin) / toplam:F0} alakasız");
if (hataliZorVakalar.Count > 0)
    Console.WriteLine($"Alakasız gelenler: {string.Join(", ", hataliZorVakalar)}");
return 0;

static NpgsqlBatchCommand Komut(string sql, params object?[] degerler)
{
    var cmd = new NpgsqlBatchCommand(sql);
    foreach (var d in degerler) cmd.Parameters.Add(new() { Value = d ?? DBNull.Value });
    return cmd;
}
