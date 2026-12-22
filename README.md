# RAG PoC: İlan–CV Eşleştirme

OKR: RAG, Embedding ve Vector Database teknolojilerini öğrenmek ve çalışan bir RAG PoC'u geliştirmek.

## Hedef akış

```
İlan → embedding → pgvector'da en yakın N CV (+ metadata filtresi)
     → İlan + aday CV'ler LLM'e → uyum skoru + gerekçe
```

## Altyapı

```powershell
docker compose up -d
docker exec ragpoc-ollama ollama pull bge-m3
```

- Ollama: http://localhost:11434 (embedding modeli `bge-m3`, 1024 boyut, çok dilli)
- PostgreSQL + pgvector: `localhost:5433`, kullanıcı/db `ragpoc` (yalnızca lokal geliştirme)

## Adımlar

| Klasör | Ne yapıyor | Çalıştırma |
|---|---|---|
| `01-embedding-deneyi` | 12 cümleyi embed edip benzerlik matrisine bakar | `dotnet run` |
| `02-pgvector` | pgvector tablosu, HNSW index, filtreli arama, EXPLAIN | `dotnet run` / `dotnet run -- "serbest metin"` |
| `03-veri-yukleme` | `data/` altındaki 20 ilan + 200 CV'yi doğrular, embed eder, yükler | `dotnet run` |
| `04-olcum` | recall@k, R-precision, MRR, zor vaka kırılımı; sonucu `sonuclar/<etiket>.json`'a yazar | `dotnet run -- <etiket> [kaynaklar]` (ör. `ham+ozet`) |
| `05-normalizasyon` | CV ve ilanları lokal LLM (qwen2.5:7b) ile standart terimlere çevirir, `embedding_ozet` kolonuna yazar | `dotnet run -- ozetle` sonra `dotnet run -- yukle` |
| `06-hybrid` | BM25 için `cv_terim` tablosunu kurar, bir ilan için kaynak bazında sıraları gösterir | `dotnet run` / `dotnet run -- I18` |
| `07-rag` | Uçtan uca RAG: ilk 10 adayı LLM ilanla karşılaştırır, kanıtlı karar verir | `dotnet run -- ilan I13` / `hepsi` / `rapor` |
| `08-demo` | Web ekranı: ilan seç, adayları LLM kararı ve kanıtıyla gör (http://localhost:5080) | `dotnet run` |
| `Ortak` | Embedding ve LLM istemcisi, veri modelleri, DB bağlantısı, RRF ile birleşik arama | |

Sırada: LLM adımını güçlendirmek (daha güçlü model, daha net karar tanımı).

## Veri seti

- `data/ilanlar.json`: 10 meslek × 2 ilan; şehir ve minimum deneyim şartlı.
- `data/cv-parca-*.json`: 160 hedef meslek CV'si (10 × 16) + 40 dikkat dağıtıcı.
- Her CV'de `zor_vaka` etiketi: `es-anlam`, `ingilizce`, `anahtar-kelime-tuzagi`, `kisa`, `gurultulu`, `kariyer-degisikligi`, `yakin-rol`.
- "Doğru cevap" = ilanla aynı `rol`. `rol` yalnızca ölçümde kullanılır, aramada kullanılmaz.

## Skor tablosu

| Deney | F-rec@5 | F-rec@10 | F-MRR | S-rec@10 | S-R-prec | Not |
|---|---|---|---|---|---|---|
| baseline | %83 | %95 | 0.93 | %84 | %69 | bge-m3, CV metni olduğu gibi |
| cv-ozet | %84 | %92 | 0.93 | %87 | **%76** | CV özeti + ham ilan |
| cv-ve-ilan-ozet | %80 | %93 | 0.89 | %85 | %71 | CV özeti + ilan özeti (ilan özetine başlık da girdi) |
| ham+ozet | %85 | %93 | 0.94 | %87 | **%76** | RRF, iki vektör |
| tsrank | %73 | %79 | 0.93 | %73 | %58 | yalnız kelime, Postgres `ts_rank_cd` |
| bm25 | %75 | %85 | 0.95 | %75 | %60 | yalnız kelime |
| ham+bm25 | %83 | %88 | 0.98 | %84 | %68 | klasik hybrid |
| ozet+bm25 | %83 | %88 | 1.00 | %86 | %72 | |
| ham+ozet+bm25 | %83 | %88 | 0.98 | %88 | %74 | |

F = filtreli (şehir + deneyim), S = filtresiz. recall@k = ilk k'daki doğru aday / min(doğru aday sayısı, k).

Baseline zor vaka kırılımı (doğru adayın ilk 16'ya girme oranı): eş-anlam %15, gürültülü %50,
kariyer değişikliği %70, kısa %70, normal %77, yakın rol %83, İngilizce %90.

> Not: Gerçek CV kullanılmaz (KVKK). Veri sentetiktir.

cv-ozet'te değişim: eş-anlam %15 → %55, gürültülü %50 → %60, kariyer değişikliği %70 → %80, normal %77 → %80;
geriye giden: İngilizce %90 → %82, kısa %70 → %65. Filtreli skorlardaki 1-3 puanlık farklar 20 ilan için gürültü düzeyinde.

> Sınırlar: Veri sentetik, prompt ayarlanırken veri setinden birkaç CV'ye bakıldı (ayrı test seti yok).

Hybrid sonucu: BM25 eklemek bu veri setinde genel skoru artırmadı (İngilizce CV'lerde yalnız BM25 %38). Ölçüm yalnızca rol eşleşmesine baktığı için, belirli bir beceriyi arayan sorgularda (ör. Kafka) BM25'in katkısı ölçülmedi. `ozet` ile `ham+ozet` genel skorda berabere; `ham+ozet` İngilizcede (%88'e %83), `ozet` eş-anlamda (%55'e %38) daha iyi.

## LLM değerlendirmesi (qwen2.5:7b, filtreli ilk 10, 200 çift)

| Gösterilen adaylar | Aday | Precision | Korunan doğru aday |
|---|---|---|---|
| Yalnız retrieval | 200 | %36 | 71/71 |
| LLM: uygun + kısmen | 149 | %48 | 71/71 |
| LLM: yalnız uygun | 54 | **%93** | 50/71 (%70) |

- 21 tuzak CV'nin hiçbiri "uygun" almadı; 5'i elendi, 16'sı "kısmen" kaldı.
- Alıntıların 105/217'si CV'de birebir bulundu. Kalan 112'nin 72'sinde tüm kelimeler CV'de var (kırpılmış/birleştirilmiş), 11'inde kelimelerin %70'inden azı var.
- Bazı kararlar kendi gerekçesiyle çelişiyor (ör. I13 × CV109).
