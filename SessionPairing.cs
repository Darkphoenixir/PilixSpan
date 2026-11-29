using System.Net;

namespace PilixSpan;

internal sealed class SessionPairing : FlowLayoutPanel
{
    private readonly SessionWire wire;
    private readonly DeviceBook devices;
    private readonly CancellationToken cancellation;
    private readonly IPAddress? hostAddress;
    private readonly IPAddress peerAddress;
    private readonly Action stop;
    private readonly Label note = new() { AutoSize = true, MaximumSize = new Size(295, 0) };
    private readonly Button request = MainForm.ActionButton("Pair with this host", secondary: true);
    private readonly Button trust = MainForm.ActionButton("Trust device");
    private readonly Button decline = MainForm.ActionButton("Decline pairing", secondary: true);
    private string? offeredDevice;
    private bool requested;
    private bool completed;

    internal SessionPairing(SessionWire wire, DeviceBook devices, IPAddress peerAddress, IPAddress? hostAddress,
        CancellationToken cancellation, Action stop, bool relayed = false)
    {
        this.wire = wire;
        this.devices = devices;
        this.peerAddress = peerAddress;
        this.hostAddress = hostAddress;
        this.cancellation = cancellation;
        this.stop = stop;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        FlowDirection = FlowDirection.TopDown;
        WrapContents = false;
        Margin = new Padding(0, 6, 0, 0);
        Controls.Add(note);
        if (hostAddress is null)
        {
            note.Visible = false;
            Controls.Add(request);
            request.Click += async (_, _) => await ActAsync(async () =>
            {
                requested = true;
                request.Enabled = false;
                await wire.SendPairRequestAsync(Environment.MachineName, cancellation);
                SetNote("Waiting for the host to approve this pairing.");
            });
        }
        else
        {
            var actions = MainForm.ButtonRow(trust, decline);
            actions.Margin = new Padding(0, 3, 0, 0);
            Controls.Add(actions);
            Visible = false;
            trust.Click += async (_, _) => await ActAsync(async () =>
            {
                string name = offeredDevice ?? throw new InvalidOperationException();
                var pairing = devices.Grant(name, relayed ? "Internet relay" : peerAddress.ToString(), hostAddress);
                completed = true;
                trust.Visible = decline.Visible = false;
                try { await wire.SendPairGrantAsync(Environment.MachineName, pairing.Ticket, cancellation); }
                finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(pairing.Ticket.Secret); }
                SetNote("Device paired. Enable availability from Devices to receive future requests.");
            });
            decline.Click += async (_, _) => await ActAsync(async () =>
            {
                completed = true;
                trust.Visible = decline.Visible = false;
                await wire.SendSignalAsync(SessionPacket.PairDeclined, cancellation);
                SetNote("Pairing declined.");
            });
        }
    }

    internal event Action? PairRequested;

    internal async Task ReceiveAsync(SessionPacket packet)
    {
        if (completed)
            throw new InvalidDataException("Pairing is already complete.");
        if (hostAddress is not null && offeredDevice is null && packet == SessionPacket.PairRequest)
        {
            offeredDevice = await wire.ReadPairRequestAsync(cancellation);
            SetNote($"Pair {offeredDevice}? This device can request viewing again without an invite.");
            Visible = true;
            PairRequested?.Invoke();
        }
        else if (hostAddress is null && requested && packet == SessionPacket.PairGrant)
        {
            var grant = await wire.ReadPairGrantAsync(cancellation);
            completed = true;
            request.Visible = false;
            if (!DeviceBook.IsPairedTicket(grant.Ticket) || !grant.Ticket.Endpoint.Address.Equals(peerAddress))
                throw new InvalidDataException("The pairing reply did not match this host.");
            try
            {
                devices.Remember(grant.Name, grant.Ticket);
                SetNote("Host saved. Find it under Paired hosts after this session.");
            }
            catch (Exception ex) when (ex is IOException or System.Security.Cryptography.CryptographicException or
                UnauthorizedAccessException or InvalidOperationException)
            { SetNote("Could not save this pairing on this PC."); }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(grant.Ticket.Secret); }
        }
        else if (hostAddress is null && requested && packet == SessionPacket.PairDeclined)
        {
            completed = true;
            request.Visible = false;
            SetNote("The host declined pairing.");
        }
        else
        {
            throw new InvalidDataException("Pairing arrived out of order.");
        }
    }

    private void SetNote(string message)
    {
        note.Text = message;
        note.Visible = true;
    }

    private async Task ActAsync(Func<Task> action)
    {
        Enabled = false;
        try { await action(); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        { stop(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or InvalidOperationException)
        { SetNote("Could not save the trusted device on this PC."); }
        finally { if (!IsDisposed) Enabled = true; }
    }
}
