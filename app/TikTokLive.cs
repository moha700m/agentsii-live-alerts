// Public TikTok LIVE webcast connection by username, ported to plain C# from the open-source
// piratetok-live-js connector (0BSD license, https://github.com/PirateTok/live-js).
// No sign server, no API key, no login: it reads the same public websocket the TikTok website uses.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace AgentsiiLiveAlerts
{
    enum RoomState { Live, Offline, NotFound }

    sealed class RoomInfo
    {
        public RoomState State;
        public string RoomId = "";
    }

    sealed class TikUser
    {
        public string Nickname = "", UniqueId = "", UserId = "", Avatar = "";
    }

    sealed class LiveEvent
    {
        public string Type;      // chat | gift | like | follow | share | liveEnded
        public TikUser User = new TikUser();
        public string Comment = "";
        public long LikeCount, TotalLikes;
        public long GiftId, GiftType, RepeatCount, RepeatEnd, DiamondCount;
        public string GiftName = "";
    }

    sealed class DeviceBlockedException : Exception { public DeviceBlockedException() : base("DEVICE_BLOCKED") { } }
    sealed class HandshakeException : Exception { public HandshakeException(string m) : base(m) { } }

    static class TikTokApi
    {
        static readonly string[] UserAgents =
        {
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/132.0.0.0 Safari/537.36",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:138.0) Gecko/20100101 Firefox/138.0",
            "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36",
        };
        static readonly Random Rng = new Random();
        public static string RandomUa() { lock (Rng) return UserAgents[Rng.Next(UserAgents.Length)]; }

        public static string NormalizeUsername(string s)
        {
            s = (s ?? "").Trim();
            var m = Regex.Match(s, @"tiktok\.com/@([^/?#\s]+)", RegexOptions.IgnoreCase);
            if (m.Success) s = m.Groups[1].Value;
            return s.TrimStart('@').Trim();
        }

        // GET https://www.tiktok.com/api-live/user/room/?aid=1988&sourceType=54&uniqueId=<user>
        public static RoomInfo CheckOnline(string username, int timeoutMs)
        {
            string clean = NormalizeUsername(username);
            string url = "https://www.tiktok.com/api-live/user/room/?aid=1988&app_name=tiktok_web&device_platform=web_pc" +
                         "&app_language=en&browser_language=en-US&region=US&user_is_login=false&sourceType=54&staleTime=600000" +
                         "&uniqueId=" + Uri.EscapeDataString(clean);
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = RandomUa();
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.Accept = "application/json, text/plain, */*";
            int httpStatus = 0; string body;
            try
            {
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var r = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                { httpStatus = (int)resp.StatusCode; body = r.ReadToEnd(); }
            }
            catch (WebException we)
            {
                var hr = we.Response as HttpWebResponse;
                if (hr == null) throw;
                httpStatus = (int)hr.StatusCode;
                using (var r = new StreamReader(hr.GetResponseStream(), Encoding.UTF8)) body = r.ReadToEnd();
            }
            if (httpStatus == 403 || httpStatus == 429) throw new Exception("TikTok blocked the request (HTTP " + httpStatus + ")");
            Dictionary<string, object> result;
            try { result = new JavaScriptSerializer { MaxJsonLength = 50 * 1024 * 1024 }.Deserialize<Dictionary<string, object>>(body); }
            catch { throw new Exception("TikTok returned an unexpected response (HTTP " + httpStatus + ")"); }
            long statusCode = GetLong(result, "statusCode");
            if (statusCode == 19881007) return new RoomInfo { State = RoomState.NotFound };
            if (statusCode != 0) throw new Exception("TikTok API error " + statusCode);
            var data = GetDict(result, "data");
            var user = GetDict(data, "user");
            var liveRoom = GetDict(data, "liveRoom");
            string roomId = GetStr(user, "roomId");
            if (roomId.Length == 0 || roomId == "0") return new RoomInfo { State = RoomState.Offline };
            long liveStatus = GetLong(liveRoom, "status");
            long userStatus = GetLong(user, "status");
            if (liveStatus != 2 && userStatus != 2) return new RoomInfo { State = RoomState.Offline };
            return new RoomInfo { State = RoomState.Live, RoomId = roomId };
        }

        // .NET Framework's JavaScriptSerializer returns nested objects as Dictionary<string, object>.
        static Dictionary<string, object> GetDict(Dictionary<string, object> d, string k)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v)) return v as Dictionary<string, object>;
            return null;
        }
        static string GetStr(Dictionary<string, object> d, string k)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null) return Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture);
            return "";
        }
        static long GetLong(Dictionary<string, object> d, string k)
        {
            long r;
            return long.TryParse(GetStr(d, k), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out r) ? r : 0;
        }

        // GET https://webcast.tiktok.com/webcast/room/info/?aid=1988&room_id=<id>
        // Returns TikTok's status_code: 0 = room data available, 4003110 = age-restricted,
        // 4003255 = room data withheld (seen for a private LIVE). -1 = request failed.
        public static int RoomInfoStatus(string roomId, int timeoutMs)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create("https://webcast.tiktok.com/webcast/room/info/?aid=1988&room_id=" + Uri.EscapeDataString(roomId));
                req.UserAgent = RandomUa();
                req.Referer = "https://www.tiktok.com/";
                req.Timeout = timeoutMs;
                string body;
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var r = new StreamReader(resp.GetResponseStream(), Encoding.UTF8)) body = r.ReadToEnd();
                var d = new JavaScriptSerializer { MaxJsonLength = 50 * 1024 * 1024 }.Deserialize<Dictionary<string, object>>(body);
                return (int)GetLong(d, "status_code");
            }
            catch { return -1; }
        }

        // Anonymous ttwid cookie from tiktok.com (only set on some anonymous GETs -> retry).
        public static string FetchTtwid(string ua, int timeoutMs, CancellationToken ct)
        {
            Exception last = null;
            // www.tiktok.com/ sometimes answers with a WAF challenge page and no cookie;
            // /live and /explore normally set ttwid, so rotate through them.
            string[] urls = { "https://www.tiktok.com/live", "https://www.tiktok.com/", "https://www.tiktok.com/explore" };
            for (int attempt = 1; attempt <= 9; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                var req = (HttpWebRequest)WebRequest.Create(urls[(attempt - 1) % urls.Length]);
                req.UserAgent = ua;
                req.Timeout = timeoutMs;
                req.AllowAutoRedirect = false;
                try
                {
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    {
                        string t = ExtractTtwid(resp);
                        if (t != null) return t;
                        last = new Exception("ttwid: no ttwid cookie in response (status " + (int)resp.StatusCode + ")");
                    }
                }
                catch (WebException we)
                {
                    var hr = we.Response as HttpWebResponse;
                    if (hr != null)
                    {
                        using (hr)
                        {
                            string t = ExtractTtwid(hr);
                            if (t != null) return t;
                            last = new Exception("ttwid: no ttwid cookie in response (status " + (int)hr.StatusCode + ")");
                        }
                    }
                    else throw;
                }
                if (attempt < 9) ct.WaitHandle.WaitOne(500);
            }
            throw last ?? new Exception("ttwid: failed");
        }

        static string ExtractTtwid(HttpWebResponse resp)
        {
            string[] cookies = resp.Headers.GetValues("Set-Cookie");
            if (cookies == null) return null;
            foreach (var c in cookies)
            {
                var m = Regex.Match(c, @"(?:^|,\s*)ttwid=([^;,\s]+)");
                if (m.Success && m.Groups[1].Value.Length > 0) return m.Groups[1].Value;
            }
            return null;
        }

        public static string BuildWssUrl(string roomId)
        {
            double lastRtt;
            lock (Rng) lastRtt = 100 + Rng.NextDouble() * 100;
            var p = new List<string>
            {
                "version_code=180800", "device_platform=web", "cookie_enabled=true", "screen_width=1920", "screen_height=1080",
                "browser_language=en-US", "browser_platform=Win32", "browser_name=Mozilla", "browser_version=5.0%20(Windows)",
                "browser_online=true", "tz_name=UTC", "app_name=tiktok_web", "sup_ws_ds_opt=1", "update_version_code=2.0.0",
                "compress=gzip", "webcast_language=en", "ws_direct=1", "aid=1988", "live_id=12", "app_language=en",
                "client_enter=1", "room_id=" + Uri.EscapeDataString(roomId), "identity=audience", "history_comment_count=6",
                "last_rtt=" + lastRtt.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture),
                "heartbeat_duration=10000", "resp_content_type=protobuf", "did_rule=3",
            };
            return "wss://webcast-ws.tiktok.com/webcast/im/ws_proxy/ws_reuse_supplement/?" + string.Join("&", p.ToArray());
        }

        // ---- outgoing frames ----
        static byte[] PushFrame(ulong? logId, string payloadType, byte[] payload)
        {
            var ms = new MemoryStream();
            if (logId.HasValue) Pb.WriteVarintField(ms, 2, logId.Value);
            Pb.WriteStringField(ms, 6, "pb");
            Pb.WriteStringField(ms, 7, payloadType);
            if (payload != null) Pb.WriteBytesField(ms, 8, payload);
            return ms.ToArray();
        }
        static ulong ParseRoom(string roomId) { ulong v; return ulong.TryParse(roomId, out v) ? v : 0; }

        public static byte[] Heartbeat(string roomId)
        {
            var hb = new MemoryStream();
            Pb.WriteVarintField(hb, 1, ParseRoom(roomId));
            return PushFrame(null, "hb", hb.ToArray());
        }
        public static byte[] EnterRoom(string roomId)
        {
            var e = new MemoryStream();
            Pb.WriteVarintField(e, 1, ParseRoom(roomId));
            Pb.WriteVarintField(e, 4, 12);
            Pb.WriteStringField(e, 5, "audience");
            Pb.WriteStringField(e, 9, "0");
            return PushFrame(null, "im_enter_room", e.ToArray());
        }
        public static byte[] Ack(ulong logId, byte[] internalExt)
        {
            return PushFrame(logId, "ack", internalExt);
        }

        public static byte[] GunzipIfNeeded(byte[] d)
        {
            if (d.Length >= 2 && d[0] == 0x1f && d[1] == 0x8b)
            {
                using (var src = new MemoryStream(d))
                using (var gz = new GZipStream(src, CompressionMode.Decompress))
                using (var outp = new MemoryStream())
                { gz.CopyTo(outp); return outp.ToArray(); }
            }
            return d;
        }
    }

    // Decodes TikTok webcast messages into LiveEvents.
    static class TikTokDecoder
    {
        static TikUser ParseUser(byte[] b)
        {
            var u = new TikUser();
            string idStr = "";
            foreach (var f in Pb.Parse(b))
            {
                switch (f.Number)
                {
                    case 1: u.UserId = Pb.Long(f).ToString(); break;
                    case 3: u.Nickname = Pb.Str(f); break;
                    case 9:
                        if (f.Bytes != null)
                            foreach (var im in Pb.Parse(f.Bytes))
                                if (im.Number == 1 && u.Avatar.Length == 0) u.Avatar = Pb.Str(im);
                        break;
                    case 38: u.UniqueId = Pb.Str(f); break;
                    case 1028: idStr = Pb.Str(f); break;
                }
            }
            if ((u.UserId.Length == 0 || u.UserId == "0") && idStr.Length > 0) u.UserId = idStr;
            return u;
        }

        public static List<LiveEvent> DecodeMessage(string method, byte[] payload)
        {
            var list = new List<LiveEvent>();
            try
            {
                switch (method)
                {
                    case "WebcastChatMessage":
                        {
                            var e = new LiveEvent { Type = "chat" };
                            foreach (var f in Pb.Parse(payload))
                            {
                                if (f.Number == 2 && f.Bytes != null) e.User = ParseUser(f.Bytes);
                                else if (f.Number == 3) e.Comment = Pb.Str(f);
                            }
                            list.Add(e);
                            break;
                        }
                    case "WebcastGiftMessage":
                        {
                            var e = new LiveEvent { Type = "gift" };
                            foreach (var f in Pb.Parse(payload))
                            {
                                switch (f.Number)
                                {
                                    case 2: e.GiftId = Pb.Long(f); break;
                                    case 5: e.RepeatCount = Pb.Long(f); break;
                                    case 7: if (f.Bytes != null) e.User = ParseUser(f.Bytes); break;
                                    case 9: e.RepeatEnd = Pb.Long(f); break;
                                    case 15:
                                        if (f.Bytes != null)
                                            foreach (var g in Pb.Parse(f.Bytes))
                                            {
                                                if (g.Number == 11) e.GiftType = Pb.Long(g);
                                                else if (g.Number == 12) e.DiamondCount = Pb.Long(g);
                                                else if (g.Number == 16) e.GiftName = Pb.Str(g);
                                            }
                                        break;
                                }
                            }
                            list.Add(e);
                            break;
                        }
                    case "WebcastLikeMessage":
                        {
                            var e = new LiveEvent { Type = "like" };
                            foreach (var f in Pb.Parse(payload))
                            {
                                if (f.Number == 2) e.LikeCount = Pb.Long(f);
                                else if (f.Number == 3) e.TotalLikes = Pb.Long(f);
                                else if (f.Number == 5 && f.Bytes != null) e.User = ParseUser(f.Bytes);
                            }
                            list.Add(e);
                            break;
                        }
                    case "WebcastSocialMessage":
                        {
                            long action = 0; TikUser user = new TikUser();
                            foreach (var f in Pb.Parse(payload))
                            {
                                if (f.Number == 2 && f.Bytes != null) user = ParseUser(f.Bytes);
                                else if (f.Number == 4) action = Pb.Long(f);
                            }
                            if (action == 1) list.Add(new LiveEvent { Type = "follow", User = user });
                            else if (action >= 2 && action <= 5) list.Add(new LiveEvent { Type = "share", User = user });
                            break;
                        }
                    case "WebcastControlMessage":
                        {
                            long action = 0;
                            foreach (var f in Pb.Parse(payload)) if (f.Number == 2) action = Pb.Long(f);
                            if (action == 3) list.Add(new LiveEvent { Type = "liveEnded" });
                            break;
                        }
                }
            }
            catch { }
            return list;
        }
    }

    // One websocket session to TikTok. Returns when the socket closes; throws on handshake errors.
    sealed class RoomRestrictedException : Exception { public RoomRestrictedException(string m) : base(m) { } }

    // One websocket session to TikTok. Returns when the socket closes; throws on handshake errors
    // or when TikTok refuses to let an anonymous viewer enter the room (private / restricted LIVE).
    sealed class TikTokSession
    {
        public Action OnOpen;
        public Action<LiveEvent> OnEvent;
        public Action<string> Log;
        public bool EnteredRoom;          // TikTok answered im_enter_room (room accepted us)
        public string EndReason = "";
        const int HeartbeatMs = 10000, DeadMs = 90000;
        // If the server closes right after im_enter_room without ever answering it, the room is
        // private/restricted for anonymous viewers.
        const string RestrictedCloseReason = "payload_handler_im_enter_room";

        void L(string s) { if (Log != null) Log(s); }

        public async Task RunAsync(string roomId, string ttwid, string ua, CancellationToken ct)
        {
            EnteredRoom = false;
            EndReason = "";
            using (var ws = new RawWebSocket())
            using (ct.Register(() => ws.Abort()))
            {
                var headers = new List<KeyValuePair<string, string>>
                {
                    new KeyValuePair<string, string>("User-Agent", ua),
                    new KeyValuePair<string, string>("Cookie", "ttwid=" + ttwid),
                    new KeyValuePair<string, string>("Origin", "https://www.tiktok.com"),
                    new KeyValuePair<string, string>("Referer", "https://www.tiktok.com/"),
                    new KeyValuePair<string, string>("Accept-Language", "en-US,en;q=0.9"),
                    new KeyValuePair<string, string>("Cache-Control", "no-cache"),
                    new KeyValuePair<string, string>("Pragma", "no-cache"),
                };
                await ws.ConnectAsync(new Uri(TikTokApi.BuildWssUrl(roomId)), headers, 15000).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                L("websocket open: " + ws.NegotiatedProtocol + ", " + ws.HandshakeInfo);

                Func<byte[], Task> send = b => ws.SendBinaryAsync(b);
                await send(TikTokApi.Heartbeat(roomId)).ConfigureAwait(false);
                await send(TikTokApi.EnterRoom(roomId)).ConfigureAwait(false);
                // "Connected" is reported only once TikTok answers im_enter_room (see ProcessFrame),
                // because a private/restricted LIVE closes the socket right after the enter request.

                // Keep-alive: TikTok "hb" every 10s + a websocket ping every 15s. The connection is only
                // considered dead when NOTHING (data, ping or pong) arrived for 90s. A quiet LIVE with no
                // chat/likes is not a lost connection.
                var stop = new CancellationTokenSource();
                var hbTask = Task.Run(async () =>
                {
                    int tick = 0;
                    try
                    {
                        while (!stop.IsCancellationRequested)
                        {
                            await Task.Delay(HeartbeatMs, stop.Token).ConfigureAwait(false);
                            tick++;
                            double silent = (DateTime.UtcNow - new DateTime(Interlocked.Read(ref ws.LastReceivedTicks))).TotalMilliseconds;
                            if (silent > DeadMs)
                            {
                                L("no frames (incl. ping/pong) for " + (int)(silent / 1000) + "s, reconnecting");
                                EndReason = "no data from TikTok for " + (int)(silent / 1000) + "s";
                                ws.Abort();
                                return;
                            }
                            await send(TikTokApi.Heartbeat(roomId)).ConfigureAwait(false);
                            if (tick % 2 == 0) { try { await ws.SendPingAsync().ConfigureAwait(false); } catch { } } // websocket ping every 20s
                        }
                    }
                    catch { }
                });

                bool restricted = false;
                string readError = null;
                try
                {
                    while (!ct.IsCancellationRequested && ws.IsOpen)
                    {
                        byte[] msg = await ws.ReceiveMessageAsync().ConfigureAwait(false);
                        if (msg == null) break;
                        try { await ProcessFrame(msg, roomId, send).ConfigureAwait(false); }
                        catch (Exception e) { L("frame: " + e.Message); }
                    }
                }
                catch (Exception e)
                {
                    if (!ct.IsCancellationRequested) readError = e.Message;
                }
                finally
                {
                    stop.Cancel();
                }
                string why = ws.EndReason.Length > 0 ? ws.EndReason : (readError ?? EndReason);
                if (why.Length == 0) why = ct.IsCancellationRequested ? "stopped" : "connection ended";
                EndReason = why;
                if (!ct.IsCancellationRequested)
                {
                    L("session ended: " + why + (EnteredRoom ? "" : " (room was never entered)"));
                    restricted = !EnteredRoom && ws.CloseReason.IndexOf(RestrictedCloseReason, StringComparison.OrdinalIgnoreCase) >= 0;
                }
                ws.Abort();
                if (restricted) throw new RoomRestrictedException(why);
            }
        }

        async Task ProcessFrame(byte[] raw, string roomId, Func<byte[], Task> send)
        {
            ulong logId = 0; string payloadType = ""; byte[] payload = null;
            foreach (var f in Pb.Parse(raw))
            {
                if (f.Number == 2) logId = f.Varint;
                else if (f.Number == 7) payloadType = Pb.Str(f);
                else if (f.Number == 8) payload = f.Bytes;
            }
            if (payloadType == "im_enter_room_resp" || (payloadType == "msg" && payload != null))
            {
                if (!EnteredRoom)
                {
                    EnteredRoom = true;
                    if (OnOpen != null) OnOpen();
                }
            }
            if (payloadType != "msg" || payload == null) return;
            byte[] resp = TikTokApi.GunzipIfNeeded(payload);
            bool needsAck = false; byte[] internalExt = null;
            var messages = new List<KeyValuePair<string, byte[]>>();
            foreach (var f in Pb.Parse(resp))
            {
                if (f.Number == 1 && f.Bytes != null)
                {
                    string method = ""; byte[] pl = null;
                    foreach (var m in Pb.Parse(f.Bytes))
                    {
                        if (m.Number == 1) method = Pb.Str(m);
                        else if (m.Number == 2) pl = m.Bytes;
                    }
                    messages.Add(new KeyValuePair<string, byte[]>(method, pl ?? new byte[0]));
                }
                else if (f.Number == 5) internalExt = f.Bytes;
                else if (f.Number == 9) needsAck = f.Varint != 0;
            }
            if (needsAck && internalExt != null && internalExt.Length > 0)
                await send(TikTokApi.Ack(logId, internalExt)).ConfigureAwait(false);
            foreach (var m in messages)
                foreach (var e in TikTokDecoder.DecodeMessage(m.Key, m.Value))
                    if (OnEvent != null) OnEvent(e);
        }
    }
}
