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
    internal const byte RelayVersion = 4;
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
            count != Size || bytes[0] is not (LegacyVersion or ToolsVersion or Version or RelayVersion))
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
    private RelayStream? initialRelay;
    private RelaySetup? relay;
    internal const int Port = 46835;
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    internal HostInvite(IPAddress address, int port = Port)
    {
        using var generated = PeerIdentity.Create(TimeSpan.FromDays(1));
        listener = new PeerListener(address, port, generated.Export(X509ContentType.Pkcs12));
        Code = new Invite(listener.Endpoint, generated.GetCertHash(HashAlgorithmName.SHA256),
            RandomNumberGenerator.GetBytes(Invite.SecretSize));
    }

    internal Invite Code { get; private set; }

    internal async Task EnableRelayAsync(RelaySetup setup, CancellationToken cancellation)
    {
        initialRelay = await RelayStream.JoinAsync(setup, RelaySetup.Room(Code.Secret), host: true, cancellation)
            .ConfigureAwait(false);
        relay = setup;
        Code = Code with { Protocol = Invite.RelayVersion };
    }

    internal async Task<PeerConnection> AcceptAsync(CancellationToken cancellation)
    {
        string? Authenticate(ReadOnlySpan<byte> secret, IPEndPoint _) =>
            CryptographicOperations.FixedTimeEquals(secret, Code.Secret) ? "Invite" : null;
        var accepted = relay is null
            ? await listener.AcceptAsync(Authenticate, cancellation).ConfigureAwait(false)
            : await listener.AcceptEitherAsync(relay, RelaySetup.Room(Code.Secret),
                Interlocked.Exchange(ref initialRelay, null), Authenticate, cancellation).ConfigureAwait(false);
        listener.StopListening();
        return accepted.Peer;
    }

    public void Dispose()
    {
        initialRelay?.Dispose();
        listener.Dispose();
    }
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
            var result = await AcceptTransportAsync(client.GetStream(), client, remote, false, authenticate, cancellation)
                .ConfigureAwait(false);
            if (result.HasValue)
                return result.Value;
        }
    }

    internal async Task<(PeerConnection Peer, string Name)> AcceptEitherAsync(RelaySetup relay, string room,
        RelayStream? prepared, PeerAuthentication authenticate, CancellationToken cancellation, Action<bool>? relayStatus = null)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var direct = AcceptAsync(authenticate, stop.Token);
        var internet = AcceptInternetAsync(relay, room, prepared, authenticate, stop.Token, relayStatus);
        var first = await Task.WhenAny(direct, internet).ConfigureAwait(false);
        try { return await first.ConfigureAwait(false); }
        finally
        {
            stop.Cancel();
            try
            {
                var duplicate = await (first == direct ? internet : direct).ConfigureAwait(false);
                duplicate.Peer.Dispose();
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException) { }
        }
    }

    private async Task<(PeerConnection Peer, string Name)> AcceptInternetAsync(RelaySetup setup, string room,
        RelayStream? prepared, PeerAuthentication authenticate, CancellationToken cancellation, Action<bool>? relayStatus)
    {
        while (true)
        {
            RelayStream? stream = prepared;
            prepared = null;
            try
            {
                stream ??= await RelayStream.JoinAsync(setup, room, host: true, cancellation).ConfigureAwait(false);
                relayStatus?.Invoke(true);
                await stream.WaitForPeerAsync(cancellation).ConfigureAwait(false);
                var accepted = await AcceptTransportAsync(stream, stream, new IPEndPoint(IPAddress.Loopback, 0),
                    true, authenticate, cancellation).ConfigureAwait(false);
                if (accepted.HasValue)
                {
                    stream = null;
                    return accepted.Value;
                }
            }
            catch (IOException) { relayStatus?.Invoke(false); }
            finally { stream?.Dispose(); }
            await Task.Delay(TimeSpan.FromSeconds(2), cancellation).ConfigureAwait(false);
        }
    }

    private async Task<(PeerConnection Peer, string Name)?> AcceptTransportAsync(Stream input, IDisposable transport,
        IPEndPoint remote, bool relayed, PeerAuthentication authenticate, CancellationToken cancellation)
    {
        var channel = new SslStream(input);
        var peer = new PeerConnection(transport, channel, remote, relayed);
        bool accepted = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(relayed ? 12 : 5));
            await channel.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificateContext = certificateContext,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            }, timeout.Token).ConfigureAwait(false);

            byte[] request = new byte[1 + Invite.SecretSize];
            try
            {
                await channel.ReadExactlyAsync(request, timeout.Token).ConfigureAwait(false);
                string? name = request[0] is Invite.Version or Invite.RelayVersion ? authenticate(request.AsSpan(1), remote) : null;
                if (name is null)
                    return null;
                accepted = true;
                return (peer, name);
            }
            finally { CryptographicOperations.ZeroMemory(request); }
        }
        catch (Exception ex) when (ex is IOException or AuthenticationException or SocketException ||
            ex is OperationCanceledException && !cancellation.IsCancellationRequested)
        { return null; }
        finally { if (!accepted) peer.Dispose(); }
    }

    public void Dispose()
    {
        listener.Stop();
        certificate.Dispose();
    }
}

internal sealed class PeerConnection(IDisposable transport, SslStream channel, IPEndPoint remote, bool relayed = false) : IDisposable
{
    internal SslStream Channel { get; } = channel;
    internal IPAddress Address => remote.Address;
    internal bool IsRelayed => relayed;
    internal string PeerDescription => relayed ? "via internet relay" : Address.ToString();
    internal static readonly TimeSpan ApprovalWindow = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan TcpWindow = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan HandshakeWindow = TimeSpan.FromSeconds(10);

    internal static async Task<PeerConnection> ConnectAsync(Invite invite, CancellationToken cancellation,
        RelaySetup? relay = null, Action? onRelay = null)
    {
        bool relayCapable = invite.Protocol == Invite.RelayVersion || DeviceBook.IsPairedTicket(invite);
        if (invite.Protocol != Invite.RelayVersion || !IPAddress.IsLoopback(invite.Endpoint.Address))
        {
            try
            {
                return await ConnectDirectAsync(invite, relayCapable && relay is not null, cancellation).ConfigureAwait(false);
            }
            catch (Exception ex) when (relayCapable && relay is not null && ex is ConnectionIssue or AuthenticationException)
            { cancellation.ThrowIfCancellationRequested(); }
            catch (ConnectionIssue ex) when (invite.Protocol == Invite.RelayVersion && relay is null)
            { throw new ConnectionIssue($"{ex.Message} Import relay setup in Devices to connect over the internet.", ex); }
        }

        if (relay is null)
            throw new ConnectionIssue("This internet invite needs the relay setup file. Import it from Devices on both PCs.");
        onRelay?.Invoke();
        var relayedStream = await RelayStream.JoinAsync(relay, RelaySetup.Room(DeviceBook.IsPairedTicket(invite) ?
            invite.Fingerprint : invite.Secret), host: false, cancellation).ConfigureAwait(false);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(HandshakeWindow);
            await relayedStream.WaitForPeerAsync(deadline.Token).ConfigureAwait(false);
            return await AuthenticateClientAsync(invite, relayedStream, relayedStream, true, cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellation.IsCancellationRequested)
        {
            relayedStream.Dispose();
            throw new ConnectionIssue("The relay is reachable, but the host did not answer in time.", ex);
        }
        catch { relayedStream.Dispose(); throw; }
    }

    private static async Task<PeerConnection> ConnectDirectAsync(Invite invite, bool quick, CancellationToken cancellation)
    {
        var socket = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        try
        {
            await ConnectTcpAsync(socket, invite.Endpoint, quick, cancellation).ConfigureAwait(false);
            return await AuthenticateClientAsync(invite, socket.GetStream(), socket, false, cancellation).ConfigureAwait(false);
        }
        catch { socket.Dispose(); cancellation.ThrowIfCancellationRequested(); throw; }
    }

    private static async Task<PeerConnection> AuthenticateClientAsync(Invite invite, Stream input, IDisposable transport,
        bool relayed, CancellationToken cancellation)
    {
        SslStream? stream = null;
        string target = relayed ? "the internet relay" : invite.Endpoint.ToString();
        try
        {
            bool wrongCertificate = false;
            stream = new SslStream(input, false, (_, presented, _, _) =>
            {
                if (presented is null)
                    return false;
                wrongCertificate = !CryptographicOperations.FixedTimeEquals(
                    presented.GetCertHash(HashAlgorithmName.SHA256), invite.Fingerprint);
                return !wrongCertificate;
            });

            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            handshake.CancelAfter(HandshakeWindow);
            try
            {
                await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = Invite.CertificateName,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateChainPolicy = new X509ChainPolicy
                    {
                        DisableCertificateDownloads = true,
                        RevocationMode = X509RevocationMode.NoCheck
                    }
                }, handshake.Token).ConfigureAwait(false);

                byte[] hello = new byte[1 + Invite.SecretSize];
                hello[0] = invite.Protocol;
                invite.Secret.CopyTo(hello, 1);
                try { await stream.WriteAsync(hello, handshake.Token).ConfigureAwait(false); }
                finally { CryptographicOperations.ZeroMemory(hello); }
            }
            catch (OperationCanceledException ex) when (!cancellation.IsCancellationRequested)
            {
                throw new ConnectionIssue($"Reached {target}, but the encrypted handshake timed out. Check that PilixSpan is listening there.", ex);
            }
            catch (AuthenticationException ex)
            {
                string message = wrongCertificate
                    ? $"The device reached through {target} has a different certificate. Verify the address and request a fresh invite or pair it again."
                    : $"Reached {target}, but Windows could not establish TLS. Check that PilixSpan is listening there.";
                throw new AuthenticationException(message, ex);
            }
            catch (IOException ex)
            {
                throw new ConnectionIssue($"Reached {target}, but the other PC closed the encrypted handshake. Check the listener and try again.", ex);
            }

            return new PeerConnection(transport, stream, invite.Endpoint, relayed);
        }
        catch
        {
            transport.Dispose();
            stream?.Dispose();
            cancellation.ThrowIfCancellationRequested();
            throw;
        }
    }

    private static async Task ConnectTcpAsync(TcpClient socket, IPEndPoint endpoint, bool quick, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(quick ? TimeSpan.FromSeconds(2) : TcpWindow);
        try { await socket.ConnectAsync(endpoint.Address, endpoint.Port, deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException ex) when (!cancellation.IsCancellationRequested)
        { throw new ConnectionIssue(TcpFailureMessage(endpoint, SocketError.TimedOut), ex); }
        catch (SocketException ex) when (!cancellation.IsCancellationRequested)
        { throw new ConnectionIssue(TcpFailureMessage(endpoint, ex.SocketErrorCode), ex); }
    }

    internal static string TcpFailureMessage(IPEndPoint endpoint, SocketError failure) => failure switch
    {
        SocketError.ConnectionRefused => $"{endpoint} refused TCP. On the host, create a fresh invite or enable availability for a paired connection.",
        SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.NetworkDown =>
            $"Windows could not reach {endpoint}. Both PCs need a routed LAN or a shared private VPN.",
        SocketError.TimedOut => $"No TCP response from {endpoint}. From a different network, use the host’s private VPN address. Also check the host firewall.",
        SocketError.AccessDenied => $"Windows denied the TCP attempt to {endpoint}. Check this PC’s firewall or VPN policy.",
        _ => $"Could not open TCP to {endpoint} ({failure}). Check the host address and network path."
    };

    internal async Task<bool> ReadApprovalAsync(CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(ApprovalWindow + TimeSpan.FromSeconds(8));
        byte[] response = new byte[1];
        try { await Channel.ReadExactlyAsync(response, deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException ex) when (!cancellation.IsCancellationRequested)
        {
            string route = IsRelayed ? "through the internet relay" : $"to {remote}";
            throw new ConnectionIssue($"The encrypted connection {route} opened, but no approval arrived. Check the host’s PilixSpan window.", ex);
        }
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
        transport.Dispose();
        Channel.Dispose();
    }
}

internal sealed class ConnectionIssue(string message, Exception? cause = null) : IOException(message, cause);
