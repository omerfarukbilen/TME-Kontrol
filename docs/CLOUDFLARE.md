# Cloudflare tüneli (cloudflared)

TME-Kontrol, host bilgisayardaki yerel bir adresi (ör. `http://127.0.0.1:<port>`) Cloudflare'in resmi
`cloudflared` aracıyla geçici bir genel `https://` adresine açabilir. Tüneli host bilgisayarın sahibi uygulamadan
kendisi açar ve kapatır. Adresi bilmek tek başına erişim vermez: bağlanan kişinin yine parolayı bilmesi ve
host tarafında onay alması gerekir.

Kod: `src/Tme.Core/Cloudflare/`.

## Kurulum

Uygulama `cloudflared`'ı **kendisi indirmez ve kurmaz**. `CloudflaredLocator` şu sırayla arar:

1. uygulama klasörü (`cloudflared.exe`)
2. `%LOCALAPPDATA%\TME-Kontrol\cloudflared.exe`
3. `PATH`

Bulunamazsa durum `missing` olur. `installHint` alanı Türkçe açıklamayı, `installUrl` alanı ise resmi indirme
sayfasını verir: https://github.com/cloudflare/cloudflared/releases/latest. Bu sayfadan
`cloudflared-windows-amd64.exe` dosyasını indirin, adını `cloudflared.exe` yapın ve yukarıdaki klasörlerden birine koyun.

## Kullanım

```csharp
using var cf = new CloudflaredManager();
cf.StateChanged += (_, s) => /* UI güncelle: cf.State, cf.PublicUrl, cf.LastError */;

// Hızlı tünel (hesap gerekmez)
string? url = await cf.StartAsync(localPort: 5050);   // https://<ad>.trycloudflare.com ya da null
if (url is null && cf.State == CloudflaredState.Missing) { /* cf.Location.InstallHint / InstallUrl göster */ }

await cf.StopAsync();
```

Durumlar: `Stopped`, `Starting`, `Running`, `Missing`, `Error`.

- Hızlı tünelde çalıştırılan komut: `cloudflared tunnel --url http://127.0.0.1:<port> --no-autoupdate`. Komut gizli
  pencerede başlatılır ve adres çıktıdan ayrıştırılır.
- Süreç beklenmedik şekilde kapanırsa en çok 3 kez yeniden denenir. Bekleme süresi her denemede ikiye katlanır
  (2, 4, 8 sn). Haklar tükenirse durum `Error` olur.
- `StopAsync` ya da `Dispose` süreci alt süreçleriyle birlikte sonlandırır. Ayrıca her süreç
  `KILL_ON_JOB_CLOSE` ile bir Windows Job Object'e atanır. Böylece uygulama çökse bile cloudflared yetim kalmaz.

### Kalıcı tünel (isteğe bağlı)

Kullanıcı kendi Cloudflare hesabında bir tünel oluşturur. Yönlendirmeyi (genel ad → `http://127.0.0.1:<port>`)
Cloudflare panelinde tanımlar, oradan aldığı token'ı ve sabit genel adresi uygulamaya girer:

```csharp
string? url = await cf.StartWithTokenAsync(token, "https://uzak.ornekalanadi.com");
```

- Çalıştırılan komut: `cloudflared tunnel --no-autoupdate run`. Token komut satırına konmaz,
  `TUNNEL_TOKEN` ortam değişkeniyle verilir. Böylece süreç listesinde ya da komut satırı gösteriminde görünmez.
- `PublicUrl` kullanıcının girdiği adrestir. Durum, cloudflared "Registered tunnel connection" yazınca `Running` olur.
- Token ayarlarda düz metin saklanmaz: `SecretProtector.Protect(token)` / `Unprotect(...)` kullanılır
  (Windows DPAPI, CurrentUser kapsamı).

## Uygulamada kullanım (bağlantı bağlantısı)

1. **Kontrol edilecek bilgisayarın sahibi** "Bu Bilgisayar" sayfasında, kimlik kartının altındaki
   "Uzaktan bağlantı bağlantısı" bölümünde **Bağlantı bağlantısı oluştur**'a basar.
2. Uygulama yalnız `127.0.0.1`'de bir WebSocket dinleyici açar ve cloudflared'ı ona yönlendirir. Birkaç saniye içinde
   `https://<ad>.trycloudflare.com` adresi görünür; **Kopyala** ile alınır. Açık olduğu sürece pencerenin en üstünde
   kapatılamayan "Genel bağlantı açık" göstergesi durur.
3. Sahibi adresi karşı tarafa **kendisi** iletir (uygulama hiçbir yere göndermez).
4. Karşı taraf "Bağlan" ekranındaki kutuya adresi yapıştırır (yol otomatik "Tünel" olur) ve parolayı girer.
5. Host'ta yine onay penceresi çıkar ("Yol: Tünel"); izin verilirse "Bu bilgisayar uzaktan kontrol ediliyor" bandı görünür.
6. İş bitince **Kapat**: cloudflared ve dinleyici kapanır, tünel üzerinden açık oturumlar kopar.

Paylaşım varsayılan kapalıdır ve her uygulama açılışında kapalı başlar; uygulama kapanınca kendiliğinden kapanır.
"Bağlantılara açık" kapalıyken paylaşım açılamaz. cloudflared bulunamazsa bölüm kurulum ipucunu ve resmi indirme
bağlantısını gösterir ("Bağlantıyı kopyala"); kurduktan sonra "Tekrar dene".

**Kalıcı tünel:** Bölümdeki "Gelişmiş · kalıcı tünel" altına token ve genel adres girilir. Cloudflare panelinde
genel adı `http://127.0.0.1:47811` adresine yönlendirin (port `config.json → TunnelLocalPort`). Token yalnız şifreli
(`TunnelTokenProtected`) saklanır, arayüze geri gösterilmez; "Kaldır" ile silinir. Komutlar: docs/UI-API.md §7.

## Davet (ters bağlantı) — karşı tarafta cloudflared gerekmez

"Bağlantı bağlantısı"nda tüneli kontrol EDİLEN bilgisayar açar. Davette ise tersi: tüneli kontrol EDEN taraf açar,
kontrol edilen bilgisayara yalnız **TME Destek** verilir (tek klasör, self-contained; cloudflared ya da kurulum yok).

1. Kontrol eden "Bağlan" ekranında **Davet oluştur**'a basar. Uygulama yalnız `127.0.0.1`'de bir rendezvous WebSocket
   dinleyicisi ve cloudflared hızlı tüneli açar, `https://<ad>.trycloudflare.com/r/<kod>` adresini üretir. Adres, tünel adı
   genel DNS'te (1.1.1.1 DoH) çözülene dek gösterilmez; yoksa çok erken deneyen bilgisayar "ad yok" yanıtını Windows DNS
   önbelleğinde dakikalarca tutar.
2. Kontrol eden adresi karşı tarafa kendisi iletir. Karşı taraf TME Destek'te yapıştırıp **Bağlan**'a basar; bağlantıyı
   dışarı doğru kendisi kurar (`wss://…/r/<kod>`, port açmaz). PIN/parola sorulmaz: el sıkışmanın gizli girdisi davet
   kodudur (iki taraf da bilir).
3. Karşı tarafta yalnız onay penceresi çıkar (ekran, klavye/fare, ağ köprüsü, USB/seri izinleri).
   Onaylanınca oturum açılır; karşı tarafta kapatılamaz "Bu bilgisayar uzaktan kontrol ediliyor" bandı ve
   **Bağlantıyı kes** düğmesi durur.
4. Oturum bitince (iki taraftan biri keserse), davet iptal edilince, el sıkışma başarısızsa, reddedilirse ya da 15 dk içinde
   bağlanılmazsa tünel ve dinleyici kapanır; kod geçersizleşir. Kod tek kullanımlıktır; yanlış kodlu istek 404 alır,
   20 yanlış denemede davet iptal edilir.

Roller taşıma yönünden bağımsızdır: bağlantıyı Destek çevirse de el sıkışmada Destek **Host**'tur (onay + izin
onda), kontrol eden **Controller**'dır. Destek kendi başına (otomatik/gizli) bağlanmaz. Doğrudan IP / relay / LAN ve
"bağlantı bağlantısı" yollarında parola zorunluluğu aynen sürer. Not: kod adresin yolunda olduğundan tünel sağlayıcısı
onu görebilir; bu yolda korumayı onay penceresi + tek kullanımlık/süreli kod sağlar. Ayrıntı: docs/UI-API.md §8.

Dağıtım: `dotnet publish src/Tme.Destek -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o dist/TME-Destek`
→ `dist/TME-Destek/` (`TME-Destek.exe` + `wwwroot/`) ve `dist/TME-Destek.zip`. WebView2 çalışma zamanı Windows 11'de
hazırdır; yoksa uygulama açılışta Türkçe yönlendirme gösterir, kendisi kurmaz.

## Kısıtlar

- **Hızlı tünel adresi her başlatmada değişir.** Yeniden deneme sonrası da değişir. Karşı tarafa her seferinde yeni
  adresi iletmek gerekir. Sabit adres için kalıcı tünel kullanın.
- Hızlı tünel (trycloudflare.com) deneme ve geliştirme amaçlıdır. Çalışma süresi ya da bant genişliği garantisi
  yoktur, Cloudflare bu hizmeti değiştirebilir ya da kapatabilir.
- Kullanım Cloudflare'in kullanım şartlarına (Terms of Service) tabidir. Sorumluluk tüneli açan kullanıcıdadır.
- Trafik Cloudflare'in sunucularından geçtiği için doğrudan LAN bağlantısına göre gecikme artar.
  Ekran akışında bu fark hissedilebilir.
- Testler gerçek cloudflared çalıştırmaz. Süreç `IProcessLauncher` ile soyutlanır, testlerde sahte süreç kullanılır.

## Güvenlik notu

- Tünel, yerel portu internete açar. Yalnız ihtiyaç olduğunda açın, iş bitince kapatın.
- Erişim için parola ve host onayı yine zorunludur. Adres bir sır sayılmamalıdır.
- Uçtan uca şifreleme uygulamanın kendi güvenli kanalıyla sağlanır. Cloudflare'in TLS'i ek bir katmandır.
- Token hiçbir zaman log'a ya da stdout'a yazılmaz, `LastError` ve `OutputLine` içinde `***` ile maskelenir.
  Token sızarsa Cloudflare panelinden tüneli silin ya da token'ı yenileyin.
