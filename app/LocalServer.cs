// Local HTTP + WebSocket server inside the app process (HttpListener, no child processes).
//  - serves the overlay pages from embedded resources
//  - broadcasts TikTok LIVE events on the websocket in the TikFinity Event API format:
//      {"event":"follow"|"gift"|"like"|"share"|"chat", "data":{...}}
//  - control API used by the app window: /api/status, /api/start, /api/stop, /api/test
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace AgentsiiLiveAlerts
{
    sealed class WsClient
    {
        public WebSocket Sock;
        public readonly SemaphoreSlim SendLock = new SemaphoreSlim(1, 1);
    }

    sealed class LocalServer
    {
        public const string Version = Program.Version;
        static readonly int[] Ports = { 21213, 21214, 21215, 21216, 18080 };
        const int PollOfflineMs = 15000;

        HttpListener listener;
        public int Port { get; private set; }

        readonly object sync = new object();
        readonly List<WsClient> clients = new List<WsClient>();
        readonly JavaScriptSerializer json = new JavaScriptSerializer();

        // status
        string state = "idle", username = "", message = "Ready", roomId = "";
        DateTime? since;
        readonly Dictionary<string, long> counts = new Dictionary<string, long> { { "follow", 0 }, { "gift", 0 }, { "like", 0 }, { "share", 0 }, { "chat", 0 } };

        int runId = 0;
        CancellationTokenSource runCts;
        public Action<string> Log = s => { };

        public void Start()
        {
            Exception last = null;
            foreach (int p in Ports)
            {
                var l = new HttpListener();
                l.Prefixes.Add("http://127.0.0.1:" + p + "/");
                try { l.Start(); listener = l; Port = p; break; }
                catch (Exception e) { last = e; try { l.Close(); } catch { } }
            }
            if (listener == null) throw new Exception("Could not open a local port (21213-21216, 18080). " + (last != null ? last.Message : ""));
            Task.Run(() => AcceptLoop());
        }

        public void Stop()
        {
            StopLive(true);
            try { if (listener != null) listener.Stop(); } catch { }
        }

        async Task AcceptLoop()
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
                catch { break; }
                var c = ctx;
                Task.Run(() => Handle(c));
            }
        }

        // ---------------- overlay resources ----------------
        static readonly Dictionary<string, string> Mime = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { ".html", "text/html; charset=utf-8" }, { ".css", "text/css; charset=utf-8" }, { ".js", "text/javascript; charset=utf-8" },
            { ".png", "image/png" }, { ".ico", "image/x-icon" }, { ".woff2", "font/woff2" }, { ".json", "application/json; charset=utf-8" },
            { ".svg", "image/svg+xml" }, { ".txt", "text/plain; charset=utf-8" },
        };

        static byte[] ReadOverlay(string rel)
        {
            string name = "ov/" + rel.TrimStart('/');
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            {
                if (s == null)
                {
                    // tolerate case differences
                    foreach (var n in Assembly.GetExecutingAssembly().GetManifestResourceNames())
                        if (string.Equals(n, name, StringComparison.OrdinalIgnoreCase))
                            using (Stream s2 = Assembly.GetExecutingAssembly().GetManifestResourceStream(n))
                                return ReadAll(s2);
                    return null;
                }
                return ReadAll(s);
            }
        }
        static byte[] ReadAll(Stream s)
        {
            var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }

        // ---------------- CORS / Private Network Access ----------------
        // The public https overlay pages (agentsii-live.saad-cloud-2026.workers.dev) connect to this
        // local server. Chromium's Private Network Access sends the header
        // "Access-Control-Request-Private-Network: true" and needs
        // "Access-Control-Allow-Private-Network: true" back (also on websocket upgrades).
        static void AddCors(HttpListenerContext ctx)
        {
            try
            {
                string origin = ctx.Request.Headers["Origin"];
                var h = ctx.Response.Headers;
                h["Access-Control-Allow-Origin"] = string.IsNullOrEmpty(origin) ? "*" : origin;
                h["Vary"] = "Origin";
                h["Access-Control-Allow-Private-Network"] = "true";
                h["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
                string reqHeaders = ctx.Request.Headers["Access-Control-Request-Headers"];
                h["Access-Control-Allow-Headers"] = string.IsNullOrEmpty(reqHeaders) ? "Content-Type" : reqHeaders;
            }
            catch { }
        }

        // ---------------- request handling ----------------
        async Task Handle(HttpListenerContext ctx)
        {
            try
            {
                AddCors(ctx);
                if (ctx.Request.HttpMethod == "OPTIONS")
                {
                    ctx.Response.StatusCode = 204;
                    ctx.Response.Close();
                    return;
                }
                if (ctx.Request.IsWebSocketRequest)
                {
                    await HandleWebSocket(ctx).ConfigureAwait(false);
                    return;
                }
                string p = Uri.UnescapeDataString(ctx.Request.Url.AbsolutePath);
                if (p.StartsWith("/api/")) { HandleApi(ctx, p); return; }
                if (p == "/" || p == "") p = "/index.html";
                if (Path.GetExtension(p).Length == 0) p += ".html";
                if (p.Contains("..")) { ctx.Response.StatusCode = 403; ctx.Response.Close(); return; }
                byte[] buf = ReadOverlay(p);
                if (buf == null) { WriteText(ctx, 404, "text/plain; charset=utf-8", "Not found"); return; }
                string mime;
                if (!Mime.TryGetValue(Path.GetExtension(p), out mime)) mime = "application/octet-stream";
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = mime;
                ctx.Response.Headers["Cache-Control"] = "no-cache";
                ctx.Response.ContentLength64 = buf.Length;
                ctx.Response.OutputStream.Write(buf, 0, buf.Length);
                ctx.Response.Close();
            }
            catch { try { ctx.Response.Abort(); } catch { } }
        }

        static void WriteText(HttpListenerContext ctx, int code, string mime, string s)
        {
            byte[] b = Encoding.UTF8.GetBytes(s);
            ctx.Response.StatusCode = code;
            ctx.Response.ContentType = mime;
            ctx.Response.ContentLength64 = b.Length;
            ctx.Response.OutputStream.Write(b, 0, b.Length);
            ctx.Response.Close();
        }

        Dictionary<string, object> ReadBody(HttpListenerRequest req)
        {
            try
            {
                using (var r = new StreamReader(req.InputStream, Encoding.UTF8))
                {
                    string b = r.ReadToEnd();
                    if (string.IsNullOrEmpty(b)) return new Dictionary<string, object>();
                    return json.Deserialize<Dictionary<string, object>>(b) ?? new Dictionary<string, object>();
                }
            }
            catch { return new Dictionary<string, object>(); }
        }

        static string BodyStr(Dictionary<string, object> d, string k)
        {
            object v;
            return d != null && d.TryGetValue(k, out v) && v != null ? Convert.ToString(v) : "";
        }

        void HandleApi(HttpListenerContext ctx, string p)
        {
            if (p == "/api/status") { Json(ctx, StatusJson()); return; }
            if (p == "/api/start" && ctx.Request.HttpMethod == "POST")
            {
                var body = ReadBody(ctx.Request);
                string err = StartLive(BodyStr(body, "username"));
                Json(ctx, err == null ? "{\"ok\":true}" : json.Serialize(new Dictionary<string, object> { { "ok", false }, { "error", err } }));
                return;
            }
            if (p == "/api/stop" && ctx.Request.HttpMethod == "POST") { StopLive(false); Json(ctx, "{\"ok\":true}"); return; }
            if (p == "/api/test" && ctx.Request.HttpMethod == "POST")
            {
                var body = ReadBody(ctx.Request);
                string t = BodyStr(body, "type");
                if (Array.IndexOf(new[] { "follow", "gift", "like", "share", "chat" }, t) < 0) t = "follow";
                string name = BodyStr(body, "name");
                InjectTest(t, name);
                Json(ctx, "{\"ok\":true}");
                return;
            }
            if (p == "/api/note")
            {
                if (ctx.Request.HttpMethod == "POST")
                {
                    var body = ReadBody(ctx.Request);
                    string text = BodyStr(body, "text");
                    string title = body.ContainsKey("title") ? BodyStr(body, "title") : noteTitle;
                    bool visible = noteVisible;
                    object v;
                    if (body.TryGetValue("visible", out v) && v != null)
                    {
                        string vs = Convert.ToString(v).ToLowerInvariant();
                        visible = vs == "true" || vs == "1";
                    }
                    SetNote(title, text, visible);
                }
                Json(ctx, NoteJson());
                return;
            }
            if (p == "/api/log")
            {
                ctx.Response.Headers["Cache-Control"] = "no-store";
                WriteText(ctx, 200, "text/plain; charset=utf-8", AppLog.RecentText());
                return;
            }
            WriteText(ctx, 404, "application/json; charset=utf-8", "{\"error\":\"not found\"}");
        }

        static void Json(HttpListenerContext ctx, string s)
        {
            ctx.Response.Headers["Cache-Control"] = "no-store";
            WriteText(ctx, 200, "application/json; charset=utf-8", s);
        }

        public string StatusJson()
        {
            lock (sync)
            {
                var d = new Dictionary<string, object>
                {
                    { "state", state }, { "username", username }, { "message", message }, { "roomId", roomId },
                    { "counts", new Dictionary<string, long>(counts) },
                    { "since", since.HasValue ? since.Value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ") : null },
                    { "version", Version },
                };
                lock (clients) d["overlayClients"] = clients.Count;
                d["port"] = Port;
                d["lastError"] = lastError;
                d["note"] = new Dictionary<string, object> { { "title", noteTitle }, { "text", noteText }, { "visible", noteVisible } };
                return json.Serialize(d);
            }
        }

        public void InjectTest(string t, string name)
        {
            var data = new Dictionary<string, object>
            {
                { "user", new Dictionary<string, object> { { "nickname", !string.IsNullOrEmpty(name) ? name : "Test User" }, { "uniqueId", "test" }, { "userId", "0" }, { "profilePictureUrl", "" } } }
            };
            if (t == "gift") { data["giftName"] = "Rose"; data["giftType"] = 1; data["repeatEnd"] = true; data["repeatCount"] = 3; data["diamondCount"] = 1; }
            if (t == "like") data["likeCount"] = 15;
            if (t == "chat") data["comment"] = "مرحباً من agentsii 👋";
            Broadcast(t, data);
        }

        // ---------------- websocket broadcast ----------------
        async Task HandleWebSocket(HttpListenerContext ctx)
        {
            WebSocketContext wsc = await ctx.AcceptWebSocketAsync(null).ConfigureAwait(false);
            var c = new WsClient { Sock = wsc.WebSocket };
            lock (clients) clients.Add(c);
            await SendTo(c, json.Serialize(new Dictionary<string, object> { { "event", "config" }, { "data", new Dictionary<string, object> { { "provider", "agentsii-live-alerts" }, { "version", Version } } } })).ConfigureAwait(false);
            await SendTo(c, NoteMessage()).ConfigureAwait(false);
            var buf = new byte[4096];
            try
            {
                while (c.Sock.State == WebSocketState.Open)
                {
                    var r = await c.Sock.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None).ConfigureAwait(false);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                }
            }
            catch { }
            lock (clients) clients.Remove(c);
            try { c.Sock.Dispose(); } catch { }
        }

        static async Task SendTo(WsClient c, string text)
        {
            byte[] b = Encoding.UTF8.GetBytes(text);
            await c.SendLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (c.Sock.State == WebSocketState.Open)
                    await c.Sock.SendAsync(new ArraySegment<byte>(b), WebSocketMessageType.Text, true, CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
            finally { c.SendLock.Release(); }
        }

        public void Broadcast(string ev, Dictionary<string, object> data)
        {
            string msg = json.Serialize(new Dictionary<string, object> { { "event", ev }, { "data", data } });
            lock (sync) { if (counts.ContainsKey(ev)) counts[ev]++; }
            WsClient[] snapshot;
            lock (clients) snapshot = clients.ToArray();
            foreach (var c in snapshot) { var cc = c; Task.Run(() => SendTo(cc, msg)); }
        }

        static Dictionary<string, object> UserDict(TikUser u)
        {
            return new Dictionary<string, object>
            {
                { "nickname", u.Nickname }, { "uniqueId", u.UniqueId }, { "userId", u.UserId }, { "profilePictureUrl", u.Avatar },
            };
        }

        void OnLiveEvent(LiveEvent e)
        {
            switch (e.Type)
            {
                case "chat": Broadcast("chat", new Dictionary<string, object> { { "user", UserDict(e.User) }, { "comment", e.Comment } }); break;
                case "follow": Broadcast("follow", new Dictionary<string, object> { { "user", UserDict(e.User) } }); break;
                case "share": Broadcast("share", new Dictionary<string, object> { { "user", UserDict(e.User) } }); break;
                case "like":
                    Broadcast("like", new Dictionary<string, object> { { "user", UserDict(e.User) }, { "likeCount", e.LikeCount > 0 ? e.LikeCount : 1 }, { "totalLikeCount", e.TotalLikes } });
                    break;
                case "gift":
                    {
                        bool combo = e.GiftType == 1;
                        bool streakOver = !combo || e.RepeatEnd == 1;
                        Broadcast("gift", new Dictionary<string, object>
                        {
                            { "user", UserDict(e.User) }, { "giftId", e.GiftId }, { "giftName", e.GiftName.Length > 0 ? e.GiftName : "Gift" },
                            { "giftType", combo ? 1 : e.GiftType }, { "repeatEnd", streakOver },
                            { "repeatCount", Math.Max(e.RepeatCount, 1) }, { "diamondCount", e.DiamondCount },
                        });
                        break;
                    }
                case "liveEnded": liveEnded = true; break;
            }
        }
        volatile bool liveEnded = false;
        volatile string lastError = null;

        // ---------------- on-stream text ("note") ----------------
        string noteTitle = "", noteText = "";
        bool noteVisible = false;

        public void SetNote(string title, string text, bool visible)
        {
            lock (sync)
            {
                noteTitle = title ?? "";
                noteText = text ?? "";
                noteVisible = visible;
            }
            string msg = NoteMessage();
            WsClient[] snapshot;
            lock (clients) snapshot = clients.ToArray();
            foreach (var c in snapshot) { var cc = c; Task.Run(() => SendTo(cc, msg)); }
            Log("on-stream text " + (visible ? "shown" : "hidden") + (visible && !string.IsNullOrEmpty(text) ? ": " + text : ""));
        }

        Dictionary<string, object> NoteDict()
        {
            lock (sync)
                return new Dictionary<string, object> { { "title", noteTitle }, { "text", noteText }, { "visible", noteVisible } };
        }
        string NoteMessage() { return json.Serialize(new Dictionary<string, object> { { "event", "note" }, { "data", NoteDict() } }); }
        public string NoteJson() { return json.Serialize(NoteDict()); }

        // ---------------- TikTok connection management ----------------
        void SetState(int myRun, string st, string msg)
        {
            lock (sync)
            {
                if (myRun != runId) return;
                state = st;
                if (msg != null) message = msg;
            }
        }

        public string StartLive(string user)
        {
            user = TikTokApi.NormalizeUsername(user);
            if (user.Length == 0) return "Enter a TikTok username";
            StopLive(true);
            int myRun; CancellationToken ct;
            lock (sync)
            {
                myRun = ++runId;
                runCts = new CancellationTokenSource();
                ct = runCts.Token;
                username = user;
                roomId = "";
                foreach (var k in new List<string>(counts.Keys)) counts[k] = 0;
                since = DateTime.UtcNow;
            }
            Task.Run(() => RunLoop(user, myRun, ct));
            return null;
        }

        public void StopLive(bool silent)
        {
            lock (sync)
            {
                runId++;
                if (runCts != null) { try { runCts.Cancel(); } catch { } runCts = null; }
                if (!silent) { state = "idle"; message = "Stopped"; }
            }
        }

        static async Task Sleep(int ms, CancellationToken ct)
        {
            try { await Task.Delay(ms, ct).ConfigureAwait(false); } catch { }
        }

        async Task RunLoop(string user, int myRun, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && myRun == runId)
            {
                string prev; lock (sync) prev = state;
                if (prev != "private") SetState(myRun, "connecting", "Connecting to @" + user + "...");
                RoomInfo info = null; string checkErr = null;
                try { info = await Task.Run(() => TikTokApi.CheckOnline(user, 15000)).ConfigureAwait(false); }
                catch (Exception e) { checkErr = e.Message; }
                if (checkErr != null)
                {
                    if (ct.IsCancellationRequested) return;
                    SetState(myRun, "reconnecting", "Could not connect (" + Short(checkErr) + "). Retrying...");
                    await Sleep(10000, ct).ConfigureAwait(false);
                    continue;
                }
                if (ct.IsCancellationRequested) return;
                if (info.State == RoomState.NotFound)
                {
                    SetState(myRun, "idle", "User @" + user + " was not found. Check the username.");
                    return;
                }
                if (info.State == RoomState.Offline)
                {
                    if (prev == "private") Log("the private/restricted LIVE ended");
                    SetState(myRun, "waiting", "@" + user + " is not live yet. Waiting... (checking every 15s)");
                    await Sleep(PollOfflineMs, ct).ConfigureAwait(false);
                    continue;
                }
                lock (sync) { if (myRun == runId) roomId = info.RoomId; }
                liveEnded = false;
                if (prev != "private") lastError = null;
                Log("room " + info.RoomId + " is live (@" + user + ")");

                // websocket sessions with reconnect
                string ttwid = null, ua = null;
                int attempt = 0; bool opened = false;
                int quickDrops = 0;
                const int MaxRetries = 20;
                while (!ct.IsCancellationRequested && myRun == runId && !liveEnded)
                {
                    string end = "failed";
                    bool restricted = false;
                    try
                    {
                        if (ttwid == null)
                        {
                            ua = TikTokApi.RandomUa();
                            ttwid = await Task.Run(() => TikTokApi.FetchTtwid(ua, 10000, ct)).ConfigureAwait(false);
                            Log("ttwid cookie obtained");
                        }
                    }
                    catch (Exception e) { Log("ttwid: " + e.Message); lastError = "ttwid: " + e.Message; }
                    DateTime started = DateTime.UtcNow;
                    if (ttwid != null && !ct.IsCancellationRequested)
                    {
                        var session = new TikTokSession { Log = Log };
                        session.OnEvent = OnLiveEvent;
                        session.OnOpen = () =>
                        {
                            opened = true;
                            SetState(myRun, "connected", "Connected to @" + user + "'s LIVE");
                        };
                        try
                        {
                            await session.RunAsync(info.RoomId, ttwid, ua, ct).ConfigureAwait(false);
                            end = (DateTime.UtcNow - started).TotalSeconds >= 30 ? "healthy" : "failed";
                            if (session.EndReason.Length > 0 && !ct.IsCancellationRequested) lastError = session.EndReason;
                        }
                        catch (RoomRestrictedException e)
                        {
                            restricted = true;
                            lastError = e.Message;
                        }
                        catch (DeviceBlockedException) { end = "blocked"; ttwid = null; lastError = "TikTok blocked this connection (DEVICE_BLOCKED)"; Log(lastError); }
                        catch (Exception e)
                        {
                            Log("session: " + e.Message); lastError = e.Message;
                            bool healthy = (DateTime.UtcNow - started).TotalSeconds >= 30;
                            end = healthy ? "healthy" : "failed";
                            if (!healthy) ttwid = null;
                        }
                        double secs = (DateTime.UtcNow - started).TotalSeconds;
                        if (!restricted && !session.EnteredRoom && secs < 15 && !ct.IsCancellationRequested)
                        {
                            quickDrops++;
                            if (quickDrops >= 2)
                            {
                                int code = await Task.Run(() => TikTokApi.RoomInfoStatus(info.RoomId, 10000)).ConfigureAwait(false);
                                Log("room/info status_code=" + code + " after " + quickDrops + " quick drops before entering the room");
                                if (code == 4003255) restricted = true;
                            }
                        }
                        else if (session.EnteredRoom) quickDrops = 0;
                    }
                    if (ct.IsCancellationRequested || myRun != runId || liveEnded) break;
                    if (restricted)
                    {
                        // Private / restricted LIVE: TikTok closes anonymous viewers right after they try to enter.
                        SetState(myRun, "private", "Your LIVE is private or restricted. Alerts need a public LIVE. Checking again every 30s...");
                        Log("LIVE is private/restricted: stopping the reconnect loop, re-checking every 30s");
                        await Sleep(30000, ct).ConfigureAwait(false);
                        break; // back to the outer loop: re-check the room (new public LIVE gets a new room id)
                    }
                    attempt = end == "healthy" ? 1 : attempt + 1;
                    if (attempt > MaxRetries) break;
                    int delay = end == "blocked" ? 2000 : Math.Min((int)Math.Pow(2, attempt) * 1000, 30000);
                    string why = string.IsNullOrEmpty(lastError) ? "" : " (" + Short(lastError) + ")";
                    if (opened) SetState(myRun, "reconnecting", "Connection lost, reconnecting (attempt " + attempt + ")" + why + "...");
                    else SetState(myRun, "reconnecting", "Could not connect" + why + ". Retrying...");
                    await Sleep(delay, ct).ConfigureAwait(false);
                }
                if (ct.IsCancellationRequested || myRun != runId) return;
                string cur; lock (sync) cur = state;
                if (cur == "private") continue;
                // stream ended or retry budget spent -> keep checking whether the user is live
                SetState(myRun, "waiting", "Disconnected from @" + user + ". Waiting for the LIVE...");
                await Sleep(PollOfflineMs, ct).ConfigureAwait(false);
            }
        }

        static string Short(string s) { s = s ?? ""; return s.Length > 120 ? s.Substring(0, 120) : s; }
    }
}
