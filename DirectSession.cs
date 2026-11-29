using System.Buffers.Binary;
using System.Buffers.Text;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PilixSpan;

internal sealed record Invite(IPEndPoint Endpoint, byte[] Fingerprint, byte[] Secret, byte Protocol = Invite.Version)
{
    private const int Size = 55;
    internal const byte LegacyVersion = 1;
    internal const byte ToolsVersion = 2;
    internal const byte Version = 3;
    internal const int SecretSize = 16;
    internal const string CertificateName = "peerlink.local";

    internal string Encode()
    {
        Span<byte> bytes = stackalloc byte[Size];
        bytes[0] = Protocol;
        Endpoint.Address.GetAddressBytes().CopyTo(bytes[1..5]);
        BinaryPrimitives.WriteUInt16BigEndian(bytes[5..7], (ushort)Endpoint.Port);
        Fingerprint.CopyTo(bytes[7..39]);
        Secret.CopyTo(bytes[39..]);
        return Base64Url.EncodeToString(bytes);
    }

    internal static Invite Decode(string code)
    {
        code = code.Trim();
        Span<byte> bytes = stackalloc byte[Size];
        if (code.Length != 74 || !Base64Url.TryDecodeFromChars(code, bytes, out int count) ||
            count != Size || bytes[0] is not (LegacyVersion or ToolsVersion or Version))
        {
            throw new FormatException("Paste the full PilixSpan invite from the host.");
        }

        var address = new IPAddress(bytes[1..5]);
        int port = BinaryPrimitives.ReadUInt16BigEndian(bytes[5..7]);
        if (!IsPrivate(address) || port == 0)
            throw new FormatException("This invite does not contain a supported private-network address.");

        return new Invite(new IPEndPoint(address, port), bytes[7..39].ToArray(), bytes[39..].ToArray(), bytes[0]);
    }

    internal static bool IsPrivate(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;

        byte[] bytes = address.GetAddressBytes();
        return bytes[0] == 10 || bytes[0] == 127 ||
            (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
            (bytes[0] == 192 && bytes[1] == 168) ||
            (bytes[0] == 100 && bytes[1] is >= 64 and <= 127);
    }
}

internal sealed class HostInvite : IDisposable
{
    private readonly PeerListener listener;
    internal const int Port = 46835;
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    internal HostInvite(IPAddress address, int port = Port)
    {
        using var generated = PeerIdentity.Create(TimeSpan.FromDays(1));
        listener = new PeerListener(address, port, generated.Export(X509ContentType.Pkcs12));
        Code = new Invite(listener.Endpoint, generated.GetCertHash(HashAlgorithmName.SHA256),
            RandomNumberGenerator.GetBytes(Invite.SecretSize));
    }

    internal Invite Code { get; }

    internal async Task<PeerConnection> AcceptAsync(CancellationToken cancellation)
    {
        var accepted = await listener.AcceptAsync((secret, _) =>
            CryptographicOperations.FixedTimeEquals(secret, Code.Secret) ? "Invite" : null, cancellation)
            .ConfigureAwait(false);
        listener.StopListening();
        return accepted.Peer;
    }

    public void Dispose() => listener.Dispose();
}

internal static class PeerIdentity
{
    internal static X509Certificate2 Create(TimeSpan lifetime)
    {

        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={Invite.CertificateName}", key, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddMinutes(-1), now.Add(lifetime));
    }
}

internal delegate string? PeerAuthentication(ReadOnlySpan<byte> secret, IPEndPoint remote);

internal sealed class PeerListener : IDisposable
{
    private readonly TcpListener listener;
    private readonly X509Certificate2 certificate;
    private readonly SslStreamCertificateContext certificateContext;

    internal PeerListener(IPAddress address, int port, byte[] pfx)
    {
        if (!Invite.IsPrivate(address))
            throw new ArgumentException("Choose a private network interface.", nameof(address));

        try
        {
            // Schannel needs a key it can access outside of the managed TLS process.
            certificate = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.DefaultKeySet);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
        }

        listener = new TcpListener(address, port) { ExclusiveAddressUse = true };
        try
        {
            certificateContext = SslStreamCertificateContext.Create(certificate, null, offline: true);
            listener.Start(backlog: 4);
            Endpoint = (IPEndPoint)listener.LocalEndpoint;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal IPEndPoint Endpoint { get; }
    internal void StopListening() => listener.Stop();

    internal async Task<(PeerConnection Peer, string Name)> AcceptAsync(PeerAuthentication authenticate,
        CancellationToken cancellation)
    {
        while (true)
        {
            TcpClient client = await listener.AcceptTcpClientAsync(cancellation).ConfigureAwait(false);
            var remote = (IPEndPoint)client.Client.RemoteEndPoint!;
            if (!Invite.IsPrivate(remote.Address))
            {
                client.Dispose();
                continue;
            }

            client.NoDelay = true;
            var channel = new SslStream(client.GetStream());
            var peer = new PeerConnection(client, channel, remote);
            bool accepted = false;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                await channel.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificateContext = certificateContext,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }, timeout.Token).ConfigureAwait(false);

                byte[] request = new byte[1 + Invite.SecretSize];
                await channel.ReadExactlyAsync(request, timeout.Token).ConfigureAwait(false);
                try
                {
                    string? name = request[0] == Invite.Version ? authenticate(request.AsSpan(1), remote) : null;
                    if (name is not null)
                    {
                        accepted = true;
                        return (peer, name);
                    }
                }
                finally { CryptographicOperations.ZeroMemory(request); }
            }
            catch (Exception ex) when (ex is IOException or AuthenticationException or SocketException ||
                ex is OperationCanceledException && !cancellation.IsCancellationRequested)
            {
                // A disconnected or unauthenticated client cannot consume the invitation.
            }
            finally
            {
                if (!accepted)
                    peer.Dispose();
            }
        }
    }

    public void Dispose()
    {
        listener.Stop();
        certificate.Dispose();
    }
}

internal sealed class PeerConnection(TcpClient client, SslStream channel, IPEndPoint remote) : IDisposable
{
    internal SslStream Channel { get; } = channel;
    internal IPAddress Address => remote.Address;
    internal static readonly TimeSpan ApprovalWindow = TimeSpan.FromSeconds(45);

    internal static async Task<PeerConnection> ConnectAsync(Invite invite, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var socket = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        SslStream? stream = null;
        try
        {
            await socket.ConnectAsync(invite.Endpoint.Address, invite.Endpoint.Port, deadline.Token).ConfigureAwait(false);
            stream = new SslStream(socket.GetStream(), false, (_, presented, _, _) =>
                presented is not null && CryptographicOperations.FixedTimeEquals(
                    presented.GetCertHash(HashAlgorithmName.SHA256), invite.Fingerprint));
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = Invite.CertificateName,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateChainPolicy = new X509ChainPolicy
                {
                    DisableCertificateDownloads = true,
                    RevocationMode = X509RevocationMode.NoCheck
                }
            }, deadline.Token).ConfigureAwait(false);

            byte[] hello = new byte[1 + Invite.SecretSize];
            hello[0] = invite.Protocol;
            invite.Secret.CopyTo(hello, 1);
            try { await stream.WriteAsync(hello, deadline.Token).ConfigureAwait(false); }
            finally { CryptographicOperations.ZeroMemory(hello); }
            return new PeerConnection(socket, stream, invite.Endpoint);
        }
        catch
        {
            socket.Dispose();
            stream?.Dispose();
            throw;
        }
    }

    internal async Task<bool> ReadApprovalAsync(CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(ApprovalWindow + TimeSpan.FromSeconds(8));
        byte[] response = new byte[1];
        await Channel.ReadExactlyAsync(response, deadline.Token).ConfigureAwait(false);
        return response[0] == 1;
    }

    internal async Task SendApprovalAsync(bool approved, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        await Channel.WriteAsync(new byte[] { approved ? (byte)1 : (byte)0 }, deadline.Token).ConfigureAwait(false);
    }

    public void Dispose()
    {
        client.Dispose();
        Channel.Dispose();
    }
}
