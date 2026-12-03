using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

internal static class I18n
{
    public static readonly string[] Codes = new[] { "en", "tr", "de", "ru" };
    public static readonly string[] NativeNames = new[] { "English", "Türkçe", "Deutsch", "Русский" };

    private static string _lang;
    private static readonly Dictionary<string, Dictionary<string, string>> _tables = BuildTables();

    public static string Current
    {
        get
        {
            if (_lang == null) _lang = LoadSaved();
            return _lang;
        }
    }

    public static int CurrentIndex
    {
        get
        {
            var cur = Current;
            for (var i = 0; i < Codes.Length; i++)
                if (string.Equals(Codes[i], cur, StringComparison.OrdinalIgnoreCase))
                    return i;
            return 0;
        }
    }

    public static void SetLanguage(string code)
    {
        var norm = Normalize(code);
        if (string.Equals(_lang, norm, StringComparison.OrdinalIgnoreCase)) return;
        _lang = norm;
        Save(norm);
    }

    public static string T(string key)
    {
        if (string.IsNullOrEmpty(key)) return "";
        Dictionary<string, string> table;
        string val;
        if (_tables.TryGetValue(Current, out table) && table.TryGetValue(key, out val))
            return val;
        if (_tables.TryGetValue("en", out table) && table.TryGetValue(key, out val))
            return val;
        return key;
    }

    private static string Normalize(string code)
    {
        if (string.IsNullOrEmpty(code)) return "en";
        var c = code.Trim().ToLowerInvariant();
        for (var i = 0; i < Codes.Length; i++)
            if (Codes[i] == c) return c;
        return "en";
    }

    private static string ConfigPath()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(Path.Combine(appData, "intelbyte"), "lang.txt");
    }

    private static string LoadSaved()
    {
        try
        {
            var p = ConfigPath();
            if (File.Exists(p))
                return Normalize(File.ReadAllText(p, Encoding.UTF8));
        }
        catch { }
        return "en";
    }

    private static void Save(string code)
    {
        try
        {
            var p = ConfigPath();
            var dir = Path.GetDirectoryName(p);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(p, code, Encoding.UTF8);
        }
        catch { }
    }

    private static Dictionary<string, Dictionary<string, string>> BuildTables()
    {
        var en = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // Navigation & tabs
            { "nav.shield", "Shield" },
            { "nav.masks", "Masks" },
            { "nav.guard", "Guard" },
            { "nav.about", "About" },
            { "nav.settings", "Settings" },

            // Shield tab
            { "shield.on", "Protection on" },
            { "shield.off", "Protection off" },
            { "shield.is_off", "Protection is off" },
            { "shield.partly", "Partly protected" },
            { "shield.protected", "Protected" },
            { "shield.click_logo", "Click the logo to start hiding your info" },
            { "shield.click_start", "Click to start protecting." },
            { "shield.hiding_desc", "Your email, phone and names are hidden on stream and screen share" },
            { "shield.waiting", "Waiting for Discord or a browser to open…" },
            { "shield.connecting", "Connecting" },
            { "shield.one_moment", "One moment…" },
            { "shield.hidden_items", "Hidden items" },
            { "shield.stealer_guard", "Stealer Guard" },
            { "shield.stream_proof", "Stream proof" },
            { "shield.on_short", "On" },
            { "shield.off_short", "Off" },
            { "shield.armed", "Armed" },
            { "shield.internet_cut", "INTERNET CUT" },
            { "shield.restore_internet", "Restore internet" },
            { "shield.reopen_protected", "Reopen protected" },
            { "shield.open_unprot_sg", " is open without protection" },
            { "shield.open_unprot_pl", " are open without protection" },
            { "shield.not_masked_until", " is not masked until it is reopened with protection" },
            { "shield.and", " and " },

            // Masks tab
            { "masks.title", "Hidden items" },
            { "masks.placeholder", "Type an email, phone or text…" },
            { "masks.email", "Email" },
            { "masks.phone", "Phone" },
            { "masks.custom", "Custom" },
            { "masks.empty_title", "Nothing hidden yet" },
            { "masks.empty_sub", "Type it in the box above, or use Email / Phone / Custom" },
            { "masks.footer", "Click an item to see its real value. Only you can see this window." },
            { "masks.real_prefix", "Real: " },
            { "masks.shown_stream", "  ·  shown as this on stream" },

            // Stealer Guard tab
            { "guard.title", "Stealer Guard" },
            { "guard.subtitle", "Catches password and cookie stealers before your data leaves the PC" },
            { "guard.armed_badge", "ARMED  ·  " },
            { "guard.decoys_suffix", " DECOYS" },
            { "guard.off_badge", "Stealer trap off" },
            { "guard.decoys_title", "Decoy traps" },
            { "guard.decoys_desc", "Plants fake wallets and password files that only malware would open" },
            { "guard.kill_title", "Cut internet on detection" },
            { "guard.kill_desc", "Instantly disconnects Wi-Fi/Ethernet so nothing can be uploaded" },
            { "guard.strict_title", "Strict mode" },
            { "guard.strict_on_desc", "Reacts to the very first decoy touch (most sensitive)" },
            { "guard.strict_off_desc", "Reacts to untrusted programs or a 2nd decoy within 10s" },
            { "guard.setup_btn", "Set up Admin Guard" },
            { "guard.update_btn", "Update Admin Guard" },
            { "guard.test_btn", "Test alert" },
            { "guard.admin_ready", "Admin Guard ready" },
            { "guard.admin_needs", "Needs the one-time Admin Guard setup below" },
            { "guard.admin_outdated", "Click Update Admin Guard below to match this version" },

            // Settings tab
            { "settings.title", "Settings" },
            { "settings.startup_title", "Start with Windows" },
            { "settings.startup_desc", "Opens quietly in the tray when you log in" },
            { "settings.proof_title", "Stream proof" },
            { "settings.proof_desc", "Hides this IntelByte window from OBS, Discord and screen capture" },
            { "settings.lang_title", "Language" },
            { "settings.lang_desc", "Choose the display language for IntelByte" },
            { "settings.mask_ips_title", "Auto-mask IP addresses" },
            { "settings.mask_ips_desc", "Automatically replaces IPv4 addresses on screen with fake IPs" },
            { "settings.wl_title", "Trusted apps (Whitelist)" },
            { "settings.wl_desc", "Allow specific .exe files or folders to bypass Stealer Guard" },
            { "settings.wl_manage", "Manage" },
            { "masks.bulk", "Bulk" },
            { "bulk.title", "Bulk Add Masks" },
            { "bulk.heading", "Bulk add hidden items" },
            { "bulk.sub", "Paste one email, phone number, or text per line." },
            { "bulk.fake_label", "Show instead (optional — leave empty for random masks):" },
            { "bulk.add_all", "Add All" },
            { "wl.title", "Trusted Apps (Whitelist)" },
            { "wl.heading", "Trusted apps and folders" },
            { "wl.sub", "Stealer Guard will never flag or freeze these executables or folders." },
            { "wl.add_exe", "Add .exe…" },
            { "wl.add_folder", "Add Folder…" },
            { "wl.remove", "Remove" },
            { "wl.kicker", "TRUSTED APPS" },
            { "wl.empty", "No trusted apps added yet. Use Add .exe or Add Folder below." },
            { "bulk.kicker", "BULK ADD" },
            { "settings.theme_title", "Theme" },
            { "settings.theme_desc", "Pick a glass color theme (auto-saved)" },
            { "settings.opacity_title", "Background opacity" },
            { "settings.opacity_desc", "Adjust frosted glass transparency level" },

            // About tab
            { "about.subtitle", "Screen privacy  ·  version " },

            // Tray & AppWindow
            { "tray.open", "Open IntelByte" },
            { "tray.toggle", "Start / Stop protection" },
            { "tray.restore_net", "Restore Internet" },
            { "tray.quit", "Quit" },
            { "tray.tooltip", "IntelByte — screen privacy" },
            { "tray.bg_balloon", "Still protecting in the background. Right-click the tray icon to quit." },
            { "status.turning_on", "Turning on" },
            { "status.starting", "Starting…" },
            { "status.stopping", "Stopping…" },
            { "status.adding", "Adding…" },
            { "status.removing", "Removing…" },
            { "status.masking", "Masking email & phone on stream." },
            { "status.click_on", "Click ON to start protecting." },
            { "status.fail_start", "Could not start the shield. Close IntelByte and try ON again." },
            { "status.startup_on", "Opens to tray when Windows starts." },
            { "status.startup_off", "Won’t start with Windows." },
            { "status.guard_req", "Requesting one-time Admin permission…" },
            { "status.guard_ok", "Admin Guard installed & running (zero future UAC)." },
            { "status.guard_fail", "Admin Guard setup cancelled or not running." },
            { "status.net_restoring", "Restoring internet connection…" },
            { "status.net_fail", "Could not restore automatically — run IntelByte.exe restore-net as Admin." },
            { "status.reopening", "Reopening " },
            { "status.with_prot", " with protection…" },

            // InputPrompt
            { "prompt.add_mask", "ADD MASK" },
            { "prompt.show_instead", "SHOW INSTEAD" },
            { "prompt.hide_email", "Hide an email" },
            { "prompt.hide_phone", "Hide a phone number" },
            { "prompt.hide_custom", "Hide custom text" },
            { "prompt.desc_email", "This address never appears on stream or recordings." },
            { "prompt.desc_phone", "This number never appears on stream or recordings." },
            { "prompt.desc_custom", "A name, handle, or any text you want masked." },
            { "prompt.ph_custom", "a name, handle, or any text" },
            { "prompt.ph_fake", "leave empty for a random mask" },
            { "prompt.add", "Add" },
            { "prompt.cancel", "Cancel" },

            // AlertOverlay
            { "alert.window_title", "IntelByte Security Alert" },
            { "alert.title_sim", "Simulation Triggered" },
            { "alert.title_net", "Internet Disconnected" },
            { "alert.title_blocked", "Threat Blocked" },
            { "alert.target_label", "TARGET / TRAP" },
            { "alert.what_to_do", "WHAT TO DO NOW" },
            { "alert.default_reason", "Unauthorized access to a protected resource was blocked." },
            { "alert.unidentified", "Unidentified process" },
            { "alert.kill", "Kill Process" },
            { "alert.open_folder", "Open Folder" },
            { "alert.restore_net", "Restore Internet" },
            { "alert.dismiss", "Dismiss" },
        };

        var tr = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "nav.shield", "Kalkan" },
            { "nav.masks", "Maskeler" },
            { "nav.guard", "Koruma" },
            { "nav.about", "Hakkında" },
            { "nav.settings", "Ayarlar" },

            { "shield.on", "Koruma açık" },
            { "shield.off", "Koruma kapalı" },
            { "shield.is_off", "Koruma kapalı" },
            { "shield.partly", "Kısmen korumalı" },
            { "shield.protected", "Korumalı" },
            { "shield.click_logo", "Bilgilerini gizlemek için logoya tıkla" },
            { "shield.click_start", "Korumayı başlatmak için tıkla." },
            { "shield.hiding_desc", "E-posta, telefon ve isimlerin yayında ve ekran paylaşımında gizli" },
            { "shield.waiting", "Discord veya bir tarayıcının açılması bekleniyor…" },
            { "shield.connecting", "Bağlanıyor" },
            { "shield.one_moment", "Bir saniye…" },
            { "shield.hidden_items", "Gizli öğeler" },
            { "shield.stealer_guard", "Stealer Koruması" },
            { "shield.stream_proof", "Yayın gizliliği" },
            { "shield.on_short", "Açık" },
            { "shield.off_short", "Kapalı" },
            { "shield.armed", "Aktif" },
            { "shield.internet_cut", "İNTERNET KESİLDİ" },
            { "shield.restore_internet", "İnterneti aç" },
            { "shield.reopen_protected", "Korumalı aç" },
            { "shield.open_unprot_sg", " korumasız açık" },
            { "shield.open_unprot_pl", " korumasız açık" },
            { "shield.not_masked_until", " korumalı yeniden açılana kadar maskelenmez" },
            { "shield.and", " ve " },

            { "masks.title", "Gizli öğeler" },
            { "masks.placeholder", "E-posta, telefon veya metin yaz…" },
            { "masks.email", "E-posta" },
            { "masks.phone", "Telefon" },
            { "masks.custom", "Özel" },
            { "masks.empty_title", "Henüz gizli öğe yok" },
            { "masks.empty_sub", "Yukarıdaki kutuya yaz veya E-posta / Telefon / Özel kullan" },
            { "masks.footer", "Gerçek değeri görmek için bir öğeye tıkla. Bu pencereyi sadece sen görürsün." },
            { "masks.real_prefix", "Gerçek: " },
            { "masks.shown_stream", "  ·  yayında böyle görünür" },

            { "guard.title", "Stealer Koruması" },
            { "guard.subtitle", "Şifre ve çerez çalan zararlıları verin çıkmadan yakalar" },
            { "guard.armed_badge", "AKTİF  ·  " },
            { "guard.decoys_suffix", " TUZAK" },
            { "guard.off_badge", "Stealer tuzağı kapalı" },
            { "guard.decoys_title", "Yem tuzakları" },
            { "guard.decoys_desc", "Sadece zararlıların açacağı sahte cüzdan ve şifre dosyaları yerleştirir" },
            { "guard.kill_title", "Tespit anında interneti kes" },
            { "guard.kill_desc", "Hiçbir veri yüklenemesin diye Wi-Fi/Ethernet bağlantısını anında keser" },
            { "guard.strict_title", "Sıkı mod" },
            { "guard.strict_on_desc", "İlk tuzak temasında anında müdahale eder (en hassas)" },
            { "guard.strict_off_desc", "Güvenilmeyen programlara veya 10 sn içinde 2. tuzağa müdahale eder" },
            { "guard.setup_btn", "Yönetici Korumasını Kur" },
            { "guard.update_btn", "Yönetici Korumasını Güncelle" },
            { "guard.test_btn", "Uyarı testi" },
            { "guard.admin_ready", "Yönetici Koruması hazır" },
            { "guard.admin_needs", "Aşağıdan tek seferlik Yönetici Koruması kurulumu gerekir" },
            { "guard.admin_outdated", "Bu sürüme eşitlemek için Yönetici Korumasını Güncelle'ye tıkla" },

            { "settings.title", "Ayarlar" },
            { "settings.startup_title", "Windows ile başlat" },
            { "settings.startup_desc", "Oturum açtığında sistem tepsisinde sessizce başlar" },
            { "settings.proof_title", "Yayın gizliliği" },
            { "settings.proof_desc", "Bu IntelByte penceresini OBS, Discord ve ekran kaydından gizler" },
            { "settings.lang_title", "Dil" },
            { "settings.lang_desc", "IntelByte arayüz dilini seç" },
            { "settings.mask_ips_title", "IP adreslerini otomatik gizle" },
            { "settings.mask_ips_desc", "Ekrandaki IPv4 adreslerini otomatik olarak sahte IP ile değiştirir" },
            { "settings.wl_title", "Güvenli uygulamalar (Whitelist)" },
            { "settings.wl_desc", "Seçtiğin .exe veya klasörleri Stealer Koruması'ndan muaf tutar" },
            { "settings.wl_manage", "Yönet" },
            { "masks.bulk", "Toplu" },
            { "bulk.title", "Toplu Maske Ekle" },
            { "bulk.heading", "Toplu gizli öğe ekle" },
            { "bulk.sub", "Her satıra bir e-posta, telefon numarası veya metin yapıştır." },
            { "bulk.fake_label", "Yerine gösterilecek değer (isteğe bağlı — boş bırakırsan rastgele):" },
            { "bulk.add_all", "Hepsini Ekle" },
            { "wl.title", "Güvenli Uygulamalar (Whitelist)" },
            { "wl.heading", "Güvenli uygulamalar ve klasörler" },
            { "wl.sub", "Stealer Koruması bu .exe dosyalarını veya klasörleri asla engellemez." },
            { "wl.add_exe", ".exe Ekle…" },
            { "wl.add_folder", "Klasör Ekle…" },
            { "wl.remove", "Kaldır" },
            { "wl.kicker", "GÜVENLİ UYGULAMALAR" },
            { "wl.empty", "Henüz güvenli uygulama eklenmedi. Aşağıdan .exe veya klasör ekle." },
            { "bulk.kicker", "TOPLU EKLE" },
            { "settings.theme_title", "Tema" },
            { "settings.theme_desc", "Cam renk temasını seç (otomatik kaydedilir)" },
            { "settings.opacity_title", "Arka plan şeffaflığı" },
            { "settings.opacity_desc", "Cam arka planın opaklık seviyesini ayarla" },

            { "about.subtitle", "Ekran gizliliği  ·  sürüm " },

            { "tray.open", "IntelByte'ı Aç" },
            { "tray.toggle", "Korumayı Başlat / Durdur" },
            { "tray.restore_net", "İnterneti Aç" },
            { "tray.quit", "Çıkış" },
            { "tray.tooltip", "IntelByte — ekran gizliliği" },
            { "tray.bg_balloon", "Arka planda korumaya devam ediyor. Çıkmak için tepsi ikonuna sağ tıkla." },
            { "status.turning_on", "Açılıyor" },
            { "status.starting", "Başlatılıyor…" },
            { "status.stopping", "Durduruluyor…" },
            { "status.adding", "Ekleniyor…" },
            { "status.removing", "Kaldırılıyor…" },
            { "status.masking", "Yayında e-posta ve telefon gizleniyor." },
            { "status.click_on", "Korumayı başlatmak için logoya tıkla." },
            { "status.fail_start", "Kalkan başlatılamadı. IntelByte'ı kapatıp tekrar dene." },
            { "status.startup_on", "Windows başlarken tepside açılır." },
            { "status.startup_off", "Windows ile başlamayacak." },
            { "status.guard_req", "Tek seferlik yönetici izni isteniyor…" },
            { "status.guard_ok", "Yönetici Koruması kuruldu ve çalışıyor (artık UAC sormaz)." },
            { "status.guard_fail", "Yönetici Koruması kurulumu iptal edildi veya çalışmıyor." },
            { "status.net_restoring", "İnternet bağlantısı geri açılıyor…" },
            { "status.net_fail", "Otomatik açılamadı — IntelByte.exe restore-net komutunu yönetici olarak çalıştır." },
            { "status.reopening", "Yeniden açılıyor: " },
            { "status.with_prot", " (korumalı)…" },

            { "prompt.add_mask", "MASKE EKLE" },
            { "prompt.show_instead", "YERİNE GÖSTER" },
            { "prompt.hide_email", "E-posta gizle" },
            { "prompt.hide_phone", "Telefon numarası gizle" },
            { "prompt.hide_custom", "Özel metin gizle" },
            { "prompt.desc_email", "Bu adres yayında veya kayıtlarda asla görünmez." },
            { "prompt.desc_phone", "Bu numara yayında veya kayıtlarda asla görünmez." },
            { "prompt.desc_custom", "Gizlemek istediğin bir isim, kullanıcı adı veya metin." },
            { "prompt.ph_custom", "isim, kullanıcı adı veya metin" },
            { "prompt.ph_fake", "rastgele maske için boş bırak" },
            { "prompt.add", "Ekle" },
            { "prompt.cancel", "İptal" },

            { "alert.window_title", "IntelByte Güvenlik Uyarısı" },
            { "alert.title_sim", "Simülasyon Tetiklendi" },
            { "alert.title_net", "İnternet Kesildi" },
            { "alert.title_blocked", "Tehdit Engellendi" },
            { "alert.target_label", "HEDEF / TUZAK" },
            { "alert.what_to_do", "ŞİMDİ NE YAPMALISIN" },
            { "alert.default_reason", "Korunan bir kaynağa yetkisiz erişim engellendi." },
            { "alert.unidentified", "Tanımlanamayan süreç" },
            { "alert.kill", "Süreci Sonlandır" },
            { "alert.open_folder", "Klasörü Aç" },
            { "alert.restore_net", "İnterneti Aç" },
            { "alert.dismiss", "Kapat" },
        };

        var de = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "nav.shield", "Schutz" },
            { "nav.masks", "Masken" },
            { "nav.guard", "Wächter" },
            { "nav.about", "Info" },
            { "nav.settings", "Einstell." },

            { "shield.on", "Schutz aktiv" },
            { "shield.off", "Schutz aus" },
            { "shield.is_off", "Schutz ist aus" },
            { "shield.partly", "Teilweise geschützt" },
            { "shield.protected", "Geschützt" },
            { "shield.click_logo", "Klicke auf das Logo, um deine Daten zu verbergen" },
            { "shield.click_start", "Klicken zum Starten des Schutzes." },
            { "shield.hiding_desc", "E-Mail, Telefon und Namen sind im Stream und bei Bildschirmfreigabe verborgen" },
            { "shield.waiting", "Warte auf Discord oder einen Browser…" },
            { "shield.connecting", "Verbinde" },
            { "shield.one_moment", "Einen Moment…" },
            { "shield.hidden_items", "Verborgene Einträge" },
            { "shield.stealer_guard", "Stealer Guard" },
            { "shield.stream_proof", "Stream-Schutz" },
            { "shield.on_short", "An" },
            { "shield.off_short", "Aus" },
            { "shield.armed", "Aktiv" },
            { "shield.internet_cut", "INTERNET GETRENNT" },
            { "shield.restore_internet", "Internet öffnen" },
            { "shield.reopen_protected", "Geschützt öffnen" },
            { "shield.open_unprot_sg", " ist ungeschützt geöffnet" },
            { "shield.open_unprot_pl", " sind ungeschützt geöffnet" },
            { "shield.not_masked_until", " wird erst nach geschütztem Neustart maskiert" },
            { "shield.and", " und " },

            { "masks.title", "Verborgene Einträge" },
            { "masks.placeholder", "E-Mail, Telefon oder Text eingeben…" },
            { "masks.email", "E-Mail" },
            { "masks.phone", "Telefon" },
            { "masks.custom", "Eigener" },
            { "masks.empty_title", "Noch nichts verborgen" },
            { "masks.empty_sub", "Oben eingeben oder E-Mail / Telefon / Eigener nutzen" },
            { "masks.footer", "Eintrag anklicken, um den echten Wert zu sehen. Nur du siehst dieses Fenster." },
            { "masks.real_prefix", "Echt: " },
            { "masks.shown_stream", "  ·  wird im Stream so angezeigt" },

            { "guard.title", "Stealer Guard" },
            { "guard.subtitle", "Stoppt Passwort- und Cookie-Stealer, bevor Daten den PC verlassen" },
            { "guard.armed_badge", "AKTIV  ·  " },
            { "guard.decoys_suffix", " FALLEN" },
            { "guard.off_badge", "Stealer-Falle aus" },
            { "guard.decoys_title", "Köder-Fallen" },
            { "guard.decoys_desc", "Legt gefälschte Wallets und Passwortdateien an, die nur Malware öffnet" },
            { "guard.kill_title", "Internet bei Fund trennen" },
            { "guard.kill_desc", "Trennt WLAN/LAN sofort, damit keine Daten hochgeladen werden können" },
            { "guard.strict_title", "Strenger Modus" },
            { "guard.strict_on_desc", "Reagiert beim allerersten Köder-Zugriff (empfindlichster Modus)" },
            { "guard.strict_off_desc", "Reagiert bei unbekannten Programmen oder 2. Köder innerhalb von 10s" },
            { "guard.setup_btn", "Admin Guard einrichten" },
            { "guard.update_btn", "Admin Guard aktualisieren" },
            { "guard.test_btn", "Test-Alarm" },
            { "guard.admin_ready", "Admin Guard bereit" },
            { "guard.admin_needs", "Einmalige Admin Guard-Einrichtung unten erforderlich" },
            { "guard.admin_outdated", "Unten auf Admin Guard aktualisieren klicken" },

            { "settings.title", "Einstellungen" },
            { "settings.startup_title", "Mit Windows starten" },
            { "settings.startup_desc", "Startet beim Anmelden leise im Infobereich" },
            { "settings.proof_title", "Stream-Schutz" },
            { "settings.proof_desc", "Verbirgt dieses IntelByte-Fenster vor OBS, Discord und Bildschirmaufnahmen" },
            { "settings.lang_title", "Sprache" },
            { "settings.lang_desc", "Anzeigesprache für IntelByte auswählen" },
            { "settings.mask_ips_title", "IP-Adressen automatisch verbergen" },
            { "settings.mask_ips_desc", "Ersetzt IPv4-Adressen auf dem Bildschirm automatisch durch Fake-IPs" },
            { "settings.wl_title", "Vertrauenswürdige Apps (Whitelist)" },
            { "settings.wl_desc", "Bestimmte .exe-Dateien oder Ordner vom Stealer Guard ausnehmen" },
            { "settings.wl_manage", "Verwalten" },
            { "masks.bulk", "Stapel" },
            { "bulk.title", "Masken gesammelt hinzufügen" },
            { "bulk.heading", "Mehrere Einträge hinzufügen" },
            { "bulk.sub", "Eine E-Mail, Telefonnummer oder Text pro Zeile einfügen." },
            { "bulk.fake_label", "Stattdessen anzeigen (optional — leer für Zufallsmasken):" },
            { "bulk.add_all", "Alle hinzufügen" },
            { "wl.title", "Vertrauenswürdige Apps (Whitelist)" },
            { "wl.heading", "Vertrauenswürdige Apps und Ordner" },
            { "wl.sub", "Stealer Guard wird diese Programme oder Ordner niemals blockieren." },
            { "wl.add_exe", ".exe wählen…" },
            { "wl.add_folder", "Ordner wählen…" },
            { "wl.remove", "Entfernen" },
            { "wl.kicker", "VERTRAUENSWÜRDIGE APPS" },
            { "wl.empty", "Noch keine vertrauenswürdigen Apps. Unten .exe oder Ordner wählen." },
            { "bulk.kicker", "STAPEL-IMPORT" },
            { "settings.theme_title", "Design" },
            { "settings.theme_desc", "Glas-Farbthema wählen (automatisch gespeichert)" },
            { "settings.opacity_title", "Hintergrund-Deckkraft" },
            { "settings.opacity_desc", "Transparenz des Milchglas-Hintergrunds anpassen" },

            { "about.subtitle", "Bildschirmschutz  ·  Version " },

            { "tray.open", "IntelByte öffnen" },
            { "tray.toggle", "Schutz starten / stoppen" },
            { "tray.restore_net", "Internet wiederherstellen" },
            { "tray.quit", "Beenden" },
            { "tray.tooltip", "IntelByte — Bildschirmschutz" },
            { "tray.bg_balloon", "Schützt weiter im Hintergrund. Rechtsklick auf das Tray-Symbol zum Beenden." },
            { "status.turning_on", "Wird aktiviert" },
            { "status.starting", "Startet…" },
            { "status.stopping", "Stoppt…" },
            { "status.adding", "Hinzufügen…" },
            { "status.removing", "Entfernen…" },
            { "status.masking", "E-Mail & Telefon werden im Stream maskiert." },
            { "status.click_on", "Klicke zum Starten des Schutzes." },
            { "status.fail_start", "Schutz konnte nicht gestartet werden. IntelByte schließen und erneut versuchen." },
            { "status.startup_on", "Startet im Tray mit Windows." },
            { "status.startup_off", "Startet nicht mit Windows." },
            { "status.guard_req", "Einmalige Admin-Berechtigung wird angefordert…" },
            { "status.guard_ok", "Admin Guard installiert und aktiv (keine weiteren UAC-Abfragen)." },
            { "status.guard_fail", "Admin Guard-Einrichtung abgebrochen oder nicht aktiv." },
            { "status.net_restoring", "Internetverbindung wird wiederhergestellt…" },
            { "status.net_fail", "Konnte nicht automatisch wiederherstellen — IntelByte.exe restore-net als Admin ausführen." },
            { "status.reopening", "Öffne neu: " },
            { "status.with_prot", " (geschützt)…" },

            { "prompt.add_mask", "MASKE HINZUFÜGEN" },
            { "prompt.show_instead", "STATTDESSEN ANZEIGEN" },
            { "prompt.hide_email", "E-Mail verbergen" },
            { "prompt.hide_phone", "Telefonnummer verbergen" },
            { "prompt.hide_custom", "Eigenen Text verbergen" },
            { "prompt.desc_email", "Diese Adresse erscheint nie im Stream oder in Aufnahmen." },
            { "prompt.desc_phone", "Diese Nummer erscheint nie im Stream oder in Aufnahmen." },
            { "prompt.desc_custom", "Ein Name, Benutzername oder beliebiger Text." },
            { "prompt.ph_custom", "Name, Benutzername oder Text" },
            { "prompt.ph_fake", "leer lassen für Zufallsmaske" },
            { "prompt.add", "Hinzufügen" },
            { "prompt.cancel", "Abbrechen" },

            { "alert.window_title", "IntelByte Sicherheitswarnung" },
            { "alert.title_sim", "Simulation ausgelöst" },
            { "alert.title_net", "Internet getrennt" },
            { "alert.title_blocked", "Bedrohung blockiert" },
            { "alert.target_label", "ZIEL / FALLE" },
            { "alert.what_to_do", "WAS JETZT ZU TUN IST" },
            { "alert.default_reason", "Unbefugter Zugriff auf eine geschützte Ressource wurde blockiert." },
            { "alert.unidentified", "Unbekannter Prozess" },
            { "alert.kill", "Prozess beenden" },
            { "alert.open_folder", "Ordner öffnen" },
            { "alert.restore_net", "Internet öffnen" },
            { "alert.dismiss", "Schließen" },
        };

        var ru = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "nav.shield", "Щит" },
            { "nav.masks", "Маски" },
            { "nav.guard", "Защита" },
            { "nav.about", "О прогр." },
            { "nav.settings", "Настр." },

            { "shield.on", "Защита включена" },
            { "shield.off", "Защита выключена" },
            { "shield.is_off", "Защита выключена" },
            { "shield.partly", "Частичная защита" },
            { "shield.protected", "Защищено" },
            { "shield.click_logo", "Нажмите на логотип, чтобы скрыть данные" },
            { "shield.click_start", "Нажмите, чтобы включить защиту." },
            { "shield.hiding_desc", "Почта, телефон и имена скрыты на стриме и при демонстрации экрана" },
            { "shield.waiting", "Ожидание запуска Discord или браузера…" },
            { "shield.connecting", "Подключение" },
            { "shield.one_moment", "Секунду…" },
            { "shield.hidden_items", "Скрытые данные" },
            { "shield.stealer_guard", "Анти-стилер" },
            { "shield.stream_proof", "Скрыть окно" },
            { "shield.on_short", "Вкл" },
            { "shield.off_short", "Выкл" },
            { "shield.armed", "Активна" },
            { "shield.internet_cut", "ИНТЕРНЕТ ОТКЛЮЧЁН" },
            { "shield.restore_internet", "Вернуть сеть" },
            { "shield.reopen_protected", "Открыть с защитой" },
            { "shield.open_unprot_sg", " открыт без защиты" },
            { "shield.open_unprot_pl", " открыты без защиты" },
            { "shield.not_masked_until", " не маскируется до перезапуска с защитой" },
            { "shield.and", " и " },

            { "masks.title", "Скрытые данные" },
            { "masks.placeholder", "Введите почту, телефон или текст…" },
            { "masks.email", "Почта" },
            { "masks.phone", "Телефон" },
            { "masks.custom", "Текст" },
            { "masks.empty_title", "Пока ничего не скрыто" },
            { "masks.empty_sub", "Введите выше или используйте Почта / Телефон / Текст" },
            { "masks.footer", "Нажмите на элемент, чтобы увидеть оригинал. Это окно видите только вы." },
            { "masks.real_prefix", "Оригинал: " },
            { "masks.shown_stream", "  ·  так видно на стриме" },

            { "guard.title", "Анти-стилер" },
            { "guard.subtitle", "Останавливает стилеры паролей и cookie до отправки данных с ПК" },
            { "guard.armed_badge", "АКТИВНА  ·  " },
            { "guard.decoys_suffix", " ЛОВУШЕК" },
            { "guard.off_badge", "Ловушки выключены" },
            { "guard.decoys_title", "Файлы-ловушки" },
            { "guard.decoys_desc", "Создаёт фальшивые кошельки и базы паролей, которые открывает только вирус" },
            { "guard.kill_title", "Отключать сеть при тревоге" },
            { "guard.kill_desc", "Мгновенно отключает Wi-Fi/Ethernet, чтобы данные не ушли в сеть" },
            { "guard.strict_title", "Строгий режим" },
            { "guard.strict_on_desc", "Реагирует на первое же касание ловушки (максимальная чувствительность)" },
            { "guard.strict_off_desc", "Реагирует на неизвестные программы или 2-ю ловушку за 10 сек" },
            { "guard.setup_btn", "Настроить Admin Guard" },
            { "guard.update_btn", "Обновить Admin Guard" },
            { "guard.test_btn", "Тест" },
            { "guard.admin_ready", "Admin Guard готов" },
            { "guard.admin_needs", "Требуется разовая настройка Admin Guard ниже" },
            { "guard.admin_outdated", "Нажмите «Обновить Admin Guard» ниже для этой версии" },

            { "settings.title", "Настройки" },
            { "settings.startup_title", "Запуск с Windows" },
            { "settings.startup_desc", "Тихо запускается в трее при входе в систему" },
            { "settings.proof_title", "Скрыть от захвата" },
            { "settings.proof_desc", "Скрывает окно IntelByte от OBS, Discord и записи экрана" },
            { "settings.lang_title", "Язык" },
            { "settings.lang_desc", "Выберите язык интерфейса IntelByte" },
            { "settings.mask_ips_title", "Авто-скрытие IP-адресов" },
            { "settings.mask_ips_desc", "Автоматически заменяет IPv4-адреса на экране на фальшивые IP" },
            { "settings.wl_title", "Доверенные приложения (Whitelist)" },
            { "settings.wl_desc", "Разрешить выбранным .exe или папкам обходить Анти-стилер" },
            { "settings.wl_manage", "Настроить" },
            { "masks.bulk", "Пакетно" },
            { "bulk.title", "Пакетное добавление масок" },
            { "bulk.heading", "Добавить сразу несколько" },
            { "bulk.sub", "Вставьте по одному адресу, телефону или тексту на строку." },
            { "bulk.fake_label", "Показывать вместо (необязательно — пусто для случайной маски):" },
            { "bulk.add_all", "Добавить все" },
            { "wl.title", "Доверенные приложения (Whitelist)" },
            { "wl.heading", "Доверенные приложения и папки" },
            { "wl.sub", "Анти-стилер никогда не заблокирует эти программы или папки." },
            { "wl.add_exe", "Добавить .exe…" },
            { "wl.add_folder", "Добавить папку…" },
            { "wl.remove", "Удалить" },
            { "wl.kicker", "ДОВЕРЕННЫЕ ПРИЛОЖЕНИЯ" },
            { "wl.empty", "Список пуст. Добавьте .exe или папку кнопками ниже." },
            { "bulk.kicker", "ПАКЕТНОЕ ДОБАВЛЕНИЕ" },
            { "settings.theme_title", "Тема" },
            { "settings.theme_desc", "Выберите цветовую тему стекла (сохраняется автоматически)" },
            { "settings.opacity_title", "Прозрачность фона" },
            { "settings.opacity_desc", "Настройте плотность матового стекла" },

            { "about.subtitle", "Приватность экрана  ·  версия " },

            { "tray.open", "Открыть IntelByte" },
            { "tray.toggle", "Вкл / Выкл защиту" },
            { "tray.restore_net", "Вернуть интернет" },
            { "tray.quit", "Выход" },
            { "tray.tooltip", "IntelByte — приватность экрана" },
            { "tray.bg_balloon", "Защита работает в фоне. ПКМ по значку в трее для выхода." },
            { "status.turning_on", "Включение" },
            { "status.starting", "Запуск…" },
            { "status.stopping", "Остановка…" },
            { "status.adding", "Добавление…" },
            { "status.removing", "Удаление…" },
            { "status.masking", "Почта и телефон скрываются на стриме." },
            { "status.click_on", "Нажмите на логотип, чтобы включить защиту." },
            { "status.fail_start", "Не удалось запустить щит. Закройте IntelByte и попробуйте снова." },
            { "status.startup_on", "Запускается в трее вместе с Windows." },
            { "status.startup_off", "Не будет запускаться с Windows." },
            { "status.guard_req", "Запрос разовых прав администратора…" },
            { "status.guard_ok", "Admin Guard установлен и работает (без будущих запросов UAC)." },
            { "status.guard_fail", "Настройка Admin Guard отменена или служба не запущена." },
            { "status.net_restoring", "Восстановление подключения к интернету…" },
            { "status.net_fail", "Не удалось восстановить автоматически — запустите IntelByte.exe restore-net от имени администратора." },
            { "status.reopening", "Перезапуск: " },
            { "status.with_prot", " (с защитой)…" },

            { "prompt.add_mask", "ДОБАВИТЬ МАСКУ" },
            { "prompt.show_instead", "ПОКАЗЫВАТЬ ВМЕСТО" },
            { "prompt.hide_email", "Скрыть почту" },
            { "prompt.hide_phone", "Скрыть телефон" },
            { "prompt.hide_custom", "Скрыть свой текст" },
            { "prompt.desc_email", "Этот адрес никогда не появится на стриме и записях." },
            { "prompt.desc_phone", "Этот номер никогда не появится на стриме и записях." },
            { "prompt.desc_custom", "Имя, никнейм или любой текст для маскировки." },
            { "prompt.ph_custom", "имя, никнейм или текст" },
            { "prompt.ph_fake", "оставьте пустым для случайной маски" },
            { "prompt.add", "Добавить" },
            { "prompt.cancel", "Отмена" },

            { "alert.window_title", "Предупреждение IntelByte" },
            { "alert.title_sim", "Симуляция сработала" },
            { "alert.title_net", "Интернет отключён" },
            { "alert.title_blocked", "Угроза заблокирована" },
            { "alert.target_label", "ЦЕЛЬ / ЛОВУШКА" },
            { "alert.what_to_do", "ЧТО ДЕЛАТЬ СЕЙЧАС" },
            { "alert.default_reason", "Несанкционированный доступ к защищённому ресурсу заблокирован." },
            { "alert.unidentified", "Неизвестный процесс" },
            { "alert.kill", "Завершить процесс" },
            { "alert.open_folder", "Открыть папку" },
            { "alert.restore_net", "Вернуть сеть" },
            { "alert.dismiss", "Закрыть" },
        };

        var all = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        all["en"] = en;
        all["tr"] = tr;
        all["de"] = de;
        all["ru"] = ru;
        return all;
    }
}
