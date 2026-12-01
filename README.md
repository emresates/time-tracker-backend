# LifeTracker API

LifeTracker mobil uygulamasının zaman takibi, proje yönetimi ve cihazlar arası senkronizasyon API'si. Bu sürümde hesaplar, kategoriler, projeler, görevler, kronometre ve süre kayıtları çalışır. Uygulanan kapsam ve geliştirme sırası [DEVELOPMENT_PROGRESS.md](DEVELOPMENT_PROGRESS.md) dosyasında yer alır.

## Mimari

`src/LifeTracker.Api`, ASP.NET Core 10 üzerinde çalışan tek üretim projesidir. Controller'lar HTTP sözleşmesini, servisler iş kurallarını, EF Core/Npgsql ise PostgreSQL erişimini yönetir. İstek ve yanıtlar DTO kullanır. İş kuralları deterministiktir. Test projeleri xUnit, ASP.NET Core TestServer ve PostgreSQL Testcontainers kullanır.

İlk migration `Users`, `UserSettings`, `Sessions`, `RefreshTokens`, `AccountTokens`, `Categories`, `Projects`, `Tasks`, `TimeEntries`, `Timers`, `TimerSegments`, `SyncChanges` ve `MutationReceipts` tablolarını oluşturur. `PlannerSync` migration'ı `PlannerItems`, `PlannerSeries` ve `PlannerOccurrences` tablolarını, `DayTemplates` migration'ı `DayTemplates` tablosunu ekler. Kayıt ilişkileri kullanıcı kimliğini içerir. Hesap silme işleminde bu tablolardaki kullanıcı verileri birlikte silinir. Genel başlangıç verisi eklenmez.

## Yerel geliştirme

.NET 10 SDK ve Docker Compose gerekir. `.env.example` dosyasını `.env` olarak kopyala. `POSTGRES_PASSWORD`, bağlantı dizesindeki `Password` ve `Jwt__SigningKey` değerlerini doldur. İmzalama anahtarı için `openssl rand -hex 32` kullanabilirsin.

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
| `ConnectionStrings__DefaultConnection` | PostgreSQL bağlantı dizesi |
| `Jwt__Issuer`, `Jwt__Audience`, `Jwt__SigningKey` | Token issuer, audience ve en az 32 bayt rastgele imzalama anahtarı |
| `Jwt__AccessTokenExpirationMinutes`, `Jwt__RefreshTokenExpirationDays` | Varsayılan 15 dakika ve 30 gün |
| `Email__Host`, `Email__Port`, `Email__Username`, `Email__Password`, `Email__FromAddress` | SMTP STARTTLS bağlantısı, varsayılan port 587. Development ortamında SMTP isteğe bağlı, production ortamında zorunlu. |
| `Email__PublicBaseUrl` | Mobil uygulamanın yönettiği HTTPS doğrulama ve parola sıfırlama bağlantılarının tabanı |
| `Cors__AllowedOrigins__0` | İzin verilen ilk tarayıcı origin'i. Ek origin'ler için son sayıyı artır. |
| `ReverseProxy__KnownProxies__0` | TLS sonlandıran güvenilir ters vekilin IP adresi |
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
| `/timer` | GET active. POST start, repeat, pause, resume, stop, cancel. |
| `/sync` | POST push. GET pull, bootstrap, status. |

Liste sorgularında `pageNumber` ve `pageSize` kullanılır. Varsayılan sayfa boyutu 25 ve maksimum 100'dür. `search` metin arar. `descending=true` sıralamayı tersine çevirir. Kategori, proje ve görevler `sortOrder`, süre kayıtları `startedAt` ile sıralanır. Eşitlikte UUID kullanılır. `categoryId`, `projectId`, `includeArchived`, `projectStatus`, `taskStatus`, `priority`, `from` ve `until` ilgili listeye göre uygulanır.

### Planlayıcı ve tekrarlayan aktiviteler

Planlayıcı kayıtları kullanıcının yerel takvim gününe bağlıdır: `date`/`startDate` `YYYY-MM-DD`, `startMinute` gece yarısından sonraki dakika (0–1439), `durationMinutes` 5–1440. Üç kayıt türü sync push/pull ile de yazılır ve okunur (`entityType`: `PlannerItem`, `PlannerSeries`, `PlannerOccurrence`).

- `PlannerItem`: tek seferlik blok (`title`, `date`, `startMinute`, `durationMinutes`, `notes`, `color`, `projectId`, `categoryId`, `completed`).
- `PlannerSeries`: tekrarlanan blok. `rule` RFC 5545 RRULE alt kümesidir: `frequency` (`Daily`, `Weekly`, `Monthly`, `Yearly`), `interval` 1–365, `byWeekday` (0 = Pazar … 6 = Cumartesi, yalnızca haftalık; boşsa başlangıç gününün haftanın günü), `until` (başlangıçtan önce olamaz), `count` 1–10000. Hafta pazartesi başlar. Occurrence'ları istemci üretir.
- `PlannerOccurrence`: serinin tek bir tarihine ait değişiklik (`seriesId`, `date`, `skipped`, `completed`, isteğe bağlı `startMinute`, `durationMinutes`, `title`). Seri ve tarih başına tek canlı kayıt vardır. Silinmiş bir kimlikle yeniden oluşturma kaydı daha yüksek sürümle geri getirir, böylece istemciler kimliği (seri, tarih) çiftinden türetebilir.
- Seri silinince ona ait occurrence kayıtları da aynı transaction'da silinir ve değişiklik günlüğüne tombstone olarak yazılır. Bağlı proje ve kategori kullanıcıya ait olmalıdır.
- `DayTemplate`: gün şablonu (`name` 1–60 karakter, `blocks` 1–50 blok: `title`, `startMinute`, `durationMinutes`, `notes`, `color`, `projectId`, `categoryId`). Bloklar tek bir jsonb kolonunda tutulur ve başlangıç saatine göre sıralı döner. Hesap başına en fazla 50 şablon vardır. Bağlı proje ve kategori kullanıcıya ait olmalıdır; arşivli olanlara izin verilir. Şablonu bir güne uygulamak istemcide olur: istemci bloklardan normal `PlannerItem` kayıtları oluşturur. Sync `entityType` değeri `DayTemplate`'tir.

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

Başarılı yanıtta `data` içinde `accessToken`, `refreshToken`, `accessTokenExpiresAt`, `refreshTokenExpiresAt` ve `sessionId` bulunur. Cihaz UUID'sini kurulum başına sabit tut. Refresh isteğinin gövdesi `{"token":"<refresh-token>"}`. Bir cihazdaki refresh çağrılarını sırala ve yeni token çiftini atomik olarak sakla. Kullanılmış refresh token yeniden sunulursa ilgili cihaz oturumu iptal edilir. Parola değişikliği ve sıfırlama tüm oturumları kapatır.

E-posta bağlantıları `/verify-email#token=…` ve `/reset-password#token=…` ile biter. Uygulama veya köprü sayfası fragment içindeki token'ı alıp ilgili POST isteğini yapar. Doğrulama gövdesi `{"token":"..."}`, sıfırlama gövdesi `{"token":"...","newPassword":"..."}`. SMTP bulunmayan geliştirme ortamında e-posta gönderimi devre dışıdır.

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

Start gövdesi `id` ve `mutationId` UUID'leri ile `activity` nesnesini içerir. Boş aktivite nesnesi genel zaman takibi başlatır. `repeat` gövdesi `id`, `mutationId` ve önceki `timeEntryId` alanlarını alır. Diğer komutlar `id`, `mutationId` ve `version` ister.

```json
{
  "id": "71290464-9d52-4687-8748-61e25b8f3de5",
  "mutationId": "97d1bcf1-448f-4fa3-b632-d8ff219c546d",
  "activity": { "description": "Read", "tags": ["books"] }
}
```

Start ve geçiş yanıtları `data` içinde `id`, `activity`, `status`, `startedAt`, `endedAt`, `timeEntryId`, `version`, `elapsedSeconds`, `runningSince` ve `serverTime` taşır. Ekran sayacını durum alındığında `elapsedSeconds` ile başlat ve Running durumunda geçen yerel monoton süreyi ekle. Aktif oturum bulunmadığında `data` null'dır.

Yeniden denemede aynı mutation UUID'si ve aynı gövde gönderilmelidir. PostgreSQL bir kullanıcı için tek Running veya Paused oturuma izin verir. Duraklatma aralıkları sayılmaz. Stop, kaydı ve durum değişikliğini tek transaction içinde yazar. Aynı oturuma sonradan gönderilen stop aynı `timeEntryId` değerini döner. Kronometre geçişlerinde sunucu zamanı kullanılır. Manuel kayıtlarda çakışmaya izin verilir ve her kaydın süresi toplama dahil edilir.

### Cihaz senkronizasyonu

İlk kurulumda `GET /sync/bootstrap` çağır ve `hasMore` doğru olduğu sürece `GET /sync/pull?after=<nextCursor>` ile devam et. Yerel veriler ve cursor aynı SQLite transaction'ında güncellenmelidir. `data.items` elemanları `cursor`, `entityId`, `entityType`, `version`, `deleted` ve `payload` içerir. `deleted: true` yerel silmeyi uygular. `invalid_cursor` alındığında yeni bir yerel kopya için bootstrap akışını kullan.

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

Push türleri `Category`, `Project`, `ProjectTask` ve `TimeEntry`. `TimerSession` pull üzerinden güncellenir. Batches en fazla 50 mutation içerir ve sırasıyla uygulanır. `data` dizisinde her değişiklik için `mutationId`, `applied`, `data`, `errorCode` ve `detail` bulunur. Kısmi başarı mümkündür. Başarılı mutation aynı kimlik ve gövdeyle güvenli biçimde tekrarlanabilir. Çakışma çözümünde son sürümü çekip kullanıcının değişikliğini yeni mutation kimliğiyle gönder. Create sürümü sıfırdır ve Delete payload almaz. Cihaz saati conflict sırası veya sunucu cursor'u belirlemez.

## Dağıtım

Docker image, .NET 10 runtime üzerinde ayrıcalıksız kullanıcıyla çalışır. Production PostgreSQL bağlantısını ve sırları hosting ortamına enjekte et. Managed PostgreSQL bağlantısında sağlayıcının TLS ayarlarını kullan. HTTPS proxy üzerinden dağıtımda yalnızca proxy IP adreslerini güvenilir olarak yapılandır. Health probe'larını dış TLS uç noktasına veya uygun iç port yapılandırmasına yönlendir.

Web instance'larını başlatmadan önce tek release job olarak aynı image'ı `--migrate` argümanıyla çalıştır. Normal API açılışı şema değişikliği yapmaz. Bu geliştirme sürümünün rollout öncesi açık işleri için [geliştirme durumuna](DEVELOPMENT_PROGRESS.md) bak.
