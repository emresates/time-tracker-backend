# LifeTracker geliştirme durumu

## Uygulanan modüller

| Modül | Durum |
| --- | --- |
| Proje ve veritabanı | Tek .NET 10 Web API projesi, EF Core/Npgsql, ilk migration ve model snapshot, health uçları, OpenAPI/Swagger, problem details |
| Hesap ve oturumlar | Kayıt, giriş, JWT, cihaz oturumları, refresh rotation ve reuse detection, logout, profil, parola değiştirme ve hesap silme |
| Hesap e-postaları | Hash'li tek kullanımlık token ve STARTTLS üzerinden SMTP gönderimi. Gerçek SMTP teslimatı henüz test edilmedi. |
| Kategori, proje ve görev | CRUD, sayfalama, filtreler, arama, kategori ve görev döngü kontrolü, arşivleme, proje süre ve ilerleme özeti |
| Zaman takibi | Kalıcı timer segmentleri, sürüm kontrolü, transaction içinde durdurma ve tekrar güvenliği, manuel süre kayıtları ve etiketler |
| Planlayıcı | Tek seferlik bloklar, tekrarlayan seriler (RRULE alt kümesi: günlük/haftalık/aylık/yıllık, aralık, haftanın günleri, until, count) ve tarih bazlı occurrence değişiklikleri. REST ve sync, doğrulama, seri silmede occurrence tombstone'ları, `PlannerSync` migration'ı. Gün şablonları (`DayTemplate`): ad ve jsonb blok listesi, REST ve sync, doğrulama, hesap başına 50 şablon sınırı, `DayTemplates` migration'ı |
| Senkronizasyon | Kategori, proje, görev, süre kaydı ve planlayıcı kayıtları push/pull. Timer değişiklikleri pull ile okunur. Cihaz kimliği, conflict, tombstone ve commit sıralı cursor. |
| Çalıştırma | Dockerfile, geliştirme Compose tanımı, ortam değişkeni örneği ve ayrı migration komutu |

## Teknik kararlar

- Kullanıcıya ait ilişkilerde bileşik PostgreSQL foreign key'leri var. Kayıt sorguları ayrıca kullanıcı sahibine göre filtreleniyor.
- Kullanıcıya ait yazma transaction'ları PostgreSQL advisory lock ile sıralanıyor. Cursor bir PostgreSQL identity ile ayrılıyor ve her kullanıcı için commit sırasını koruyor.
- Çakışan süre kayıtlarına izin veriliyor. Raporların kayıt bazlı toplamları çakışan süreleri de içeriyor.
- Görevler aynı proje içinde yeniden sıralanabiliyor ve taşınabiliyor. Proje değişikliği tarihsel kayıt bağlantılarını korumak için engelleniyor.
- Senkronizasyon bootstrap sırasında tutulan değişiklik günlüğünü sıfırdan oynatıyor. Günlük ve başarılı mutation makbuzları için henüz saklama süresi veya fiziksel temizleme uygulanmıyor.
- Çevrimdışı kronometre oturumu sunucuya timer geçişi olarak gönderilemiyor. Mobil istemci çevrimdışı ölçümü saklayıp manuel süre kaydı olarak senkronize edebilir.

## Kalan geliştirme sırası

1. Planner için sunucu tarafında occurrence açılımı (`.ics` veya genişletilmiş liste) ve planner bağlantısının timer/süre kayıtlarına eklenmesi. Kurallar şu an istemcide açılıyor.
2. Zaman bütçeleri, çok alanlı custom tracker ve immutable schema revision. Tip doğrulama ve tarih SQL indekslerini ekle.
3. Hedefler ve streak; ardından segment bazlı analytics, özel grafikler ve güvenli formüller.
4. Dashboard ve tracker şablonları; yeni kayıt türlerini aynı sürüm ve değişiklik günlüğüne bağla.
5. Sync için retained snapshot/compaction, cursor yeniden başlatma protokolü, offline timer uzlaştırması ve eşzamanlı commit testleri.
6. Expo bildirimleri, lease alan iş tablosu, retry ve receipt işleme. Hesap e-postalarını dayanıklı ve HTTP zamanlamasından bağımsız teslimat akışına taşı.
7. Abonelik entitlement ve RevenueCat hazırlığı; JSON/CSV dışa aktarma, CSV formül enjeksiyonu koruması ve büyük export işleri.
8. Kalan güvenlik, ölçek ve entegrasyon çalışmaları. Özellikle çok instance rate limit, hesap e-postası zamanlama farkları, oturum/token temizliği, saklama süreleri, gerçek SMTP testi ve üretim dağıtım doğrulaması.

## Doğrulama

- 2026-12-02 gün şablonu eklemesinden sonra `dotnet test`: 7 unit ve 7 PostgreSQL Testcontainers entegrasyon testi geçti (yeni test: şablon sync, doğrulama, sürüm çakışması, tombstone, sahiplik). Test fixture'ında JWT süresi artık test saatine göre doğrulanıyor; önceden saati ileri alan bir testten sonra yapılan login'ler 401 alıyordu.

- 2026-12-01 planlayıcı eklemesinden sonra `dotnet test`: 7 unit ve 6 PostgreSQL Testcontainers entegrasyon testi geçti (yeni test: seri/occurrence sync, doğrulama, kimlik geri getirme, seri silmede cascade, sahiplik). `PlannerSync` migration'ı geliştirme veritabanına uygulandı; mobil uygulamanın canlı testleri bu backend'e karşı geçti.
- Release test çalıştırmasında 7 unit ve 5 PostgreSQL Testcontainers entegrasyon testi geçti.
- EF Core modelinde migration dışında kalan değişiklik bulunmadı.
- İzole Docker Compose ortamında ilk migration uygulandı. İkinci çalıştırma yeni migration uygulamadan tamamlandı. Her iki health ucu sağlıklı döndü, OpenAPI 33 yol yayımladı ve API UID 1654 ile çalıştı.
- Gerçek SMTP teslimatı ve production TLS dağıtımı doğrulanmadı.
