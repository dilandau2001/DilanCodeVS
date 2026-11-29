using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ClaudeCodeVS.Core.Ide
{
    /// <summary>
    /// Lado servidor mínimo de RFC 6455. .NET Framework no permite crear un WebSocket sobre un stream
    /// y HttpListener requiere reservas de URL, por eso se implementa aquí.
    /// </summary>
    internal sealed class WebSocketConnection : IDisposable
    {
        private const int MaxMessageBytes = 32 * 1024 * 1024;
        private readonly Stream _stream;
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);

        private WebSocketConnection(Stream stream) => _stream = stream;

        /// <summary>Hace el handshake HTTP. Devuelve null si la petición no es válida o el token no coincide.</summary>
        public static async Task<WebSocketConnection> AcceptAsync(Stream stream, string authToken, CancellationToken ct)
        {
            var headers = await ReadHeadersAsync(stream, ct).ConfigureAwait(false);
            if (headers == null) return null;

            headers.TryGetValue("x-claude-code-ide-authorization", out var token);
            if (!FixedTimeEquals(token, authToken))
            {
                await WriteAsciiAsync(stream, "HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", ct).ConfigureAwait(false);
                return null;
            }
            if (!headers.TryGetValue("sec-websocket-key", out var key)) return null;

            var response = new StringBuilder("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n");
            response.Append("Sec-WebSocket-Accept: ").Append(ComputeAccept(key)).Append("\r\n");
            if (headers.TryGetValue("sec-websocket-protocol", out var protocols))
                response.Append("Sec-WebSocket-Protocol: ").Append(protocols.Split(',')[0].Trim()).Append("\r\n");
            response.Append("\r\n");
            await WriteAsciiAsync(stream, response.ToString(), ct).ConfigureAwait(false);
            return new WebSocketConnection(stream);
        }

        internal static string ComputeAccept(string key)
        {
            using (var sha = SHA1.Create())
                return Convert.ToBase64String(sha.ComputeHash(Encoding.ASCII.GetBytes(key.Trim() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        }

        private static bool FixedTimeEquals(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            var diff = 0;
            for (var i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        private static async Task<Dictionary<string, string>> ReadHeadersAsync(Stream stream, CancellationToken ct)
        {
            var buffer = new List<byte>();
            var one = new byte[1];
            while (buffer.Count < 16 * 1024)
            {
                if (await stream.ReadAsync(one, 0, 1, ct).ConfigureAwait(false) == 0) return null;
                buffer.Add(one[0]);
                var n = buffer.Count;
                if (n >= 4 && buffer[n - 4] == '\r' && buffer[n - 3] == '\n' && buffer[n - 2] == '\r' && buffer[n - 1] == '\n')
                {
                    var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var line in Encoding.ASCII.GetString(buffer.ToArray()).Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        var colon = line.IndexOf(':');
                        if (colon > 0) result[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim();
                    }
                    return result;
                }
            }
            return null;
        }

        private static Task WriteAsciiAsync(Stream stream, string text, CancellationToken ct)
        {
            var bytes = Encoding.ASCII.GetBytes(text);
            return stream.WriteAsync(bytes, 0, bytes.Length, ct);
        }

        /// <summary>Siguiente mensaje de texto completo, o null cuando el cliente cierra.</summary>
        public async Task<string> ReceiveAsync(CancellationToken ct)
        {
            var message = new MemoryStream();
            while (true)
            {
                var head = await ReadExactAsync(2, ct).ConfigureAwait(false);
                if (head == null) return null;
                var fin = (head[0] & 0x80) != 0;
                var opcode = head[0] & 0x0F;
                var masked = (head[1] & 0x80) != 0;
                long length = head[1] & 0x7F;
                if (length == 126 || length == 127)
                {
                    var ext = await ReadExactAsync(length == 126 ? 2 : 8, ct).ConfigureAwait(false);
                    if (ext == null) return null;
                    length = 0;
                    foreach (var b in ext) length = (length << 8) | b;
                }
                if (length < 0 || length > MaxMessageBytes || message.Length + length > MaxMessageBytes) return null;

                byte[] mask = null;
                if (masked && (mask = await ReadExactAsync(4, ct).ConfigureAwait(false)) == null) return null;
                var payload = await ReadExactAsync((int)length, ct).ConfigureAwait(false);
                if (payload == null) return null;
                if (mask != null)
                    for (var i = 0; i < payload.Length; i++) payload[i] ^= mask[i % 4];

                switch (opcode)
                {
                    case 0x8: // close
                        await SendFrameAsync(0x8, new byte[0], ct).ConfigureAwait(false);
                        return null;
                    case 0x9: // ping
                        await SendFrameAsync(0xA, payload, ct).ConfigureAwait(false);
                        continue;
                    case 0xA: // pong
                        continue;
                }
                message.Write(payload, 0, payload.Length);
                if (fin) return Encoding.UTF8.GetString(message.ToArray());
            }
        }

        public Task SendAsync(string text, CancellationToken ct) => SendFrameAsync(0x1, Encoding.UTF8.GetBytes(text), ct);

        private async Task SendFrameAsync(int opcode, byte[] payload, CancellationToken ct)
        {
            var frame = new MemoryStream();
            frame.WriteByte((byte)(0x80 | opcode));
            if (payload.Length < 126)
            {
                frame.WriteByte((byte)payload.Length);
            }
            else if (payload.Length <= ushort.MaxValue)
            {
                frame.WriteByte(126);
                frame.WriteByte((byte)(payload.Length >> 8));
                frame.WriteByte((byte)payload.Length);
            }
            else
            {
                frame.WriteByte(127);
                for (var shift = 56; shift >= 0; shift -= 8) frame.WriteByte((byte)((long)payload.Length >> shift));
            }
            frame.Write(payload, 0, payload.Length);
            var bytes = frame.ToArray();

            await _sendLock.WaitAsync(ct).ConfigureAwait(false);
            try { await _stream.WriteAsync(bytes, 0, bytes.Length, ct).ConfigureAwait(false); }
            finally { _sendLock.Release(); }
        }

        private async Task<byte[]> ReadExactAsync(int count, CancellationToken ct)
        {
            var buffer = new byte[count];
            var offset = 0;
            while (offset < count)
            {
                var read = await _stream.ReadAsync(buffer, offset, count - offset, ct).ConfigureAwait(false);
                if (read == 0) return null;
                offset += read;
            }
            return buffer;
        }

        public void Dispose() => _stream.Dispose();
    }
}
