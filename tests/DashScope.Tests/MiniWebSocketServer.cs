// Copyright (c) Alibaba, Inc. and its affiliates.
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace DashScope.Tests;

internal enum FrameKind { Text, Binary, Close, Ping, Pong }

/// <summary>
/// 仅用于回环集成测试的最小 WebSocket 服务端（RFC6455 子集）：
/// 单分片帧、客户端帧解掩码、自动响应 Ping。足以驱动 SDK 的
/// ClientWebSocket 完成真实握手与全双工收发。
/// </summary>
internal sealed class MiniWebSocketServer : IDisposable
{
    private const string WsGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(15);

    private readonly TcpListener _listener;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private TcpClient? _client;
    private NetworkStream? _stream;

    public int Port { get; }

    /// <summary>握手 HTTP 头（含 Authorization / X-DashScope-WorkSpace 等）。</summary>
    public Dictionary<string, string> HandshakeHeaders { get; private set; } =
        new(StringComparer.OrdinalIgnoreCase);

    public string HandshakeTarget { get; private set; } = string.Empty;

    private MiniWebSocketServer(TcpListener listener, int port)
    {
        _listener = listener;
        Port = port;
    }

    public static MiniWebSocketServer Start()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return new MiniWebSocketServer(listener, ((IPEndPoint)listener.LocalEndpoint).Port);
    }

    public async Task AcceptAsync()
    {
        using var timeout = new CancellationTokenSource(IoTimeout);
        var client = await _listener.AcceptTcpClientAsync(timeout.Token);
        client.NoDelay = true;
        _client = client;
        _stream = client.GetStream();

        // 逐字节读 HTTP 请求头至 \r\n\r\n
        var sb = new StringBuilder();
        var one = new byte[1];
        while (true)
        {
            if (await _stream.ReadAsync(one, timeout.Token).ConfigureAwait(false) == 0)
            {
                throw new IOException("握手前连接被关闭");
            }
            sb.Append((char)one[0]);
            if (sb.Length >= 4 && sb[^4] == '\r' && sb[^3] == '\n'
                && sb[^2] == '\r' && sb[^1] == '\n') break;
        }

        var lines = sb.ToString().Split("\r\n");
        HandshakeTarget = lines[0].Split(' ')[1];
        HandshakeHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            int idx = line.IndexOf(':');
            if (idx > 0)
            {
                HandshakeHeaders[line[..idx].Trim()] = line[(idx + 1)..].Trim();
            }
        }

        var accept = Convert.ToBase64String(SHA1.HashData(
            Encoding.ASCII.GetBytes(HandshakeHeaders["Sec-WebSocket-Key"] + WsGuid)));
        var response =
            "HTTP/1.1 101 Switching Protocols\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Accept: {accept}\r\n\r\n";
        await WriteRawAsync(Encoding.ASCII.GetBytes(response), timeout.Token).ConfigureAwait(false);
    }

    /// <summary>读取下一帧（自动跳过 Ping/Pong 并回 Pong）。</summary>
    public async Task<(FrameKind Kind, byte[] Payload)> ReceiveFrameAsync()
    {
        while (true)
        {
            var (kind, payload) = await ReceiveRawFrameAsync();
            if (kind is FrameKind.Ping or FrameKind.Pong) continue;
            if (kind == FrameKind.Close)
            {
                Closed = true;
                throw new IOException("客户端已关闭连接");
            }
            if (kind == FrameKind.Text) _receivedTexts.Add(Encoding.UTF8.GetString(payload));
            return (kind, payload);
        }
    }

    /// <summary>客户端是否已断开（收到 Close 帧或 TCP EOF）。</summary>
    public bool Closed { get; private set; }

    /// <summary>已读到的全部文本帧（含 <see cref="ExpectClosedAsync"/> 期间排空的帧）。</summary>
    public IReadOnlyList<string> ReceivedTexts => _receivedTexts;

    private readonly List<string> _receivedTexts = [];

    /// <summary>
    /// 排空后续帧直到客户端关闭，期间的文本帧记入 <see cref="ReceivedTexts"/>。
    /// 用于断言「收尾后客户端主动断开」以及「不该出现的帧确实没发」。
    /// </summary>
    public async Task ExpectClosedAsync()
    {
        while (true)
        {
            (FrameKind Kind, byte[] Payload) frame;
            try
            {
                frame = await ReceiveRawFrameAsync();
            }
            catch (IOException)
            {
                Closed = true; // TCP EOF
                return;
            }
            if (frame.Kind == FrameKind.Close)
            {
                Closed = true;
                return;
            }
            if (frame.Kind is FrameKind.Ping or FrameKind.Pong) continue;
            if (frame.Kind == FrameKind.Text)
            {
                _receivedTexts.Add(Encoding.UTF8.GetString(frame.Payload));
            }
        }
    }

    public async Task<string> ReceiveTextAsync()
    {
        var (kind, payload) = await ReceiveFrameAsync();
        Assert.Equal(FrameKind.Text, kind);
        return Encoding.UTF8.GetString(payload);
    }

    public Task SendTextAsync(string text) => SendFrameAsync(0x1, Encoding.UTF8.GetBytes(text));

    public Task SendBinaryAsync(byte[] data) => SendFrameAsync(0x2, data);

    private async Task<(FrameKind, byte[])> ReceiveRawFrameAsync()
    {
        using var timeout = new CancellationTokenSource(IoTimeout);
        var s = Stream();
        var head = await ReadExactAsync(s, 2, timeout.Token);
        int opcode = head[0] & 0x0F;
        bool masked = (head[1] & 0x80) != 0;
        int len = head[1] & 0x7F;
        if (len == 126)
        {
            len = BinaryPrimitives.ReadUInt16BigEndian(
                await ReadExactAsync(s, 2, timeout.Token));
        }
        else if (len == 127)
        {
            len = checked((int)BinaryPrimitives.ReadInt64BigEndian(
                await ReadExactAsync(s, 8, timeout.Token)));
        }
        var mask = masked ? await ReadExactAsync(s, 4, timeout.Token) : null;
        var payload = await ReadExactAsync(s, len, timeout.Token);
        if (mask is not null)
        {
            for (int i = 0; i < payload.Length; i++) payload[i] ^= mask[i % 4];
        }

        if (opcode == 0x8) return (FrameKind.Close, payload);
        if (opcode == 0x9)
        {
            await SendFrameAsync(0xA, payload); // Ping → Pong
            return (FrameKind.Ping, payload);
        }
        var kind = opcode switch
        {
            0x1 => FrameKind.Text,
            0x2 => FrameKind.Binary,
            _ => FrameKind.Pong,
        };
        return (kind, payload);
    }

    private async Task SendFrameAsync(byte opcode, byte[] payload)
    {
        await _sendLock.WaitAsync();
        try
        {
            var ms = new MemoryStream();
            ms.WriteByte((byte)(0x80 | opcode)); // 服务端帧不掩码，FIN=1
            if (payload.Length < 126)
            {
                ms.WriteByte((byte)payload.Length);
            }
            else if (payload.Length <= 0xFFFF)
            {
                ms.WriteByte(126);
                var b = new byte[2];
                BinaryPrimitives.WriteUInt16BigEndian(b, (ushort)payload.Length);
                ms.Write(b);
            }
            else
            {
                ms.WriteByte(127);
                var b = new byte[8];
                BinaryPrimitives.WriteInt64BigEndian(b, payload.Length);
                ms.Write(b);
            }
            ms.Write(payload);
            using var timeout = new CancellationTokenSource(IoTimeout);
            await WriteRawAsync(ms.ToArray(), timeout.Token).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task WriteRawAsync(byte[] bytes, CancellationToken ct)
    {
        var s = Stream();
        await s.WriteAsync(bytes, ct).ConfigureAwait(false);
        await s.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadExactAsync(
        NetworkStream s, int count, CancellationToken ct)
    {
        var buffer = new byte[count];
        int read = 0;
        while (read < count)
        {
            int n = await s.ReadAsync(buffer.AsMemory(read, count - read), ct)
                .ConfigureAwait(false);
            if (n == 0) throw new IOException("连接被关闭");
            read += n;
        }
        return buffer;
    }

    /// <summary>模拟服务端主动断开连接（收尾后不回 session.finished 直接关连接的服务端行为）。</summary>
    public void CloseConnection()
    {
        try { _stream?.Close(); } catch { /* ignored */ }
        try { _client?.Close(); } catch { /* ignored */ }
    }

    /// <summary>
    /// 服务端发一个正常的关闭帧（RFC6455 opcode 0x8，状态 1000）。
    /// SDK 看到的是「对端关闭」而不是「异常中断」，两条路径的文案不同，需要分开校。
    /// </summary>
    public Task SendCloseFrameAsync() => SendFrameAsync(0x8, new byte[] { 0x03, 0xE8 });

    private NetworkStream Stream() => _stream ?? throw new InvalidOperationException("尚未 AcceptAsync");

    public void Dispose()
    {
        try { _stream?.Dispose(); } catch { /* ignored */ }
        try { _client?.Dispose(); } catch { /* ignored */ }
        _listener.Stop();
        _sendLock.Dispose();
    }
}

/// <summary>轮询等待条件成立（事件由接收线程异步触发时使用）。</summary>
internal static class Wait
{
    public static async Task UntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("等待条件超时");
            await Task.Delay(10);
        }
    }
}
