// Minimal RFC 6455 websocket client over TcpClient + SslStream.
// Used for the outbound TikTok connection because .NET Framework's ClientWebSocket
// does not allow setting User-Agent / Referer, which TikTok's webcast server expects.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AgentsiiLiveAlerts
{
    sealed class RawWebSocket : IDisposable
    {
        internal TcpClient tcp;
        Stream stream;
        readonly SemaphoreSlim sendLock = new SemaphoreSlim(1, 1);
        readonly RandomNumberGenerator rng = RandomNumberGenerator.Create();
        public bool IsOpen { get; private set; }
        public string NegotiatedProtocol = "";
        public string HandshakeInfo = "";
        /// <summary>UTC ticks of the last frame received (any opcode, including ping/pong).</summary>
        public long LastReceivedTicks = DateTime.UtcNow.Ticks;
        public int? CloseCode;
        public string CloseReason = "";
        public string EndReason = "";
        public int Port;

        public async Task ConnectAsync(Uri uri, IList<KeyValuePair<string, string>> headers, int timeoutMs)
        {
            bool secure = uri.Scheme == "wss";
            int port = uri.IsDefaultPort ? (secure ? 443 : 80) : uri.Port;
            tcp = new TcpClient();
            tcp.NoDelay = true;
            var connect = tcp.ConnectAsync(uri.Host, port);
            if (await Task.WhenAny(connect, Task.Delay(timeoutMs)).ConfigureAwait(false) != connect)
                throw new IOException("connect timeout");
            await connect.ConfigureAwait(false);
            Stream s = tcp.GetStream();
            if (secure)
            {
                Port = port;
                var ssl = await TlsHelper.AuthenticateAsync(this, tcp, s, uri.Host).ConfigureAwait(false);
                NegotiatedProtocol = ssl.SslProtocol.ToString();
                s = ssl;
            }
            stream = s;

            byte[] keyBytes = new byte[16];
            rng.GetBytes(keyBytes);
            string key = Convert.ToBase64String(keyBytes);
            var sb = new StringBuilder();
            sb.Append("GET ").Append(uri.PathAndQuery).Append(" HTTP/1.1\r\n");
            sb.Append("Host: ").Append(uri.Host).Append("\r\n");
            sb.Append("Upgrade: websocket\r\nConnection: Upgrade\r\n");
            sb.Append("Sec-WebSocket-Key: ").Append(key).Append("\r\n");
            sb.Append("Sec-WebSocket-Version: 13\r\n");
            foreach (var h in headers) sb.Append(h.Key).Append(": ").Append(h.Value).Append("\r\n");
            sb.Append("\r\n");
            byte[] req = Encoding.ASCII.GetBytes(sb.ToString());
            await stream.WriteAsync(req, 0, req.Length).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);

            // read response headers
            var head = new MemoryStream();
            var one = new byte[1];
            var readTask = Task.Run(async () =>
            {
                int matched = 0;
                while (matched < 4)
                {
                    int n = await stream.ReadAsync(one, 0, 1).ConfigureAwait(false);
                    if (n <= 0) throw new IOException("connection closed during handshake");
                    head.WriteByte(one[0]);
                    if (head.Length > 32768) throw new IOException("handshake response too large");
                    byte c = one[0];
                    matched = (c == '\r' && (matched == 0 || matched == 2)) || (c == '\n' && (matched == 1 || matched == 3)) ? matched + 1 : (c == '\r' ? 1 : 0);
                }
            });
            if (await Task.WhenAny(readTask, Task.Delay(timeoutMs)).ConfigureAwait(false) != readTask)
                throw new IOException("handshake timeout");
            await readTask.ConfigureAwait(false);

            string resp = Encoding.ASCII.GetString(head.ToArray());
            string[] lines = resp.Split(new[] { "\r\n" }, StringSplitOptions.None);
            string status = lines.Length > 0 ? lines[0] : "";
            var hdr = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                int k = lines[i].IndexOf(':');
                if (k > 0) hdr[lines[i].Substring(0, k).Trim()] = lines[i].Substring(k + 1).Trim();
            }
            string hopt; hdr.TryGetValue("handshake-options", out hopt);
            string hmsg; hdr.TryGetValue("handshake-msg", out hmsg);
            HandshakeInfo = status + " handshake-msg=" + (hmsg ?? "") + (hopt != null ? " handshake-options=" + hopt.Trim() : "");
            if (!status.Contains(" 101"))
            {
                string msg; hdr.TryGetValue("handshake-msg", out msg);
                string hs; hdr.TryGetValue("handshake-status", out hs);
                if (msg == "DEVICE_BLOCKED") throw new DeviceBlockedException();
                throw new HandshakeException("WSS handshake rejected: " + status + " handshake-msg=" + (msg ?? "") + " handshake-status=" + (hs ?? "?"));
            }
            IsOpen = true;
        }

        public void Abort()
        {
            IsOpen = false;
            try { if (stream != null) stream.Dispose(); } catch { }
            try { if (tcp != null) tcp.Close(); } catch { }
        }

        public void Dispose() { Abort(); }

        async Task ReadExact(byte[] buf, int count)
        {
            int off = 0;
            while (off < count)
            {
                int n = await stream.ReadAsync(buf, off, count - off).ConfigureAwait(false);
                if (n <= 0) { EndReason = "connection closed by server (no close frame)"; throw new IOException(EndReason); }
                off += n;
            }
        }

        public async Task SendAsync(byte[] payload, int opcode)
        {
            byte[] mask = new byte[4];
            rng.GetBytes(mask);
            var ms = new MemoryStream();
            ms.WriteByte((byte)(0x80 | opcode));
            long len = payload.Length;
            if (len < 126) ms.WriteByte((byte)(0x80 | len));
            else if (len <= 0xFFFF) { ms.WriteByte(0x80 | 126); ms.WriteByte((byte)(len >> 8)); ms.WriteByte((byte)len); }
            else { ms.WriteByte(0x80 | 127); for (int i = 7; i >= 0; i--) ms.WriteByte((byte)(len >> (8 * i))); }
            ms.Write(mask, 0, 4);
            byte[] masked = new byte[payload.Length];
            for (int i = 0; i < payload.Length; i++) masked[i] = (byte)(payload[i] ^ mask[i & 3]);
            ms.Write(masked, 0, masked.Length);
            byte[] frame = ms.ToArray();
            await sendLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!IsOpen) return;
                await stream.WriteAsync(frame, 0, frame.Length).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
            }
            finally { sendLock.Release(); }
        }

        public Task SendBinaryAsync(byte[] payload) { return SendAsync(payload, 0x2); }
        public Task SendPingAsync() { return SendAsync(new byte[0], 0x9); }

        // Returns the next complete data message, or null when the server closes the connection.
        public async Task<byte[]> ReceiveMessageAsync()
        {
            var message = new MemoryStream();
            var h = new byte[2];
            var ext = new byte[8];
            while (true)
            {
                await ReadExact(h, 2).ConfigureAwait(false);
                bool fin = (h[0] & 0x80) != 0;
                int opcode = h[0] & 0x0F;
                bool masked = (h[1] & 0x80) != 0;
                long len = h[1] & 0x7F;
                if (len == 126) { await ReadExact(ext, 2).ConfigureAwait(false); len = (ext[0] << 8) | ext[1]; }
                else if (len == 127)
                {
                    await ReadExact(ext, 8).ConfigureAwait(false);
                    len = 0; for (int i = 0; i < 8; i++) len = (len << 8) | ext[i];
                }
                if (len < 0 || len > 64 * 1024 * 1024) throw new IOException("frame too large");
                byte[] mk = null;
                if (masked) { mk = new byte[4]; await ReadExact(mk, 4).ConfigureAwait(false); }
                byte[] data = new byte[len];
                if (len > 0) await ReadExact(data, (int)len).ConfigureAwait(false);
                if (masked) for (int i = 0; i < data.Length; i++) data[i] ^= mk[i & 3];

                Interlocked.Exchange(ref LastReceivedTicks, DateTime.UtcNow.Ticks);
                if (opcode == 0x8)
                {
                    if (data.Length >= 2) CloseCode = (data[0] << 8) | data[1];
                    if (data.Length > 2) CloseReason = Encoding.UTF8.GetString(data, 2, data.Length - 2);
                    EndReason = "server closed the websocket (code " + (CloseCode.HasValue ? CloseCode.Value.ToString() : "none") + (CloseReason.Length > 0 ? ", reason: " + CloseReason : "") + ")";
                    IsOpen = false;
                    try { await SendAsync(data.Length >= 2 ? new byte[] { data[0], data[1] } : new byte[0], 0x8).ConfigureAwait(false); } catch { }
                    return null;
                }
                if (opcode == 0x9) { try { await SendAsync(data, 0xA).ConfigureAwait(false); } catch { } continue; } // reply to server pings
                if (opcode == 0xA) continue;
                message.Write(data, 0, data.Length);
                if (fin) return message.ToArray();
            }
        }
    }

    // TLS handshake with fallbacks. Some older .NET Framework 4.x builds reject SslProtocols.None
    // ("The specified value is not valid in the 'SslProtocolType' enumeration"), so try, in order:
    //   1) OS default (overload without a protocol argument)
    //   2) OS default (SslProtocols.None)
    //   3) TLS 1.2 + TLS 1.3
    //   4) TLS 1.2
    //   5) TLS 1.2 + TLS 1.1 + TLS 1.0
    class TlsHelper
    {
        const SslProtocols Tls13 = (SslProtocols)12288;
        public static Action<string> Log = m => { };

        static List<KeyValuePair<string, SslProtocols?>> Attempts()
        {
            return new List<KeyValuePair<string, SslProtocols?>>
            {
                new KeyValuePair<string, SslProtocols?>("os-default", null),
                new KeyValuePair<string, SslProtocols?>("none", SslProtocols.None),
                new KeyValuePair<string, SslProtocols?>("tls12+tls13", SslProtocols.Tls12 | Tls13),
                new KeyValuePair<string, SslProtocols?>("tls12", SslProtocols.Tls12),
            };
        }

        // HttpWebRequest (room check, ttwid) : enable TLS 1.2 (+ TLS 1.3 where the runtime knows it), never crash on it.
        public static void EnableTlsForHttp()
        {
            try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; } catch { }
            try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)12288; } catch { }
        }

        static TcpClient NewTcp()
        {
            var t = new TcpClient();
            t.NoDelay = true;
            return t;
        }

        readonly RawWebSocket owner;
        TlsHelper(RawWebSocket o) { owner = o; }
        public static Task<SslStream> AuthenticateAsync(RawWebSocket o, TcpClient tcp, Stream netStream, string host)
        {
            return new TlsHelper(o).RunAsync(tcp, netStream, host);
        }
        async Task<SslStream> RunAsync(TcpClient tcp, Stream netStream, string host)
        {
            Exception last = null;
            TcpClient curTcp = tcp;
            Stream curStream = netStream;
            bool first = true;
            foreach (var a in Attempts())
            {
                if (!first)
                {
                    // a failed handshake leaves the connection unusable: reconnect
                    try { curStream.Dispose(); } catch { }
                    try { curTcp.Close(); } catch { }
                    curTcp = NewTcp();
                    owner.tcp = curTcp;
                    int port = owner.Port;
                    try { await curTcp.ConnectAsync(host, port).ConfigureAwait(false); }
                    catch (Exception e) { last = e; continue; }
                    curStream = curTcp.GetStream();
                }
                first = false;
                var ssl = new SslStream(curStream, false);
                Exception err = null;
                try
                {
                    if (!a.Value.HasValue) await ssl.AuthenticateAsClientAsync(host).ConfigureAwait(false);
                    else await ssl.AuthenticateAsClientAsync(host, null, a.Value.Value, true).ConfigureAwait(false);
                }
                catch (Exception e) { err = e; }
                if (err == null)
                {
                    Log("TLS handshake ok (" + a.Key + "), negotiated " + ssl.SslProtocol);
                    return ssl;
                }
                last = err;
                Log("TLS attempt " + a.Key + " failed: " + err.GetType().Name + ": " + err.Message);
                try { ssl.Dispose(); } catch { }
                // Only retry with another protocol choice when the failure is about the protocol argument
                // or a handshake/protocol problem; network errors are not retried here.
                if (!(err is ArgumentException || err is NotSupportedException || err is AuthenticationException || err is IOException))
                    break;
            }
            throw last ?? new IOException("TLS handshake failed");
        }
    }
}
