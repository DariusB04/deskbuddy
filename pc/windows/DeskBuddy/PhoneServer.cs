using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DeskBuddy;

/// Telefonul sau tableta ca ecran (2.10.0): un server HTTP mic în rețeaua locală, pe portul 4214.
///   GET /?k=<cod>          panoul (phone/index.html, resursă în exe); codul vine din QR-ul din aplicație
///   GET /events?k=<cod>    starea la 1 s (Server-Sent Events), aceeași ca /api/state
///   GET /manifest.webmanifest?k=<cod>, /icon-*.png   ca să meargă „Add to Home Screen” (Android, iOS)
/// Fără cod corect nu primește nimeni date (oricine din rețea ar putea deschide pagina). TcpListener, nu HttpListener:
/// pe Windows HttpListener pe alt IP decât localhost cere drepturi de admin (urlacl).
/// Comun pentru Windows și Linux.
sealed class PhoneServer : IDisposable
{
    public const int Port = 4214;

    readonly Func<JsonObject> snapshot;
    readonly Func<string> token;
    TcpListener? listener;
    CancellationTokenSource? cts;
    int clients;

    public PhoneServer(Func<JsonObject> snapshot, Func<string> token) { this.snapshot = snapshot; this.token = token; }

    public bool Running => listener != null;
    public string? Error { get; private set; }
    /// telefoane / tablete conectate acum (pagina deschisă)
    public int Clients => Volatile.Read(ref clients);

    public void Start()
    {
        if (listener != null) return;
        try
        {
            var l = new TcpListener(IPAddress.Any, Port);
            l.Start();
            listener = l;
            cts = new CancellationTokenSource();
            Error = null;
            _ = AcceptLoop(l, cts.Token);
            Diag.Log($"telefon: server pornit pe {Port}");
        }
        catch (SocketException e)
        {
            Error = e.SocketErrorCode == SocketError.AddressAlreadyInUse
                ? L.T($"Portul {Port} e ocupat de alt program.", $"Port {Port} is used by another program.")
                : e.Message;
            Diag.Log("telefon: " + e.Message);
        }
    }

    public void Stop()
    {
        cts?.Cancel();
        try { listener?.Stop(); } catch (SocketException) { }
        listener = null;
    }

    public void Dispose() => Stop();

    /// adresele de deschis pe telefon (prima = rețeaua cu router, de obicei WiFi-ul de acasă)
    public IEnumerable<string> Urls() => TrayApp.LocalIps().Select(ip => $"http://{ip}:{Port}/?k={token()}");

    public static string NewToken()
    {
        const string abc = "abcdefghjkmnpqrstuvwxyz23456789";
        return string.Concat(Enumerable.Range(0, 10).Select(_ => abc[System.Security.Cryptography.RandomNumberGenerator.GetInt32(abc.Length)]));
    }

    async Task AcceptLoop(TcpListener l, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await l.AcceptTcpClientAsync(ct); }
            catch (Exception) { return; }
            _ = Task.Run(() => Handle(c, ct));
        }
    }

    async Task Handle(TcpClient c, CancellationToken ct)
    {
        using (c)
        {
            try
            {
                c.NoDelay = true;
                var s = c.GetStream();
                string? line = await ReadHead(s, ct);
                if (line == null) return;
                var parts = line.Split(' ');
                if (parts.Length < 2 || parts[0] != "GET") { await Send(s, 405, "text/plain", "GET only"u8.ToArray(), ct); return; }
                string target = parts[1];
                int q = target.IndexOf('?');
                string path = q < 0 ? target : target[..q];
                string k = q < 0 ? "" : Query(target[(q + 1)..], "k");
                bool ok = k.Length > 0 && k == token();

                switch (path)
                {
                    case "/":
                    case "/index.html":
                        await Send(s, 200, "text/html; charset=utf-8", Resource("index.html") ?? "missing"u8.ToArray(), ct);
                        break;
                    case "/manifest.webmanifest":
                        await Send(s, 200, "application/manifest+json", Manifest(ok ? k : ""), ct);
                        break;
                    case "/icon-192.png":
                    case "/icon-512.png":
                    case "/apple-touch-icon.png":
                        if (Resource(path[1..]) is { } png) await Send(s, 200, "image/png", png, ct, cache: true);
                        else await Send(s, 404, "text/plain", "404"u8.ToArray(), ct);
                        break;
                    case "/api/state":
                        if (!ok) { await Send(s, 403, "application/json", "{\"err\":\"cod\"}"u8.ToArray(), ct); break; }
                        await Send(s, 200, "application/json", Encoding.UTF8.GetBytes(snapshot().ToJsonString()), ct);
                        break;
                    case "/events":
                        if (!ok) { await Send(s, 403, "text/plain", "cod"u8.ToArray(), ct); break; }
                        await Events(s, ct);
                        break;
                    default:
                        await Send(s, 404, "text/plain", "404"u8.ToArray(), ct);
                        break;
                }
            }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        }
    }

    async Task Events(NetworkStream s, CancellationToken ct)
    {
        var head = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-cache\r\nConnection: keep-alive\r\nX-Accel-Buffering: no\r\n\r\n";
        await s.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
        Interlocked.Increment(ref clients);
        try
        {
            await s.WriteAsync("retry: 2000\n\n"u8.ToArray(), ct);
            while (!ct.IsCancellationRequested)
            {
                var b = Encoding.UTF8.GetBytes("data: " + snapshot().ToJsonString() + "\n\n");
                await s.WriteAsync(b, ct);
                await Task.Delay(1000, ct);
            }
        }
        finally { Interlocked.Decrement(ref clients); }
    }

    static async Task<string?> ReadHead(NetworkStream s, CancellationToken ct)
    {
        using var to = CancellationTokenSource.CreateLinkedTokenSource(ct);
        to.CancelAfter(5000);
        var buf = new byte[8192];
        int n = 0;
        while (n < buf.Length)
        {
            int r = await s.ReadAsync(buf.AsMemory(n), to.Token);
            if (r == 0) return null;
            n += r;
            string so = Encoding.ASCII.GetString(buf, 0, n);
            if (so.Contains("\r\n\r\n")) return so[..so.IndexOf("\r\n", StringComparison.Ordinal)];
        }
        return null;
    }

    static async Task Send(NetworkStream s, int code, string type, byte[] body, CancellationToken ct, bool cache = false)
    {
        string reason = code switch { 200 => "OK", 403 => "Forbidden", 404 => "Not Found", _ => "Method Not Allowed" };
        string head = $"HTTP/1.1 {code} {reason}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\n" +
                      (cache ? "Cache-Control: max-age=86400\r\n" : "Cache-Control: no-store\r\n") +
                      "X-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n";
        await s.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
        await s.WriteAsync(body, ct);
    }

    static string Query(string qs, string key)
    {
        foreach (var kv in qs.Split('&'))
        {
            int e = kv.IndexOf('=');
            if (e > 0 && kv[..e] == key) return Uri.UnescapeDataString(kv[(e + 1)..]);
        }
        return "";
    }

    static byte[] Manifest(string k) => Encoding.UTF8.GetBytes(new JsonObject
    {
        ["name"] = "DeskBuddy",
        ["short_name"] = "DeskBuddy",
        ["start_url"] = k.Length > 0 ? "/?k=" + k : "/",
        ["display"] = "standalone",
        ["background_color"] = "#0d1117",
        ["theme_color"] = "#0d1117",
        ["icons"] = new JsonArray(
            new JsonObject { ["src"] = "/icon-192.png", ["sizes"] = "192x192", ["type"] = "image/png" },
            new JsonObject { ["src"] = "/icon-512.png", ["sizes"] = "512x512", ["type"] = "image/png" }),
    }.ToJsonString());

    static readonly Dictionary<string, byte[]?> resCache = [];
    static byte[]? Resource(string name)
    {
        lock (resCache)
        {
            if (resCache.TryGetValue(name, out var b)) return b;
            using var st = Assembly.GetExecutingAssembly().GetManifestResourceStream("phone/" + name);
            if (st != null) { using var ms = new MemoryStream(); st.CopyTo(ms); b = ms.ToArray(); }
            resCache[name] = b;
            return b;
        }
    }
}

/// ce face Claude Code acum (din pachetele "ce" / "cu" care trec prin aplicație spre placă), pentru panoul de pe telefon
sealed class ClaudeTracker
{
    sealed class Session { public string St = "idle"; public string Tool = ""; public long Since; public long Last; }
    readonly Dictionary<string, Session> sessions = [];
    double? h, w;
    long? hr, wr;
    string model = "";
    long usageAt;

    public void Feed(byte[] data)
    {
        if (data.Length < 8 || data[0] != '{') return;
        try
        {
            using var d = JsonDocument.Parse(data);
            var r = d.RootElement;
            if (!r.TryGetProperty("t", out var t) || t.ValueKind != JsonValueKind.String) return;
            long now = Environment.TickCount64;
            lock (sessions)
            {
                switch (t.GetString())
                {
                    case "ce":
                    {
                        string id = r.TryGetProperty("s", out var s) ? s.GetString() ?? "" : "";
                        string e = r.TryGetProperty("e", out var ev) ? ev.GetString() ?? "" : "";
                        if (e == "end") { sessions.Remove(id); break; }
                        if (!sessions.TryGetValue(id, out var x)) sessions[id] = x = new Session { Since = now };
                        string st = e switch { "prompt" or "tool" or "post" => "work", "notify" => "wait", "stop" => "done", "fail" => "err", _ => x.St };
                        if (st != x.St) { x.Since = now; x.St = st; }
                        if (e == "tool" && r.TryGetProperty("tool", out var tl)) x.Tool = tl.GetString() ?? "";
                        if (e is "prompt" or "stop") x.Tool = "";
                        x.Last = now;
                        break;
                    }
                    case "cu":
                        if (r.TryGetProperty("h", out var hh) && hh.ValueKind == JsonValueKind.Number) h = hh.GetDouble();
                        if (r.TryGetProperty("w", out var ww) && ww.ValueKind == JsonValueKind.Number) w = ww.GetDouble();
                        if (r.TryGetProperty("hr", out var a) && a.ValueKind == JsonValueKind.Number) hr = a.GetInt64();
                        if (r.TryGetProperty("wr", out var b) && b.ValueKind == JsonValueKind.Number) wr = b.GetInt64();
                        if (r.TryGetProperty("m", out var m) && m.ValueKind == JsonValueKind.String && m.GetString() is { Length: > 0 } ms) model = ms;
                        usageAt = now;
                        break;
                }
            }
        }
        catch (JsonException) { }
    }

    /// null = Claude n-a dat semn de viață de o oră
    public JsonObject? Json()
    {
        long now = Environment.TickCount64;
        lock (sessions)
        {
            foreach (var k in sessions.Where(kv => now - kv.Value.Last > 3_600_000).Select(kv => kv.Key).ToList()) sessions.Remove(k);
            if (sessions.Count == 0 && (usageAt == 0 || now - usageAt > 3_600_000)) return null;
            static int Rank(string s) => s switch { "wait" => 5, "work" => 4, "err" => 3, "done" => 2, _ => 1 };
            var top = sessions.Values.OrderByDescending(x => Rank(x.St)).ThenByDescending(x => x.Last).FirstOrDefault();
            var o = new JsonObject
            {
                ["st"] = top?.St ?? "idle",
                ["n"] = sessions.Count,
                ["work"] = sessions.Values.Count(x => x.St == "work"),
            };
            if (top != null) { o["tool"] = top.Tool; o["for"] = (now - top.Since) / 1000; }
            if (h is double hv) o["h"] = Math.Round(hv, 1);
            if (w is double wv) o["w"] = Math.Round(wv, 1);
            if (hr is long a) o["hr"] = a;
            if (wr is long b) o["wr"] = b;
            if (model.Length > 0) o["m"] = model;
            return o;
        }
    }
}

/// vremea pentru panoul de pe telefon: locația după IP (ip-api.com, o dată), apoi Open-Meteo la 15 minute
sealed class PhoneWeather
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    (double Lat, double Lon, string City)? loc;
    long at = -1_000_000;
    bool busy;
    public JsonObject? Current { get; private set; }

    public void Tick()
    {
        long now = Environment.TickCount64;
        if (busy || now - at < (Current == null ? 120_000 : 900_000)) return;
        at = now;
        busy = true;
        _ = Task.Run(async () =>
        {
            try
            {
                if (loc == null)
                {
                    var j = JsonNode.Parse(await Http.GetStringAsync("http://ip-api.com/json/?fields=status,lat,lon,city"));
                    if ((string?)j?["status"] == "success") loc = ((double)j!["lat"]!, (double)j["lon"]!, (string?)j["city"] ?? "");
                }
                if (loc is not { } l) return;
                string url = FormattableString.Invariant($"https://api.open-meteo.com/v1/forecast?latitude={l.Lat:0.0000}&longitude={l.Lon:0.0000}") +
                             "&current=temperature_2m,apparent_temperature,weather_code,is_day&daily=temperature_2m_max,temperature_2m_min&timezone=auto&forecast_days=1";
                var w = JsonNode.Parse(await Http.GetStringAsync(url));
                if (w?["current"] is not JsonNode c) return;
                Current = new JsonObject
                {
                    ["city"] = l.City,
                    ["t"] = (double?)c["temperature_2m"],
                    ["feel"] = (double?)c["apparent_temperature"],
                    ["code"] = (int?)c["weather_code"],
                    ["day"] = (int?)c["is_day"] == 1,
                    ["min"] = (double?)w["daily"]?["temperature_2m_min"]?[0],
                    ["max"] = (double?)w["daily"]?["temperature_2m_max"]?[0],
                };
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or FormatException) { }
            finally { busy = false; }
        });
    }
}

static class Qr
{
    /// codul QR ca PNG (pixelsPerModule pixeli pe pătrățel), alb-negru, cu margine
    public static byte[] Png(string text, int pixelsPerModule = 8)
    {
        using var gen = new QRCoder.QRCodeGenerator();
        using var data = gen.CreateQrCode(text, QRCoder.QRCodeGenerator.ECCLevel.M);
        return new QRCoder.PngByteQRCode(data).GetGraphic(pixelsPerModule);
    }
}

/// textele comune pentru pagina Telefon și setup (Windows și Linux)
static class PhoneTexts
{
    public static (DisplayMode Mode, string Title, string Text)[] Modes =>
    [
        (DisplayMode.Board, L.T("Placa DeskBuddy", "The DeskBuddy board"), L.T("Ecranul mic cu ESP32, pe USB sau WiFi.", "The small ESP32 screen, over USB or WiFi.")),
        (DisplayMode.Phone, L.T("Telefon sau tabletă", "Phone or tablet"), L.T("Android, iPhone sau iPad: scanezi un cod QR și vezi datele în browser.", "Android, iPhone or iPad: scan a QR code, see the data in the browser.")),
        (DisplayMode.Both, L.T("Amândouă", "Both"), L.T("Placa și telefonul în același timp.", "The board and the phone at the same time.")),
    ];

    public static string HowTo => L.T(
        "Telefonul trebuie să fie în aceeași rețea WiFi cu PC-ul. Pe ecranul principal: Android (Chrome) → meniul ⋮ → „Adaugă pe ecranul de pornire”; iPhone / iPad (Safari) → Partajează → „Adaugă pe ecranul principal”. Pe tabletă, pune oprirea ecranului pe „niciodată”.",
        "The phone must be on the same WiFi network as the PC. To keep it on the home screen: Android (Chrome) → ⋮ menu → “Add to Home screen”; iPhone / iPad (Safari) → Share → “Add to Home Screen”. On a tablet, set the screen timeout to “never”.");

    public static string Firewall => OperatingSystem.IsWindows()
        ? L.T("Dacă telefonul nu se conectează: Windows a întrebat la prima pornire dacă DeskBuddy are voie în rețea; trebuie să fie permis pentru rețelele private, iar rețeaua de acasă să fie „Privată” în Setări → Rețea.",
              "If the phone can't connect: Windows asked on the first start whether DeskBuddy may use the network; it must be allowed on private networks, and your home network must be “Private” in Settings → Network.")
        : L.T($"Dacă telefonul nu se conectează și ai firewall pornit, deschide portul TCP {PhoneServer.Port} (ex. sudo ufw allow {PhoneServer.Port}/tcp sau firewall-cmd --add-port={PhoneServer.Port}/tcp).",
              $"If the phone can't connect and you have a firewall, open TCP port {PhoneServer.Port} (e.g. sudo ufw allow {PhoneServer.Port}/tcp or firewall-cmd --add-port={PhoneServer.Port}/tcp).");

    public static string Status(TrayApp app) =>
        app.Settings.Display == DisplayMode.Board ? L.T("Oprit: datele merg doar la placă.", "Off: the data goes only to the board.")
        : app.Phone.Error is { } e ? L.T("Eroare: ", "Error: ") + e
        : !app.Phone.Running ? L.T("Pornește...", "Starting...")
        : app.Phone.Clients switch
        {
            0 => L.T("Pornit. Niciun telefon conectat acum.", "Running. No phone connected right now."),
            1 => L.T("Pornit. Un telefon conectat.", "Running. One phone connected."),
            int n => L.T($"Pornit. {n} telefoane conectate.", $"Running. {n} phones connected."),
        };

}
