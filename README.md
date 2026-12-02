# LifeTracker API

LifeTracker mobil uygulamasının zaman takibi, proje yönetimi ve cihazlar arası senkronizasyon API'si. Bu sürümde hesaplar, kategoriler, projeler (saatlik ücretle), görevler, kronometre, süre kayıtları, planlayıcı, pomodoro oturumları, hedefler, premium abonelik (RevenueCat) ve analiz raporu çalışır. Uygulanan kapsam ve geliştirme sırası [DEVELOPMENT_PROGRESS.md](DEVELOPMENT_PROGRESS.md) dosyasında yer alır.

## Mimari

`src/LifeTracker.Api`, ASP.NET Core 10 üzerinde çalışan tek üretim projesidir. Controller'lar HTTP sözleşmesini, servisler iş kurallarını, EF Core/Npgsql ise PostgreSQL erişimini yönetir. İstek ve yanıtlar DTO kullanır. İş kuralları deterministiktir. Test projeleri xUnit, ASP.NET Core TestServer ve PostgreSQL Testcontainers kullanır.

İlk migration `Users`, `UserSettings`, `Sessions`, `RefreshTokens`, `AccountTokens`, `Categories`, `Projects`, `Tasks`, `TimeEntries`, `Timers`, `TimerSegments`, `SyncChanges` ve `MutationReceipts` tablolarını oluşturur. `PlannerSync` migration'ı `PlannerItems`, `PlannerSeries` ve `PlannerOccurrences` tablolarını, `DayTemplates` migration'ı `DayTemplates` tablosunu ekler. `SecurityHardening` migration'ı metin kolonlarına istek sınırlarıyla aynı uzunluk sınırlarını koyar (önceden sync ile yazılmış daha uzun değerleri kırpar) ve `MutationReceipts` tablosuna saklama süresi için `CreatedAt` ekler. `PomodoroSessionsAndAnalytics` migration'ı `PomodoroSessions` tablosunu ekler (analiz raporu yeni tablo gerektirmez). `PremiumGoalsAndProjectRates` migration'ı `Users` tablosuna premium alanlarını (`PremiumExpiresAt`, `PremiumProductId`, `PremiumWillRenew`, `PremiumEventAt`), `Projects` tablosuna `HourlyRate` (numeric(12,2)) ve `Currency` (char(3)) kolonlarını ekler, `Goals` ve işlenmiş webhook olayları için `RevenueCatEvents` tablolarını oluşturur; mevcut satırlar boş (null/false) değer alır. `MaintenanceAndOutbox` migration'ı hesap sınırı sayaçları için `AccountThrottles`, dayanıklı hesap e-postaları için `EmailOutbox` tablolarını ekler ve `SyncChanges` tablosuna sıkıştırma için `CreatedAt` ile indeksler ekler (mevcut değişiklikler migration zamanını alır). Kayıt ilişkileri kullanıcı kimliğini içerir. Hesap silme işleminde bu tablolardaki kullanıcı verileri birlikte silinir. `AccountThrottles` ve `EmailOutbox` kullanıcıya bağlı değildir; satırları süreleri dolunca bakım servisi siler. Genel başlangıç verisi eklenmez.

## Yerel geliştirme

.NET 10 SDK ve Docker Compose gerekir. `.env.example` dosyasını `.env` olarak kopyala. `POSTGRES_PASSWORD`, bağlantı dizesindeki `Password` ve `Jwt__SigningKey` değerlerini doldur. İmzalama anahtarı için `openssl rand -hex 32` kullanabilirsin. Örnek dosya `ASPNETCORE_ENVIRONMENT=Production` ile gelir; SMTP olmadan yerel çalışmak ve Swagger'ı açmak için `.env` içinde `Development` yap.

```sh
cp .env.example .env
docker compose up -d --wait db
docker compose build api
docker compose run --rm api --migrate
docker compose up -d api
curl --fail http://localhost:8080/health/ready
```

Swagger UI `http://localhost:8080/swagger` adresinde, OpenAPI JSON ise `/swagger/v1/swagger.json` altında geliştirme ortamında sunulur. `/health/live` süreç durumunu, `/health/ready` PostgreSQL bağlantısını kontrol eder.

PostgreSQL'e host üzerinden bağlanılan geliştirme ortamında aynı ayarları süreç ortamına aktar. Compose içindeki `Host=db` değerini hosttan ulaşılabilir adres ve portla değiştir.

```sh
dotnet tool restore
dotnet build
dotnet ef database update --project src/LifeTracker.Api
dotnet run --project src/LifeTracker.Api --urls http://localhost:8080
dotnet test
```

Migration eklemek için `dotnet ef migrations add <Name> --project src/LifeTracker.Api --output-dir Data/Migrations` kullan. Model tutarlılığını `dotnet ef migrations has-pending-model-changes --project src/LifeTracker.Api` ile kontrol et. Yalnızca unit testleri çalıştırmak için `dotnet test tests/LifeTracker.UnitTests` kullan.

## Ortam değişkenleri

| Değişken | Kullanım |
| --- | --- |
| `ConnectionStrings__DefaultConnection` | PostgreSQL bağlantı dizesi. Uzak veya managed veritabanında `SSL Mode=Require` (mümkünse sağlayıcı sertifikasıyla `VerifyFull`) ekle. |
| `Jwt__Issuer`, `Jwt__Audience`, `Jwt__SigningKey` | Token issuer, audience ve en az 32 bayt rastgele imzalama anahtarı. Production'da 10'dan az farklı karakter içeren veya `changeme`, `secret`, `example` gibi yer tutucu içeren anahtarlar reddedilir. |
| `Jwt__AccessTokenExpirationMinutes`, `Jwt__RefreshTokenExpirationDays` | Varsayılan 15 dakika ve 30 gün |
| `Email__Host`, `Email__Port`, `Email__Username`, `Email__Password`, `Email__FromAddress` | SMTP STARTTLS bağlantısı, varsayılan port 587. Development ortamında SMTP isteğe bağlı, production ortamında zorunlu. |
| `Email__PublicBaseUrl` | Mobil uygulamanın yönettiği HTTPS doğrulama ve parola sıfırlama bağlantılarının tabanı |
| `Maintenance__IntervalMinutes`, `Maintenance__BatchSize` | İsteğe bağlı. Bakım servisinin çalışma aralığı (varsayılan 360 dakika, ilk çalışma açılıştan 5 dakika sonra) ve tek bir silme ifadesindeki en fazla satır sayısı (varsayılan 1000). |
| `Cors__AllowedOrigins__0` | İzin verilen ilk tarayıcı origin'i. Ek origin'ler için son sayıyı artır. |
| `ReverseProxy__KnownProxies__0`, `ReverseProxy__KnownNetworks__0` | TLS sonlandıran güvenilir ters vekilin IP adresi veya CIDR aralığı (ör. `172.18.0.0/16`). `X-Forwarded-For` ve `X-Forwarded-Proto` yalnızca bunlardan kabul edilir; ayarlanmazsa IP rate limit'leri vekil adresini görür. |
| `AllowedHosts` | API'nin yanıt verdiği host adları, `;` ile ayrılır (varsayılan `*`). Health probe'larının kullandığı adı da ekle. |
| `Health__AllowedNetworks__0` | İsteğe bağlı. Ayarlanırsa `/health/*` yalnızca bu CIDR aralıklarından erişilebilir, diğerleri 404 alır. |
| `AppLinks__AppleAppId`, `AppLinks__AndroidPackage`, `AppLinks__AndroidSha256Fingerprints__0` | Universal Links / App Links. `AppleAppId` `TEAMID.bundle.id` biçimindedir. Ayarlanınca `/.well-known/apple-app-site-association` ve `/.well-known/assetlinks.json` hesap bağlantısı yollarını uygulamaya bağlar; ayarlanmazsa 404 döner. |
| `RevenueCat__WebhookAuthorization` | RevenueCat webhook'unun `Authorization` başlığında göndereceği değerin aynısı (ör. `Bearer <rastgele-uzun-değer>`). Boşsa (varsayılan) `POST /billing/revenuecat/webhook` 404 döner. |
| `RevenueCat__SecretApiKey` | İsteğe bağlı RevenueCat gizli (secret, v1) API anahtarı. Ayarlanırsa webhook ve `POST /billing/refresh` aboneyi `GET https://api.revenuecat.com/v1/subscribers/{app_user_id}` ile okur; ayarlanmazsa webhook payload'ı kullanılır ve refresh yalnızca kayıtlı durumu döner. |
| `RevenueCat__EntitlementId` | Premium sayılan entitlement kimliği, varsayılan `premium`. |
| `ASPNETCORE_ENVIRONMENT` | Geliştirme için `Development`, dağıtımda `Production` |
| `POSTGRES_PASSWORD` | Compose geliştirme veritabanının parolası |

## HTTP sözleşmesi

Kaynaklar `/api/v1` altında sunulur. JWT gerektiren uçlara `Authorization: Bearer <access-token>` gönderilir. JSON enum değerleri `Active`, `Completed` veya `Paused` gibi adlarla iletilir. UTC instant alanlarında ISO 8601 offset kullanılır. Proje ve görev tarihleri `YYYY-MM-DD` takvim tarihidir.

| Yol | İşlemler |
| --- | --- |
| `/auth` | POST register, login, refresh, logout, logout-all, request-verification, verify-email, forgot-password, reset-password. GET sessions. DELETE sessions/{id}. |
| `/users/me` | GET profil, PUT profil, DELETE mevcut parolayla hesap silme, POST change-password |
| `/categories`, `/projects`, `/tasks`, `/time-entries` | GET liste, GET /{id}, POST oluştur, PUT /{id}, DELETE /{id}?version=N |
| `/projects/{id}/summary` | GET görev ilerlemesi, kayıtlı süre ve tahmin farkı |
| `/planner/items`, `/planner/series`, `/planner/occurrences` | GET liste (`from`, `to` gün aralığı; occurrence için `seriesId`), GET /{id}, POST oluştur, PUT /{id}, DELETE /{id}?version=N |
| `/planner/templates` | GET liste (ada göre), GET /{id}, POST oluştur, PUT /{id}, DELETE /{id}?version=N |
| `/pomodoro/sessions` | GET liste (`from`, `to` instant aralığı `startedAt` üzerinde), GET /{id}, POST oluştur, PUT /{id}, DELETE /{id}?version=N |
| `/goals` | GET liste (başlığa göre; arşivliler için `includeArchived=true`), GET /{id}, POST oluştur, PUT /{id}, DELETE /{id}?version=N |
| `/billing` | POST `revenuecat/webhook` (anonim, RevenueCat), POST `refresh`, POST `dev/premium` (yalnızca Development) |
| `/analytics/report` | GET rapor (yalnızca premium) (`from`, `to`, `timeZone` zorunlu; `bucket`, `weekStartsOn`, `projectIds`, `categoryIds`, `tags` isteğe bağlı) |
| `/timer` | GET active. POST start, repeat, switch, pause, resume, stop, cancel. |
| `/sync` | POST push. GET pull, bootstrap, status. |

Liste sorgularında `pageNumber` ve `pageSize` kullanılır. Varsayılan sayfa boyutu 25 ve maksimum 100'dür. `search` metin arar. `descending=true` sıralamayı tersine çevirir. Kategori, proje ve görevler `sortOrder`, süre kayıtları `startedAt` ile sıralanır. Eşitlikte UUID kullanılır. `categoryId`, `projectId`, `includeArchived`, `projectStatus`, `taskStatus`, `priority`, `from` ve `until` ilgili listeye göre uygulanır.

### Planlayıcı ve tekrarlayan aktiviteler

Planlayıcı kayıtları kullanıcının yerel takvim gününe bağlıdır: `date`/`startDate` `YYYY-MM-DD`, `startMinute` gece yarısından sonraki dakika (0–1439), `durationMinutes` 5–1440. Üç kayıt türü sync push/pull ile de yazılır ve okunur (`entityType`: `PlannerItem`, `PlannerSeries`, `PlannerOccurrence`).

- `PlannerItem`: tek seferlik blok (`title`, `date`, `startMinute`, `durationMinutes`, `notes`, `color`, `projectId`, `categoryId`, `completed`).
- `PlannerSeries`: tekrarlanan blok. `rule` RFC 5545 RRULE alt kümesidir: `frequency` (`Daily`, `Weekly`, `Monthly`, `Yearly`), `interval` 1–365, `byWeekday` (0 = Pazar … 6 = Cumartesi, yalnızca haftalık; boşsa başlangıç gününün haftanın günü), `until` (başlangıçtan önce olamaz), `count` 1–10000. Hafta pazartesi başlar. Occurrence'ları istemci üretir.
- `PlannerOccurrence`: serinin tek bir tarihine ait değişiklik (`seriesId`, `date`, `skipped`, `completed`, isteğe bağlı `startMinute`, `durationMinutes`, `title`). Seri ve tarih başına tek canlı kayıt vardır. Silinmiş bir kimlikle yeniden oluşturma kaydı daha yüksek sürümle geri getirir, böylece istemciler kimliği (seri, tarih) çiftinden türetebilir.
- Seri silinince ona ait occurrence kayıtları da aynı transaction'da silinir ve değişiklik günlüğüne tombstone olarak yazılır. Bağlı proje ve kategori kullanıcıya ait olmalıdır.
- `DayTemplate`: gün şablonu (`name` 1–60 karakter, `blocks` 1–50 blok: `title`, `startMinute`, `durationMinutes`, `notes`, `color`, `projectId`, `categoryId`). Bloklar tek bir jsonb kolonunda tutulur ve başlangıç saatine göre sıralı döner. Hesap başına en fazla 50 şablon vardır. Bağlı proje ve kategori kullanıcıya ait olmalıdır; arşivli olanlara izin verilir. Şablonu bir güne uygulamak istemcide olur: istemci bloklardan normal `PlannerItem` kayıtları oluşturur. Sync `entityType` değeri `DayTemplate`'tir.

### Pomodoro oturumları

`PomodoroSession`, kullanıcı bir pomodoroyu bitirdiğinde uygulamanın yazdığı tamamlanmış oturumdur. Odak süresinin kendisi `pomodoro` etiketli normal süre kayıtları olarak tutulur; oturum turları, mola süresini ve kullanılan ayarları saklar. REST ve sync push/pull ile yazılır ve okunur (`entityType`: `PomodoroSession`, payload REST `data` gövdesiyle aynıdır).

- Alanlar: `startedAt`, `endedAt`, `focusSeconds`, `breakSeconds`, `completedRounds`, `interruptedRounds`, `focusMinutes`, `shortBreakMinutes`, `longBreakMinutes`, isteğe bağlı `projectId`, `projectTaskId`, `categoryId`, `description` (en fazla 4000 karakter).
- Kurallar: `endedAt` `startedAt`'tan sonra, aralık en fazla 7 gün ve `endedAt` sunucu saatinden en fazla 5 dakika ileride olabilir. `focusSeconds` ve `breakSeconds` 0–604800, toplamları aralığı en fazla 60 saniye aşabilir. Turlar 0–1000, `focusMinutes` 1–180, `shortBreakMinutes` 1–60, `longBreakMinutes` 1–120. Bağlantılar süre kayıtlarıyla aynı kurallara uyar: görev projesini belirler, arşivli proje veya kategori yalnızca değişmiyorsa kabul edilir.
- Liste `startedAt` sırasıyla döner; `from` dahil, `to` hariç instant'lardır. Sayfa boyutu varsayılan 100, en fazla 250. Silinmiş bir kimlikle yeniden oluşturma kaydı daha yüksek sürümle geri getirir.

### Hedefler

`Goal`, günlük veya haftalık süre hedefidir. REST ve sync push/pull ile yazılır ve okunur (`entityType`: `Goal`, payload REST `data` gövdesiyle aynıdır). İlerleme ve seriler cihazda hesaplanır; sunucu yalnızca saklar ve senkronize eder.

- Alanlar: `title` (kırpılır, 1–80 karakter), `period` (`Daily` veya `Weekly`), `targetMinutes` (`Daily` için 1–1440, `Weekly` için 1–10080), `categoryId`, `projectId` (en fazla biri), `color` (en fazla 20 karakter, kategori ve projeyle aynı), `isArchived`.
- Bağlı kategori ve proje kullanıcıya ait ve silinmemiş olmalıdır (yoksa `not_found`); arşivli olan yalnızca bağlantı değişmiyorsa kabul edilir. Planlayıcı blokları ve gün şablonlarında olduğu gibi bağlı proje veya kategori silinince hedef ve bağlantı kimliği kalır; istemciler artık var olmayan bağlantıyı yok sayar.
- Hesap başına en fazla 100 hedef (`quota_exceeded`). Liste varsayılan olarak arşivlenmemiş hedefleri başlık sırasıyla döner; sayfa boyutu varsayılan 100, en fazla 250.

### Premium ve RevenueCat

Profil (`GET`/`PUT /users/me`) `premium` nesnesini içerir: `{ "active": bool, "expiresAt": string|null, "productId": string|null, "willRenew": bool }`. `active`, `expiresAt` gelecekteyse doğrudur. Süresiz (lifetime) satın alımlar `expiresAt` olarak `9999-12-31T23:59:59Z` taşır. Mobil uygulama RevenueCat'e kullanıcının UUID'siyle giriş yapar.

- `POST /billing/revenuecat/webhook`: anonimdir; `Authorization` başlığı `RevenueCat__WebhookAuthorization` ile sabit zamanlı karşılaştırılır (yanlışsa 401 `unauthorized`, ayar boşsa 404). Doğrulanmış her olay 200 ve `data.outcome` (`Applied`, `Duplicate`, `Stale`, `Ignored`) alır, böylece RevenueCat tekrar denemez; gövdesi webhook olmayan istek 400 `validation_error` alır. Olay kimlikleri `RevenueCatEvents` tablosunda tutulur ve tekrar gelen olay hiçbir şey değiştirmez (`Duplicate`). Kullanıcı `app_user_id`, `original_app_user_id` ve `aliases` içindeki ilk bilinen UUID'dir; `$RCAnonymousID:` kimlikleri ve bilinmeyen kullanıcılar yok sayılır.
- Yalnızca `entitlement_ids` içinde `RevenueCat__EntitlementId` bulunan olaylar entitlement'ı değiştirir: `INITIAL_PURCHASE`, `RENEWAL`, `PRODUCT_CHANGE`, `UNCANCELLATION` bitişi (`expiration_at_ms`, yoksa süresiz) ve ürünü yazar, `willRenew` doğru olur; `NON_RENEWING_PURCHASE` aynısını `willRenew` yanlış olarak yapar; `CANCELLATION` yalnızca `willRenew`'i kapatır; `EXPIRATION` bitişi olay süresine çeker. `BILLING_ISSUE`, `TEST` ve diğer türler değişiklik yapmaz. `TRANSFER` (genelde entitlement listesi taşımaz) `transferred_from` kullanıcılarından premium'u kaldırır, ardından `transferred_to` kullanıcılarını yeniler (REST anahtarı yoksa gönderenlerin durumu taşınır).
- Kullanıcıya en son uygulanan olaydan (`event_timestamp_ms`) eski olaylar yok sayılır (`Stale`). `RevenueCat__SecretApiKey` ayarlıysa durum olay payload'ı yerine RevenueCat REST API'sinden okunur (`subscriber.entitlements[<id>].expires_date`/`product_identifier`, `subscriber.subscriptions[<ürün>].unsubscribe_detected_at`); API'ye ulaşılamazsa payload kullanılır.
- `POST /billing/refresh` (JWT): anahtar ayarlıysa çağıranı REST API'den yeniler ve o ana kadarki olayları kapsadığı için daha eski geciken olayları geçersiz kılar; her durumda `premium` nesnesini döner. RevenueCat'e ulaşılamazsa 503 `billing_unavailable`. Uygulama satın alma veya geri yüklemeden hemen sonra çağırır.
- `POST /billing/dev/premium` (JWT, yalnızca Development, diğer ortamlarda 404): `{ "active": true }` 30 günlük premium (`productId` `dev_premium`) verir, `false` kaldırır; `premium` nesnesini döner.
- Webhook IP başına dakikada 120, billing uçları kullanıcı başına dakikada 20 istekle sınırlıdır.

### Analiz raporu

`GET /api/v1/analytics/report` premium özelliğidir; premium olmayan kullanıcı 403 `premium_required` alır. Rapor kullanıcının silinmemiş süre kayıtları ve pomodoro oturumlarından salt okunur bir rapor hesaplar. Mobil uygulama aynı raporu çevrimdışı hesapladığı için tanımlar sözleşmenin parçasıdır.

- Sorgu: `from`, `to` (`YYYY-MM-DD`, dahil yerel günler, `to` ≥ `from`, en fazla 1100 gün, 1970–2200), `timeZone` (IANA kimliği), `bucket` (`day`, `week`, `month`; varsayılan 31 güne kadar gün, 183 güne kadar hafta, sonrası ay), `weekStartsOn` (0 = Pazar … 6, varsayılan 1), tekrarlanabilir `projectIds`, `categoryIds`, `tags`. Aynı türdeki değerler VEYA, farklı türler VE ile birleşir; etiketler büyük/küçük harf duyarsızdır. Oturumlar yalnızca proje ve kategoriyle süzülür. Geçersiz değerler 400 `validation_error` alır.
- Aralık R, `from` gününün yerel gece yarısından `to`+1 gününün yerel gece yarısına kadardır; önceki aralık aynı sayıda gün öncesidir. Var olmayan yerel gece yarısı (DST boşluğu) ondan sonraki ilk instant'a, iki kez yaşanan gece yarısı ilkine eşlenir.
- Bir kaydın bir aralıktaki süresi `durationSeconds × örtüşme / (endedAt − startedAt)` ile orantılı bölünür; duraklatılmış timer kayıtlarının süresi duvar saati aralığına yayılır. Saatlik dağılım yerel saat sınırlarında ve UTC offset değişimlerinde bölünür.
- Toplamlar yuvarlanmadan tutulur; her saniye alanı en sonda tam saniyeye (`AwayFromZero`), oranlar (`change`, `share`, `completionRate`, `shareOfTotal`, `averageRoundsPerSession`) yuvarlanmamış toplamlardan 4 ondalığa yuvarlanır. "En iyi" ve "zirve" değerleri yalnızca sıfırdan büyük süre varsa döner, yuvarlanmış değerleri karşılaştırır ve eşitlikte en erken tarih veya en küçük indeks kazanır.
- Yanıt alanları: `from`, `to`, `timeZone`, `bucket`, `weekStartsOn`, `totals`, `trend`, `categories`, `projects`, `pomodoro`, `records` (tüm zamanlar, filtreli), `averages`, `hourly`. Ayrıntılı alan listesi `AnalyticsReport` DTO'sunda ve Swagger şemasındadır.

Başarılı veri yanıtları `success`, `data`, `message` zarfını kullanır. Silme ve oturum kapatma gibi gövdesiz yanıtlar 204 döner. Hatalar Problem Details içinde `status`, `title`, `detail`, `errorCode`, `traceId` ve `errors` alanlarını kullanır.

### Hesap ve oturum

`POST /api/v1/auth/register` için `email`, `password`, `username`, `displayName` gönderilir. Kayıt, parola sıfırlama talebi ve doğrulama talebi genel 202 yanıtı döner. E-posta doğrulaması profil durumuna işlenir. Giriş doğrulama öncesinde de mümkündür.

`POST /api/v1/auth/login` örneği

```json
{
  "email": "user@example.com",
  "password": "a-long-unique-password",
  "deviceId": "481dde19-f8d6-40a7-b599-ff1ab4c651a3",
  "deviceName": "My phone"
}
```

Başarılı yanıtta `data` içinde `accessToken`, `refreshToken`, `accessTokenExpiresAt`, `refreshTokenExpiresAt` ve `sessionId` bulunur. Cihaz UUID'sini kurulum başına sabit tut. Refresh isteğinin gövdesi `{"token":"<refresh-token>"}`. Bir cihazdaki refresh çağrılarını sırala ve yeni token çiftini atomik olarak sakla. Kullanılmış refresh token yeniden sunulursa ilgili cihaz oturumu iptal edilir. İstisna: yanıtı kaybolan bir refresh isteği aynı token'la 20 saniye içinde tekrarlanırsa ve bu token oturumda en son kullanılan token ise yeni bir çift verilir, kaybolan yanıttaki refresh token geçersiz olur. Parola değişikliği ve sıfırlama tüm oturumları kapatır.

E-posta bağlantıları `<Email__PublicBaseUrl>/verify-email#token=…` ve `<Email__PublicBaseUrl>/reset-password#token=…` biçimindedir. Token fragment içinde olduğundan sunucuya ve erişim loglarına gitmez. Uygulama veya köprü sayfası fragment içindeki token'ı alıp ilgili POST isteğini yapar. Doğrulama gövdesi `{"token":"..."}`, sıfırlama gövdesi `{"token":"...","newPassword":"..."}`. E-postalar, token ile aynı veritabanı transaction'ında `EmailOutbox` tablosuna yazılır (token e-postası olmadan oluşmaz) ve arka plan dağıtıcısı tarafından gönderilir; istekler SMTP'yi beklemez, böylece yanıt süresi hesabın var olup olmadığını göstermez. Dağıtıcı aynı instance'tan anında uyandırılır, diğer instance'lar tabloyu 15 saniyede bir yoklar. Satırlar `FOR UPDATE SKIP LOCKED` ve 2 dakikalık kira ile alınır, böylece birden çok instance aynı e-postayı aynı anda göndermez ve çöken bir instance'ın aldığı satır kira bitince yeniden denenir (teslimat en az bir kezdir). Başarısız gönderim 30 sn, 1, 2, 4 dakika aralıklarla toplam 5 kez denenir, sonra başarısız işaretlenir. Token süresi dolmuş satır (sıfırlama 30 dakika, doğrulama 24 saat) gönderilmez, düşürülür. Bağlantı ham token içerdiğinden satırdaki gövde gönderim, kalıcı hata veya süre dolumunda hemen silinir; satırın kendisi 7 gün sonra bakım servisiyle silinir. Mesajlar yeniden başlatmada kaybolmaz. SMTP bulunmayan geliştirme ortamında e-posta gönderimi devre dışıdır ve outbox satırı yazılmaz.

Mobil uygulama bağlantıları özel şema yerine HTTPS Universal Links / App Links ile almalıdır. `Email__PublicBaseUrl` host'u bu API ise `AppLinks__*` ayarları yeterlidir; ayrı bir web sitesiyse iki `.well-known` dosyası o sitede yayımlanmalıdır.

Kötüye kullanım sınırları:

- IP başına `auth` politikası dakikada 30 istek. IPv6 adresleri /64 ön ekine göre gruplanır.
- E-posta adresi başına (IP'den bağımsız): register, request-verification ve forgot-password için ayrı ayrı 15 dakikada 10 istek. 15 dakika içinde 10 başarısız giriş adresi 15 dakika kilitler, başarılı giriş sayacı sıfırlar. Sınır hesabın var olup olmadığına bakmadan uygulanır ve her durumda aynı 429 `rate_limited` yanıtı döner. Sayaçlar PostgreSQL'deki `AccountThrottles` tablosunda (işlem, normalize e-postanın SHA-256 özeti) anahtarıyla tutulur; e-posta adresi saklanmaz. Her güncelleme tek bir atomik UPSERT ifadesidir, bu yüzden sayaçlar yeniden başlatmadan etkilenmez ve tüm instance'lar arasında paylaşılır. Süresi dolan satırları bakım servisi siler.
- Kimliği doğrulanmış her kullanıcı için tüm uçlarda dakikada 300 istek; sync uçlarında ayrıca dakikada 60 istek.
- Hesap başına canlı kayıt sınırları: 500 kategori, 2.000 proje, 20.000 görev, 200.000 süre kaydı, 50.000 planlayıcı bloğu, 5.000 seri, 100.000 occurrence değişikliği, 50 gün şablonu, 50.000 pomodoro oturumu. Sınırdaki oluşturma REST'te 400, sync'te mutation sonucu olarak `quota_exceeded` döner.
- Liste uçlarında `pageNumber` en fazla 10.000'dir.

Tüm yanıtlar `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY` ve `Referrer-Policy: no-referrer` taşır; `/auth` ve `/users` yanıtları ayrıca `Cache-Control: no-store` ile döner.

### Proje saatlik ücreti

`ProjectInput` isteğe bağlı `hourlyRate` (0–1.000.000, en fazla 2 ondalık, numeric(12,2)) ve `currency` (ISO 4217, tam olarak 3 büyük ASCII harf) alanlarını içerir. `hourlyRate` verilirse `currency` zorunludur; ikisi de gönderilmezse null olur, böylece eski istemciler çalışmaya devam eder. Alanlar REST, sync push ve pull üzerinden aynı şekilde akar; geçersiz değerler `validation_error` alır.

### Kaynak düzenleme

`POST /api/v1/categories` için örnek gövde

```json
{
  "id": "12d3731b-483d-471b-8601-220e784cf987",
  "data": { "name": "Development", "sortOrder": 20 }
}
```

`id` atlanabilir. Oluşturma 201 ile kaydın ID ve sürümünü döner. Güncelleme aynı `data` alanıyla birlikte `version` ister. Başka cihazın güncellemesi nedeniyle stale sürüm gönderilirse 409 döner. Proje arşivleme için `status: "Archived"`, kategori için `isArchived: true` kullan.

### Kronometre

Start gövdesi `id` ve `mutationId` UUID'leri ile `activity` nesnesini içerir. Boş aktivite nesnesi genel zaman takibi başlatır. `repeat` gövdesi `id`, `mutationId` ve önceki `timeEntryId` alanlarını alır. `switch` gövdesi `id` (aktif oturum), `version`, `mutationId`, `newId` ve `activity` alanlarını alır. Diğer komutlar `id`, `mutationId` ve `version` ister.

```json
{
  "id": "71290464-9d52-4687-8748-61e25b8f3de5",
  "mutationId": "97d1bcf1-448f-4fa3-b632-d8ff219c546d",
  "activity": { "description": "Read", "tags": ["books"] }
}
```

Start ve geçiş yanıtları `data` içinde `id`, `activity`, `status`, `startedAt`, `endedAt`, `timeEntryId`, `version`, `elapsedSeconds`, `runningSince` ve `serverTime` taşır. Ekran sayacını durum alındığında `elapsedSeconds` ile başlat ve Running durumunda geçen yerel monoton süreyi ekle. Aktif oturum bulunmadığında `data` null'dır.

`POST /timer/switch` aktivite değiştirmeyi tek transaction ve tek sunucu anı (`now`) ile yapar: Running veya Paused oturum stop komutuyla aynı şekilde `now` anında durdurulur (`source: "Timer"` süre kaydı aynı biçimde oluşur, duraklatılmış süre sayılmaz) ve `newId` kimlikli yeni oturum verilen `activity` ile `startedAt = now` olarak Running başlar. Böylece önceki kaydın `endedAt` değeri yeni oturumun `startedAt` değerine eşittir ve arada boşluk kalmaz. Yanıt, start ile aynı biçimde yeni aktif oturumdur. Aktivite start ile aynı kurallarla doğrulanır; herhangi bir hata tüm geçişi geri alır ve mevcut oturum çalışmaya devam eder. Hatalar: bilinmeyen veya başka kullanıcıya ait `id` için 404 `not_found`, eski `version` için 409 `version_conflict`, aktif olmayan oturum için 409 `invalid_timer_transition`, kullanılmış `newId` için 409 `timer_conflict`. Değişiklik günlüğüne stop ve start ile aynı kayıtlar düşer: durdurulan oturum, yeni süre kaydı ve yeni oturum.

```json
{
  "id": "71290464-9d52-4687-8748-61e25b8f3de5",
  "version": 3,
  "mutationId": "2b0e4a57-0f53-4c1e-9d8e-5b5d3f0f6a10",
  "newId": "0c9d7a1e-6a0b-4f3a-8a8f-0f3c2a7e5b11",
  "activity": { "description": "Write", "tags": ["notes"] }
}
```

Yeniden denemede aynı mutation UUID'si ve aynı gövde gönderilmelidir. PostgreSQL bir kullanıcı için tek Running veya Paused oturuma izin verir. Duraklatma aralıkları sayılmaz. Stop, kaydı ve durum değişikliğini tek transaction içinde yazar. Aynı oturuma sonradan gönderilen stop aynı `timeEntryId` değerini döner. Kronometre geçişlerinde sunucu zamanı kullanılır. Manuel kayıtlarda çakışmaya izin verilir ve her kaydın süresi toplama dahil edilir.

### Süre kayıtlarını bölme ve birleştirme

`TimeEntryInput` (`startedAt`, `endedAt`, `activity`) isteğe bağlı `durationSeconds` alanını da alır; REST gövdelerinde ve `TimeEntry` sync payload'larında aynı kurallar geçerlidir. Alan gönderilmezse veya null ise davranış eskisiyle aynıdır. `span` = `floor(endedAt − startedAt)` saniyedir.

- Manuel kayıtlar (yeni veya mevcut, timer olmayan): `durationSeconds` verilirse `1 ≤ d ≤ span` olmalıdır ve kayıt bu süreyi saklar; verilmezse süre `span` olur. Böylece boşluklu kayıtlar birleştirilebilir veya bölmede duraklatılmış süre dışarıda bırakılabilir. 31 gün ve "bitiş sunucu zamanını geçemez" kuralları sürer.
- Timer kayıtları (`source: "Timer"`): aralık yalnızca daraltılabilir (`yeniBaşlangıç ≥ eskiBaşlangıç`, `yeniBitiş ≤ eskiBitiş`, `yeniBitiş > yeniBaşlangıç`, en az 1 saniye). Eski aralığın dışına taşan her değişiklik `validation_error` alır. Aralık değişmezse süre değişmez; gönderilen `durationSeconds` mevcut değere eşit olmalıdır. Daraltmada `durationSeconds` verilirse `1 ≤ d ≤ min(yeniSpan, eskiSüre)` olmalıdır; verilmezse `floor(eskiSüre × yeniSpan / eskiSpan)` (en az 1, en fazla eski süre) kullanılır. Kayıt Timer olarak kalır ve süresi hiçbir zaman artmaz.

Bölme için istemci kaydı daraltır ve kalan parçayı manuel kayıt olarak (isteğe bağlı `durationSeconds` ile) oluşturur; birleştirme için bir kaydı genişletir (yalnızca manuel) ve toplam süreyi `durationSeconds` ile verir, diğerini siler.

### Cihaz senkronizasyonu

İlk kurulumda `GET /sync/bootstrap` çağır ve `hasMore` doğru olduğu sürece `GET /sync/pull?after=<nextCursor>` ile devam et. Yerel veriler ve cursor aynı SQLite transaction'ında güncellenmelidir. `data.items` elemanları `cursor`, `entityId`, `entityType`, `version`, `deleted` ve `payload` içerir. `deleted: true` yerel silmeyi uygular. Yerel kopyada daha yüksek `version` varsa gelen eski sürüm yok sayılmalıdır. 0 ile kullanıcının en son cursor'ı (`GET /sync/status` içindeki `latestCursor`) arasındaki her cursor geçerlidir; bu aralığın dışındaki cursor 409 `invalid_cursor` alır ve bu durumda yeni bir yerel kopya için bootstrap akışını kullan.

Değişiklik günlüğü (`SyncChanges`) sıkıştırılır: 30 günden eski bir değişiklik, aynı varlığın (kullanıcı, tür, kimlik) daha yeni bir değişikliği varsa silinir. Silme kayıtları (tombstone) hiç silinmez ve her varlığın en son değişikliği her zaman kalır. Bu nedenle herhangi bir cursor'dan (bootstrap'teki 0 dahil) çekme aynı son duruma ulaşır; yalnızca ara sürümler atlanır. Bir istemcinin cursor'ının işaret ettiği satır silinmiş olabileceğinden pull, cursor'ın günlükte bulunmasını değil kullanıcının en son cursor'ını aşmamasını şart koşar. Sorgu kullanıcıya göre filtrelendiği için başka bir cursor değeri diğer kullanıcıların verisini göstermez.

`POST /api/v1/sync/push` örneği

```json
{
  "mutations": [
    {
      "mutationId": "8fc6acc5-e7fe-4d5c-bc68-fc2cafcbe257",
      "entityType": "Category",
      "entityId": "12d3731b-483d-471b-8601-220e784cf987",
      "operation": "Update",
      "baseVersion": 1,
      "payload": { "name": "Study", "sortOrder": 20 },
      "clientTimestamp": "2026-11-30T13:00:00Z",
      "deviceId": "481dde19-f8d6-40a7-b599-ff1ab4c651a3"
    }
  ]
}
```

Push türleri `Category`, `Project`, `ProjectTask`, `TimeEntry`, `PlannerItem`, `PlannerSeries`, `PlannerOccurrence`, `DayTemplate`, `PomodoroSession` ve `Goal`. `TimerSession` pull üzerinden güncellenir. Batches en fazla 50 mutation içerir ve sırasıyla uygulanır. `data` dizisinde her değişiklik için `mutationId`, `applied`, `data`, `errorCode` ve `detail` bulunur. Kısmi başarı mümkündür. Başarılı mutation aynı kimlik ve gövdeyle güvenli biçimde tekrarlanabilir. Çakışma çözümünde son sürümü çekip kullanıcının değişikliğini yeni mutation kimliğiyle gönder. Create sürümü sıfırdır ve Delete payload almaz. Cihaz saati conflict sırası veya sunucu cursor'u belirlemez. Payload'lar REST gövdeleriyle aynı alan kurallarıyla (zorunlu alanlar, uzunluk ve aralık sınırları, iç içe `activity` ve `blocks`) doğrulanır; geçersiz mutation `validation_error`, beklenmeyen bir sunucu hatası ise `internal_error` sonucu alır ve geri alınır, batch'in kalanı uygulanmaya devam eder. Mutation makbuzları 30 gün saklanır; daha eski bir mutation'ın tekrarı kayıtlı sonucu değil çakışma hatası alır. Değişiklik günlüğü yukarıda anlatıldığı gibi sıkıştırılır, tamamen temizlenmez.

### Bakım servisi

`MaintenanceService` açılıştan 5 dakika sonra ve ardından `Maintenance__IntervalMinutes` aralığıyla (varsayılan 6 saat) çalışır. Her adım en fazla `Maintenance__BatchSize` satırlık ayrı silme ifadeleriyle ilerler, büyük transaction açmaz; bir adımın hatası loglanır ve diğerlerini durdurmaz. Birden çok instance'ta aynı anda çalışması güvenlidir.

- 30 günden eski mutation makbuzları.
- 7 günden uzun süre önce iptal edilmiş veya süresi dolmuş oturumlar ve bunlara bağlı refresh token'lar (FK cascade). Bu oturumların token'larıyla refresh zaten reddedildiği için reuse detection etkilenmez; canlı oturumların token'larına dokunulmaz.
- 1 günden uzun süre önce kullanılmış veya süresi dolmuş e-posta doğrulama ve parola sıfırlama token'ları. Silinmiş token ile istek, kullanılmış veya süresi dolmuş token ile aynı hatayı alır.
- Penceresi ve kilidi bitmiş `AccountThrottles` satırları.
- 7 günden eski `EmailOutbox` satırları.
- `SyncChanges` sıkıştırması (30 günden eski, yerini daha yeni bir değişikliğe bırakmış ve tombstone olmayan satırlar).
- 30 günden eski işlenmiş RevenueCat olay kimlikleri (`RevenueCatEvents`). Daha sonra tekrar gelen eski bir olay yine kullanıcının son uyguladığı olaydan eski olduğu için yok sayılır.

## Dağıtım

Docker image, .NET 10 runtime üzerinde ayrıcalıksız kullanıcıyla çalışır. Production PostgreSQL bağlantısını ve sırları hosting ortamına enjekte et. Managed PostgreSQL bağlantısında sağlayıcının TLS ayarlarını kullan. HTTPS proxy üzerinden dağıtımda yalnızca proxy IP adreslerini güvenilir olarak yapılandır. Health probe'larını dış TLS uç noktasına veya uygun iç port yapılandırmasına yönlendir.

Web instance'larını başlatmadan önce tek release job olarak aynı image'ı `--migrate` argümanıyla çalıştır. Normal API açılışı şema değişikliği yapmaz. Bu geliştirme sürümünün rollout öncesi açık işleri için [geliştirme durumuna](DEVELOPMENT_PROGRESS.md) bak.
