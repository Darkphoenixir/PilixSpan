using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Win32;

namespace PilixSpan;

internal sealed record SavedHost(Guid Id, string Name, string Ticket)
{
    internal Invite Connection => Invite.Decode(Ticket);
    public override string ToString()
    {
        Invite invite = Connection;
        return invite.Protocol == Invite.RelayVersion && IPAddress.IsLoopback(invite.Endpoint.Address)
            ? $"{Name} · Internet relay" : $"{Name} · {invite.Endpoint.Address}";
    }
}

internal sealed record TrustedViewer(Guid Id, string Name, byte[] TokenHash, string LastPairedAddress)
{
    public override string ToString() => $"{Name} · {LastPairedAddress} · {Convert.ToHexString(TokenHash.AsSpan(0, 3))}";
}

internal sealed record DeviceSettings(SavedHost[] Hosts, TrustedViewer[] Viewers, byte[]? Certificate,
    byte[]? Fingerprint, string? AvailableAddress, RelaySetup? Relay = null);

internal sealed class DeviceBook
{
    internal const int PairedPort = 46836;
    internal const int DeviceLimit = 48;
    private readonly string filePath;
    private volatile DeviceSettings settings = new([], [], null, null, null);

    internal DeviceBook(string? baseDirectory = null)
    {
        filePath = Path.Combine(baseDirectory ?? Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData), "PilixSpan"), "devices.dat");
        if (!File.Exists(filePath))
            return;

        try
        {
            if (new FileInfo(filePath).Length > 256 * 1024)
                throw new InvalidDataException("Device settings are too large.");
            byte[] data = ProtectedData.Unprotect(File.ReadAllBytes(filePath), null, DataProtectionScope.CurrentUser);
            try
            {
                var loaded = JsonSerializer.Deserialize<DeviceSettings>(data) ?? throw new InvalidDataException();
                if (loaded.Hosts.Length > DeviceLimit || loaded.Viewers.Length > DeviceLimit ||
                    loaded.Viewers.Any(device => device.TokenHash.Length != 32) ||
                    loaded.Certificate is not null && loaded.Fingerprint?.Length != 32 ||
                    loaded.Viewers.Length > 0 && loaded.Certificate is null ||
                    loaded.Relay?.IsValid == false ||
                    loaded.Hosts.Any(host => !IsPairedTicket(host.Connection)))
                    throw new InvalidDataException("Device settings are invalid.");
                settings = loaded;
            }
            finally { CryptographicOperations.ZeroMemory(data); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or
            JsonException or FormatException or InvalidDataException)
        {
            LoadError = "The saved device list could not be read. Device availability is off.";
        }
    }

    internal string? LoadError { get; }
    internal IReadOnlyList<SavedHost> Hosts => settings.Hosts;
    internal IReadOnlyList<TrustedViewer> Viewers => settings.Viewers;
    internal string? AvailableAddress => settings.AvailableAddress;
    internal RelaySetup? Relay => settings.Relay;
    internal string PairedRelayRoom => RelaySetup.Room(settings.Fingerprint ??
        throw new InvalidOperationException("Pair a viewer before opening the internet relay."));

    internal PeerListener OpenListener(IPAddress address, int port = PairedPort)
    {
        var profile = settings;
        if (profile.Viewers.Length == 0 || profile.Certificate is null)
            throw new InvalidOperationException("Pair a viewer before enabling availability.");
        return new PeerListener(address, port, (byte[])profile.Certificate.Clone());
    }

    internal string? Authenticate(ReadOnlySpan<byte> secret, IPEndPoint _)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(secret, hash);
        foreach (TrustedViewer viewer in settings.Viewers)
        {
            if (CryptographicOperations.FixedTimeEquals(hash, viewer.TokenHash))
                return viewer.Name;
        }
        return null;
    }

    internal (TrustedViewer Viewer, Invite Ticket) Grant(string viewer, string remote, IPAddress address)
    {
        var profile = settings;
        if (profile.Viewers.Length >= DeviceLimit)
            throw new InvalidOperationException("Remove a paired viewer before adding another.");

        if (profile.Certificate is null)
        {
            using var certificate = PeerIdentity.Create(TimeSpan.FromDays(365 * 5));
            profile = profile with
            {
                Certificate = certificate.Export(X509ContentType.Pkcs12),
                Fingerprint = certificate.GetCertHash(HashAlgorithmName.SHA256)
            };
        }

        byte[] secret = RandomNumberGenerator.GetBytes(Invite.SecretSize);
        var trusted = new TrustedViewer(Guid.NewGuid(), viewer, SHA256.HashData(secret), remote);
        Save(profile with { Viewers = [.. profile.Viewers, trusted] });
        return (trusted, new Invite(new IPEndPoint(address, PairedPort), profile.Fingerprint!, secret,
            IPAddress.IsLoopback(address) && Relay is not null ? Invite.RelayVersion : Invite.Version));
    }

    internal void Remember(string name, Invite ticket)
    {
        if (!IsPairedTicket(ticket))
            throw new InvalidDataException("The peer sent an invalid saved-device ticket.");
        var profile = settings;
        SavedHost? prior = profile.Hosts.FirstOrDefault(host =>
            CryptographicOperations.FixedTimeEquals(host.Connection.Fingerprint, ticket.Fingerprint));
        if (prior is null && profile.Hosts.Length >= DeviceLimit)
            throw new InvalidOperationException("Remove a saved host before adding another.");

        var entry = new SavedHost(prior?.Id ?? Guid.NewGuid(), name, ticket.Encode());
        Save(profile with { Hosts = [.. profile.Hosts.Where(host => host.Id != entry.Id), entry] });
    }

    internal void UpdateAddress(SavedHost host, IPAddress address)
    {
        var prior = host.Connection;
        var updated = prior with { Endpoint = new IPEndPoint(address, prior.Endpoint.Port) };
        Save(settings with { Hosts = settings.Hosts.Select(entry => entry.Id == host.Id ?
            entry with { Ticket = updated.Encode() } : entry).ToArray() });
    }

    internal void RemoveHost(Guid id) => Save(settings with { Hosts = settings.Hosts.Where(host => host.Id != id).ToArray() });

    internal void Revoke(Guid id)
    {
        var remaining = settings.Viewers.Where(viewer => viewer.Id != id).ToArray();
        Save(settings with { Viewers = remaining, AvailableAddress = remaining.Length == 0 ? null : settings.AvailableAddress });
    }

    internal void SetAvailableAddress(IPAddress? address) => Save(settings with { AvailableAddress = address?.ToString() });
    internal void SetRelay(RelaySetup? relay) => Save(settings with { Relay = relay });

    internal static bool IsPairedTicket(Invite ticket) => ticket.Protocol is Invite.Version or Invite.RelayVersion &&
        ticket.Endpoint.Port == PairedPort;

    private void Save(DeviceSettings updated)
    {
        if (LoadError is not null)
            throw new InvalidOperationException(LoadError);
        string directory = Path.GetDirectoryName(filePath)!;
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.device.tmp");
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(updated);
        try
        {
            byte[] encrypted = ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);
            using (var handle = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                handle.Write(encrypted);
                handle.Flush(flushToDisk: true);
            }
            File.Move(temporary, filePath, overwrite: true);
            settings = updated;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }
}

internal static class SignInLaunch
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "PilixSpan";
    private static string Command => $"\"{Application.ExecutablePath}\"";

    internal static bool Enabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return string.Equals(key?.GetValue(Name) as string, Command, StringComparison.OrdinalIgnoreCase);
        }
    }

    internal static void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled)
            key.SetValue(Name, Command, RegistryValueKind.String);
        else
            key.DeleteValue(Name, throwOnMissingValue: false);
    }
}
