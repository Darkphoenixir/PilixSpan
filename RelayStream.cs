using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace PilixSpan;

internal sealed record RelaySetup(string Url, string Key)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    internal bool IsValid => Uri.TryCreate(Url, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.UserInfo.Length == 0 && uri.AbsolutePath == "/" && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
        Key is { Length: 43 } && Key.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    internal static RelaySetup Read(string path)
    {
        if (new FileInfo(path).Length > 4096)
            throw new InvalidDataException("The relay setup file is too large.");
        var setup = JsonSerializer.Deserialize<RelaySetup>(File.ReadAllText(path), Json);
        if (setup?.IsValid != true)
            throw new InvalidDataException("Choose a valid PilixSpan relay setup file.");
        return setup;
    }

    internal Uri JoinUrl(string room, string side) => new UriBuilder(Url)
    {
        Scheme = "wss",
        Path = $"/v1/{room}/{side}"
    }.Uri;

    internal static string Room(ReadOnlySpan<byte> key) => Convert.ToHexStringLower(SHA256.HashData(key));
}

internal sealed class RelayStream(ClientWebSocket socket) : Stream
{
    private const int SegmentSize = 64 * 1024;

    internal static async Task<RelayStream> JoinAsync(RelaySetup setup, string room, bool host, CancellationToken cancellation)
    {
        var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(25);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(12);
        socket.Options.SetRequestHeader("Authorization", $"Bearer {setup.Key}");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(9));
        try
        {
            await socket.ConnectAsync(setup.JoinUrl(room, host ? "host" : "viewer"), deadline.Token).ConfigureAwait(false);
            return new RelayStream(socket);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or HttpRequestException)
        {
            HttpStatusCode status = socket.HttpStatusCode;
            socket.Dispose();
            cancellation.ThrowIfCancellationRequested();
            string message = status switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "The relay rejected this setup. Import the current setup file on both PCs.",
                HttpStatusCode.NotFound when !host => "The relay is reachable, but the host is offline or this invite expired. Open PilixSpan on the host and create an internet invite or enable paired availability.",
                HttpStatusCode.Conflict => "The relay is already handling a connection for this host. Try again when that connection ends.",
                _ => "Could not reach the internet relay over HTTPS. Check internet access and the relay address."
            };
            throw new ConnectionIssue(message, ex);
        }
    }

    internal async Task WaitForPeerAsync(CancellationToken cancellation)
    {
        byte[] bytes = new byte[8];
        ValueWebSocketReceiveResult frame = await ReceiveAsync(bytes, cancellation).ConfigureAwait(false);
        if (frame.MessageType != WebSocketMessageType.Text || !frame.EndOfMessage ||
            !bytes.AsSpan(0, frame.Count).SequenceEqual("ready"u8))
            throw new IOException("The relay closed before the devices met.");
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
            return 0;
        ValueWebSocketReceiveResult frame = await ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (frame.MessageType == WebSocketMessageType.Close)
            return 0;
        if (frame.MessageType != WebSocketMessageType.Binary || frame.Count == 0)
            throw new IOException("The relay returned an invalid stream frame.");
        return frame.Count;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        try
        {
            while (!buffer.IsEmpty)
            {
                int length = Math.Min(buffer.Length, SegmentSize);
                await socket.SendAsync(buffer[..length], WebSocketMessageType.Binary, endOfMessage: true,
                    cancellationToken).ConfigureAwait(false);
                buffer = buffer[length..];
            }
        }
        catch (WebSocketException ex) { throw new IOException("The relay could not send data.", ex); }
    }

    private async ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken token)
    {
        try { return await socket.ReceiveAsync(buffer, token).ConfigureAwait(false); }
        catch (WebSocketException ex) { throw new IOException("The internet relay disconnected.", ex); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            socket.Dispose();
        base.Dispose(disposing);
    }
}
