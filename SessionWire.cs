using System.Buffers.Binary;
using System.Text;

namespace PilixSpan;

internal enum SessionPacket : byte
{
    Frame = 1, Paused, Chat, FileOffer, FileAccepted, FileDeclined, FileData, FileSaved, FileFailed,
    PairRequest, PairGrant, PairDeclined
}

internal sealed record FileOffer(string Name, int Length)
{
    internal const int MaxBytes = 4 * 1024 * 1024;
}

internal sealed class SessionWire(Stream channel)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private readonly SemaphoreSlim writer = new(1, 1);

    internal async Task<SessionPacket> ReadKindAsync(CancellationToken cancellation, bool expectScreenTraffic = false)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        if (expectScreenTraffic)
            timer.CancelAfter(Timeout);
        byte[] kind = new byte[1];
        await channel.ReadExactlyAsync(kind, timer.Token).ConfigureAwait(false);
        if (kind[0] is < (byte)SessionPacket.Frame or > (byte)SessionPacket.PairDeclined)
            throw new InvalidDataException("Unknown session message.");
        return (SessionPacket)kind[0];
    }

    internal Task<Bitmap> ReadFrameAsync(CancellationToken cancellation) => ScreenStream.ReadFrameAsync(channel, cancellation);
    internal Task SendFrameAsync(Bitmap frame, CancellationToken cancellation) => SendAsync(SessionPacket.Frame,
        token => ScreenStream.SendFrameAsync(channel, frame, token), cancellation);
    internal Task SendSignalAsync(SessionPacket kind, CancellationToken cancellation) => SendAsync(kind, _ => Task.CompletedTask, cancellation);

    internal Task SendChatAsync(string message, CancellationToken cancellation) =>
        SendBytesAsync(SessionPacket.Chat, EncodeText(message, 2048), cancellation);

    internal async Task<string> ReadChatAsync(CancellationToken cancellation) =>
        DecodeText(await ReadBytesAsync(2048, cancellation).ConfigureAwait(false));

    internal Task SendPairRequestAsync(string device, CancellationToken cancellation) =>
        SendBytesAsync(SessionPacket.PairRequest, EncodeText(device, 128), cancellation);

    internal async Task<string> ReadPairRequestAsync(CancellationToken cancellation) =>
        DecodeText(await ReadBytesAsync(128, cancellation).ConfigureAwait(false));

    internal Task SendPairGrantAsync(string device, Invite ticket, CancellationToken cancellation) =>
        SendBytesAsync(SessionPacket.PairGrant, EncodeText($"{ticket.Encode()} {device}", 204), cancellation);

    internal async Task<(string Name, Invite Ticket)> ReadPairGrantAsync(CancellationToken cancellation)
    {
        string text = DecodeText(await ReadBytesAsync(204, cancellation).ConfigureAwait(false));
        if (text.Length < 76 || text[74] != ' ')
            throw new InvalidDataException("The pairing reply was incomplete.");
        try { return (text[75..], Invite.Decode(text[..74])); }
        catch (FormatException ex) { throw new InvalidDataException("The pairing reply was invalid.", ex); }
    }

    internal Task SendOfferAsync(FileOffer offer, CancellationToken cancellation)
    {
        byte[] name = EncodeText(offer.Name, 512);
        var payload = new byte[4 + name.Length];
        BinaryPrimitives.WriteInt32BigEndian(payload, offer.Length);
        name.CopyTo(payload, 4);
        return SendBytesAsync(SessionPacket.FileOffer, payload, cancellation);
    }

    internal async Task<FileOffer> ReadOfferAsync(CancellationToken cancellation)
    {
        byte[] payload = await ReadBytesAsync(4 + 512, cancellation).ConfigureAwait(false);
        if (payload.Length <= 4)
            throw new InvalidDataException("The file offer is incomplete.");
        int length = BinaryPrimitives.ReadInt32BigEndian(payload);
        string name = DecodeText(payload.AsSpan(4));
        if (length is < 0 or > FileOffer.MaxBytes || name.Length > 160 ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name is "." or "..")
            throw new InvalidDataException("The file offer has an invalid name or size.");
        return new FileOffer(name, length);
    }

    internal Task SendFileAsync(byte[] file, CancellationToken cancellation) =>
        SendAsync(SessionPacket.FileData, token => channel.WriteAsync(file, token).AsTask(), cancellation);

    internal async Task<byte[]> ReadFileAsync(int length, CancellationToken cancellation)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timer.CancelAfter(Timeout);
        byte[] payload = new byte[length];
        await channel.ReadExactlyAsync(payload, timer.Token).ConfigureAwait(false);
        return payload;
    }

    private Task SendBytesAsync(SessionPacket kind, byte[] data, CancellationToken cancellation) =>
        SendAsync(kind, async token =>
        {
            byte[] header = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(header, data.Length);
            await channel.WriteAsync(header, token).ConfigureAwait(false);
            await channel.WriteAsync(data, token).ConfigureAwait(false);
        }, cancellation);

    private async Task<byte[]> ReadBytesAsync(int limit, CancellationToken cancellation)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timer.CancelAfter(Timeout);
        byte[] header = new byte[4];
        await channel.ReadExactlyAsync(header, timer.Token).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length <= 0 || length > limit)
            throw new InvalidDataException("The session message exceeds its size limit.");
        byte[] payload = new byte[length];
        await channel.ReadExactlyAsync(payload, timer.Token).ConfigureAwait(false);
        return payload;
    }

    private async Task SendAsync(SessionPacket kind, Func<CancellationToken, Task> write, CancellationToken cancellation)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timer.CancelAfter(Timeout);
        await writer.WaitAsync(timer.Token).ConfigureAwait(false);
        try
        {
            await channel.WriteAsync(new[] { (byte)kind }, timer.Token).ConfigureAwait(false);
            await write(timer.Token).ConfigureAwait(false);
        }
        finally { writer.Release(); }
    }

    private static byte[] EncodeText(string text, int limit)
    {
        byte[] bytes = Utf8.GetBytes(text);
        if (bytes.Length == 0 || bytes.Length > limit)
            throw new ArgumentException("The text is too long or empty.");
        return bytes;
    }

    private static string DecodeText(ReadOnlySpan<byte> bytes)
    {
        try
        {
            string value = Utf8.GetString(bytes);
            if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl))
                throw new InvalidDataException("The peer sent invalid text.");
            return value;
        }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("The peer sent invalid UTF-8.", ex); }
    }

}
