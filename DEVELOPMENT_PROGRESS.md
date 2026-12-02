# LifeTracker geliştirme durumu

## Uygulanan modüller

| Modül | Durum |
| --- | --- |
| Proje ve veritabanı | Tek .NET 10 Web API projesi, EF Core/Npgsql, ilk migration ve model snapshot, health uçları, OpenAPI/Swagger, problem details |
| Hesap ve oturumlar | Kayıt, giriş, JWT, cihaz oturumları, refresh rotation ve reuse detection (kaybolan yanıt için 20 saniyelik tekrar penceresi), logout, profil, parola değiştirme ve hesap silme. E-posta adresi başına istek sınırı ve başarısız giriş kilidi (PostgreSQL `AccountThrottles` tablosunda, e-postanın SHA-256 özetiyle, atomik UPSERT; yeniden başlatmada korunur ve instance'lar arasında paylaşılır), IPv6 /64 gruplu IP sınırı, kullanıcı başına genel sınır, güvenlik başlıkları |
| Hesap e-postaları | Hash'li tek kullanımlık token. Token ile aynı transaction'da yazılan dayanıklı `EmailOutbox` tablosu; arka plan dağıtıcısı satırları `FOR UPDATE SKIP LOCKED` ve kira ile alır, üstel geri çekilmeyle 5 kez dener, token süresi dolanı düşürür ve gönderilen satırın bağlantısını hemen siler. STARTTLS üzerinden SMTP (istekler SMTP'yi beklemez). HTTPS fragment bağlantıları için `.well-known` Universal Links / App Links dosyaları. Gerçek SMTP teslimatı henüz test edilmedi. |
| Kategori, proje ve görev | CRUD, sayfalama, filtreler, arama, kategori ve görev döngü kontrolü, arşivleme, proje süre ve ilerleme özeti |
| Zaman takibi | Kalıcı timer segmentleri, sürüm kontrolü, transaction içinde durdurma ve tekrar güvenliği, manuel süre kayıtları ve etiketler |
| Planlayıcı | Tek seferlik bloklar, tekrarlayan seriler (RRULE alt kümesi: günlük/haftalık/aylık/yıllık, aralık, haftanın günleri, until, count) ve tarih bazlı occurrence değişiklikleri. REST ve sync, doğrulama, seri silmede occurrence tombstone'ları, `PlannerSync` migration'ı. Gün şablonları (`DayTemplate`): ad ve jsonb blok listesi, REST ve sync, doğrulama, hesap başına 50 şablon sınırı, `DayTemplates` migration'ı |
| Senkronizasyon | Kategori, proje, görev, süre kaydı ve planlayıcı kayıtları push/pull. Timer değişiklikleri pull ile okunur. Cihaz kimliği, conflict, tombstone ve commit sıralı cursor. Payload'lar REST ile aynı DTO kurallarıyla doğrulanır; beklenmeyen hata yalnızca ilgili mutation'ı geri alır. Hesap başına kayıt kotaları, 30 günlük mutation makbuzu saklama süresi, `SecurityHardening` migration'ı. 30 günden eski değişikliklerde varlık başına yalnızca son değişikliği (ve tüm tombstone'ları) tutan değişiklik günlüğü sıkıştırması; pull 0 ile kullanıcının son cursor'ı arasındaki her cursor'ı kabul eder. |
| Bakım | Tek `MaintenanceService` (eski `ReceiptCleanup` yerine): makbuzlar, ölü oturumlar ve refresh token'ları, kullanılmış/süresi dolmuş hesap token'ları, süresi dolmuş throttle satırları, eski outbox satırları ve sync sıkıştırması; batch'li silme, ayarlanabilir aralık, `MaintenanceAndOutbox` migration'ı. |
| Çalıştırma | Dockerfile, geliştirme Compose tanımı, ortam değişkeni örneği ve ayrı migration komutu |

## Teknik kararlar

- Kullanıcıya ait ilişkilerde bileşik PostgreSQL foreign key'leri var. Kayıt sorguları ayrıca kullanıcı sahibine göre filtreleniyor.
- Kullanıcıya ait yazma transaction'ları PostgreSQL advisory lock ile sıralanıyor. Cursor bir PostgreSQL identity ile ayrılıyor ve her kullanıcı için commit sırasını koruyor.
- Çakışan süre kayıtlarına izin veriliyor. Raporların kayıt bazlı toplamları çakışan süreleri de içeriyor.
- Görevler aynı proje içinde yeniden sıralanabiliyor ve taşınabiliyor. Proje değişikliği tarihsel kayıt bağlantılarını korumak için engelleniyor.
- Senkronizasyon bootstrap sırasında tutulan değişiklik günlüğünü sıfırdan oynatıyor. Başarılı mutation makbuzları 30 gün sonra arka planda siliniyor. Değişiklik günlüğü (`SyncChanges`) sıkıştırılıyor: 30 günden eski bir değişiklik, aynı varlığın daha yeni bir değişikliği varsa siliniyor; tombstone'lar ve her varlığın son değişikliği kalıyor. Her cursor'dan sonra değişen her varlığın son değişikliği hâlâ o cursor'dan sonra olduğundan herhangi bir cursor'dan çekme aynı duruma ulaşıyor. İstemcinin cursor satırı silinmiş olabileceği için pull artık cursor'ın günlükte bulunmasını değil kullanıcının son cursor'ını aşmamasını istiyor; mobil istemci `invalid_cursor` aldığında bootstrap yaptığından ve eski sürümleri yok saydığından uyumlu. Tombstone'lar hiç silinmediği için silinmiş kayıt sayısıyla günlük yine büyüyebilir.
- Hesap sınırı sayaçları ve e-posta outbox'ı PostgreSQL'de. Throttle güncellemeleri parametreli tek UPSERT; outbox satırları atomik bir claim UPDATE'i (`FOR UPDATE SKIP LOCKED` alt sorgusu) ve 2 dakikalık kira ile alınıyor. Teslimat en az bir kez: SMTP kabulü ile durum güncellemesi arasında çöken instance e-postayı kira bitince yeniden gönderir.
- Bakım silmeleri yalnızca hiçbir isteğin artık kullanamayacağı satırları hedefliyor: iptal edilmiş/süresi dolmuş oturumun token'ıyla refresh zaten 401, silinmiş hesap token'ı kullanılmış/süresi dolmuş token ile aynı hatayı veriyor.
- Çevrimdışı kronometre oturumu sunucuya timer geçişi olarak gönderilemiyor. Mobil istemci çevrimdışı ölçümü saklayıp manuel süre kaydı olarak senkronize edebilir.

## Kalan geliştirme sırası

1. Planner için sunucu tarafında occurrence açılımı (`.ics` veya genişletilmiş liste) ve planner bağlantısının timer/süre kayıtlarına eklenmesi. Kurallar şu an istemcide açılıyor.
2. Zaman bütçeleri, çok alanlı custom tracker ve immutable schema revision. Tip doğrulama ve tarih SQL indekslerini ekle.
3. Hedefler ve streak; ardından segment bazlı analytics, özel grafikler ve güvenli formüller.
4. Dashboard ve tracker şablonları; yeni kayıt türlerini aynı sürüm ve değişiklik günlüğüne bağla.
5. Sync için tombstone saklama süresi (istemci cursor'larının yaşına göre), offline timer uzlaştırması ve eşzamanlı commit testleri.
6. Expo bildirimleri ve receipt işleme (e-posta outbox'ındaki lease/retry deseni yeniden kullanılabilir).
7. Abonelik entitlement ve RevenueCat hazırlığı; JSON/CSV dışa aktarma, CSV formül enjeksiyonu koruması ve büyük export işleri.
8. Kalan güvenlik, ölçek ve entegrasyon çalışmaları. Özellikle IP tabanlı ASP.NET rate limit'lerinin (hâlâ bellek içinde ve instance başına) dağıtık hale getirilmesi, canlı uzun oturumlarda biriken kullanılmış refresh token'ların budanması, tombstone saklama süresi, gerçek SMTP testi ve üretim dağıtım doğrulaması.

## Doğrulama

- 2026-12-02 kalıcı throttle, e-posta outbox'ı, bakım servisi ve sync sıkıştırmasından sonra `dotnet test`: 18 unit ve 17 PostgreSQL Testcontainers entegrasyon testi geçti. Yeni entegrasyon testleri: iki throttle örneğinin (instance) aynı kilidi görmesi, eşzamanlı isteklerde tam sınır kadar kabul ve satırlarda yalnızca özet bulunması; outbox'ta başarısız teslimatın geri çekilmeyle yeniden denenmesi, gönderilen satırın bağlantısının silinmesi, süresi dolmuş satırın gönderilmeden düşürülmesi ve eşzamanlı dağıtıcılarda her e-postanın tam bir kez gönderilmesi; bakımın ölü oturum/refresh token, hesap token'ı, throttle ve outbox satırlarını silip canlı oturumu koruması; sıkıştırmadan sonra 0'dan ve silinmiş ara cursor'lardan çekmenin aynı duruma ulaşması, silmenin hâlâ tombstone olarak gelmesi ve son cursor'ı aşan cursor'ın `invalid_cursor` alması. Bellek içi throttle unit testleri bu entegrasyon testine taşındı; yerlerine throttle anahtar özeti ve outbox geri çekilme testleri geldi. `MaintenanceAndOutbox` migration'ı test veritabanında uygulandı; `has-pending-model-changes` değişiklik bulmadı.

- 2026-12-02 güvenlik düzeltmelerinden sonra `dotnet test`: 18 unit ve 13 PostgreSQL Testcontainers entegrasyon testi geçti. Yeni testler: sync payload doğrulaması (uzun ad, null ad 500 yerine `validation_error`, negatif tahmin, null activity; aynı batch'teki geçerli mutation uygulanıyor) ve REST doğrulaması, refresh tekrar penceresi ve pencere dışı reuse iptali, IP değiştirerek denenen girişlerde hesap kilidi ve e-posta başına istek sınırı, kuyruktan gönderilen e-posta bağlantıları, kota, güvenlik başlıkları, `.well-known` dosyaları ve makbuz temizliği. `SecurityHardening` migration'ı test veritabanında uygulandı; `has-pending-model-changes` değişiklik bulmadı.

- 2026-12-02 gün şablonu eklemesinden sonra `dotnet test`: 7 unit ve 7 PostgreSQL Testcontainers entegrasyon testi geçti (yeni test: şablon sync, doğrulama, sürüm çakışması, tombstone, sahiplik). Test fixture'ında JWT süresi artık test saatine göre doğrulanıyor; önceden saati ileri alan bir testten sonra yapılan login'ler 401 alıyordu.

- 2026-12-01 planlayıcı eklemesinden sonra `dotnet test`: 7 unit ve 6 PostgreSQL Testcontainers entegrasyon testi geçti (yeni test: seri/occurrence sync, doğrulama, kimlik geri getirme, seri silmede cascade, sahiplik). `PlannerSync` migration'ı geliştirme veritabanına uygulandı; mobil uygulamanın canlı testleri bu backend'e karşı geçti.
- Release test çalıştırmasında 7 unit ve 5 PostgreSQL Testcontainers entegrasyon testi geçti.
- EF Core modelinde migration dışında kalan değişiklik bulunmadı.
- İzole Docker Compose ortamında ilk migration uygulandı. İkinci çalıştırma yeni migration uygulamadan tamamlandı. Her iki health ucu sağlıklı döndü, OpenAPI 33 yol yayımladı ve API UID 1654 ile çalıştı.
- Gerçek SMTP teslimatı ve production TLS dağıtımı doğrulanmadı.
