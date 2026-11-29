using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace PilixSpan;

internal sealed partial class MainForm
{
    private readonly DeviceBook devices;
    private readonly Button devicesButton = ActionButton("Devices", secondary: true);
    private readonly ComboBox savedHosts = Choice();
    private readonly Button connectSaved = ActionButton("Connect to device");
    private FlowLayoutPanel? savedHostOptions;
    private PeerListener? pairedListener;
    private CancellationTokenSource? availability;
    private bool desktopLocked;
    private bool preferencesOpen;
    private string ReadyLabel => pairedListener is null ? "Ready" : "Available";

    private void AddSavedHosts(FlowLayoutPanel viewer)
    {
        savedHostOptions = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false,
            AutoSize = true, Margin = new Padding(0, 10, 0, 0) };
        savedHostOptions.Controls.Add(Caption("Paired hosts", savedHosts));
        savedHostOptions.Controls.Add(savedHosts);
        var connectRow = ButtonRow(connectSaved);
        connectRow.Margin = new Padding(0, 2, 0, 0);
        savedHostOptions.Controls.Add(connectRow);
        viewer.Controls.Add(savedHostOptions);
        connectSaved.Click += async (_, _) =>
        {
            if (savedHosts.SelectedItem is SavedHost host)
                await RunAsync(token => JoinAsync(host.Connection, token));
        };
    }

    private void RefreshSavedHosts()
    {
        var retained = (savedHosts.SelectedItem as SavedHost)?.Id;
        savedHosts.Items.Clear();
        savedHosts.Items.AddRange(devices.Hosts.Cast<object>().ToArray());
        savedHostOptions!.Visible = devices.Hosts.Count > 0;
        connectSaved.Enabled = devices.Hosts.Count > 0;
        if (devices.Hosts.Count > 0)
            savedHosts.SelectedItem = devices.Hosts.FirstOrDefault(host => host.Id == retained) ?? devices.Hosts[0];
    }

    private void ToggleDevices()
    {
        if (activity is not null)
            return;
        if (preferencesOpen)
        {
            preferencesOpen = false;
            devicesButton.Text = "Devices";
            ShowPage(home);
            RefreshSavedHosts();
            SetStatus(ReadyLabel, pairedListener is not null ? AvailabilityText(pairedListener.Endpoint.Address) :
                devices.Relay is null ? "Direct connections use your LAN or private VPN." : "Internet relay is configured.");
        }
        else
        {
            preferencesOpen = true;
            devicesButton.Text = "Done";
            if (WindowState == FormWindowState.Normal && ClientSize.Height < LogicalToDeviceUnits(600))
            {
                ClientSize = new Size(ClientSize.Width, LogicalToDeviceUnits(600));
                KeepWorkingArea();
            }
            ShowDevicePage();
        }
    }

    private void ShowDevicePage()
    {
        var page = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 2, Margin = new Padding(0) };
        page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        page.RowStyles.Add(new RowStyle(SizeType.Absolute, LogicalToDeviceUnits(218)));
        page.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var settings = Card(new Padding(0, 0, 0, 8));
        settings.Controls.Add(TextLabel("Availability", 17F, FontStyle.Bold, Ink));
        var launch = new CheckBox { Text = "Open PilixSpan when I sign in to Windows", AutoSize = true, Margin = new Padding(0, 1, 0, 6) };
        try { launch.Checked = SignInLaunch.Enabled; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        { launch.Enabled = false; }
        launch.Click += (_, _) => ApplyDeviceChange(() => SignInLaunch.SetEnabled(launch.Checked),
            launch.Checked ? "PilixSpan will open at Windows sign-in." : "Windows sign-in launch is off.", redraw: true);
        settings.Controls.Add(launch);

        var network = Choice();
        network.AccessibleName = "Paired device network address";
        network.Items.AddRange(addresses.Items.Cast<object>().ToArray());
        string? preferred = pairedListener?.Endpoint.Address.ToString() ?? devices.AvailableAddress;
        network.SelectedItem = network.Items.Cast<NetworkChoice>().FirstOrDefault(entry => entry.Address.ToString() == preferred)
            ?? addresses.SelectedItem;
        var enable = ActionButton(pairedListener is null ? "Enable availability" : "Disable availability", secondary: true);
        enable.Enabled = pairedListener is not null || devices.Viewers.Count > 0 && network.SelectedItem is not null;
        enable.Click += (_, _) =>
        {
            if (pairedListener is not null)
                ApplyDeviceChange(() => { devices.SetAvailableAddress(null); StopAvailability(); }, "Availability is off.", redraw: true);
            else if (network.SelectedItem is NetworkChoice selected)
                ApplyDeviceChange(() => StartAvailability(selected.Address, persist: true),
                    AvailabilityText(selected.Address), redraw: true);
        };
        settings.Controls.Add(ButtonRow(network, enable));
        var importRelay = ActionButton("Import relay setup", secondary: true);
        var removeRelay = ActionButton("Remove relay setup", secondary: true);
        removeRelay.Enabled = devices.Relay is not null;
        importRelay.Click += (_, _) =>
        {
            using var picker = new OpenFileDialog { Title = "Choose PilixSpan relay setup", Filter = "JSON setup files|*.json" };
            if (picker.ShowDialog(this) == DialogResult.OK)
                ApplyDeviceChange(() => ChangeRelay(RelaySetup.Read(picker.FileName)),
                    "Relay setup imported. Import the same file on the other PC.", redraw: true);
        };
        removeRelay.Click += (_, _) => ApplyDeviceChange(() => ChangeRelay(null),
            "Relay setup removed from this PC.", redraw: true);
        var relayRow = ButtonRow(importRelay, removeRelay);
        relayRow.Margin = new Padding(0, 5, 0, 0);
        settings.Controls.Add(relayRow);
        settings.Controls.Add(TextLabel(devices.Relay is { } relay ? $"Relay configured · {new Uri(relay.Url).Host}" :
            "Import the relay setup on both PCs for internet access.", 10F, FontStyle.Regular, Muted));
        page.Controls.Add(settings, 0, 0);
        page.SetColumnSpan(settings, 2);

        var saved = Card(new Padding(0, 0, 5, 0));
        saved.Controls.Add(TextLabel("Paired hosts", 15F, FontStyle.Bold, Ink));
        var hosts = DeviceList("Paired hosts", devices.Hosts.Cast<object>());
        saved.Controls.Add(hosts);
        var address = Input("New private IPv4 address");
        address.AccessibleName = "New private IPv4 address";
        address.Width = 164;
        var update = ActionButton("Update IP", secondary: true);
        update.Click += (_, _) =>
        {
            if (hosts.SelectedItem is not SavedHost host)
                return;
            if (!IPAddress.TryParse(address.Text.Trim(), out var parsed) || !Invite.IsPrivate(parsed) || IPAddress.IsLoopback(parsed))
            {
                SetStatus(ReadyLabel, "Enter the host’s new private IPv4 address.");
                return;
            }
            ApplyDeviceChange(() => devices.UpdateAddress(host, parsed), "The address was updated. The same device credential is required.", redraw: true);
        };
        var forget = ActionButton("Forget", secondary: true);
        forget.Click += (_, _) =>
        {
            if (hosts.SelectedItem is SavedHost host)
                ApplyDeviceChange(() => devices.RemoveHost(host.Id), "Saved host removed.", redraw: true);
        };
        saved.Controls.Add(ButtonRow(address, update, forget));
        page.Controls.Add(saved, 0, 1);

        var trusted = Card(new Padding(5, 0, 0, 0));
        trusted.Controls.Add(TextLabel("Trusted viewers", 15F, FontStyle.Bold, Ink));
        var viewers = DeviceList("Trusted viewers", devices.Viewers.Cast<object>());
        trusted.Controls.Add(viewers);
        var revoke = ActionButton("Revoke pairing", secondary: true);
        revoke.Click += (_, _) =>
        {
            if (viewers.SelectedItem is TrustedViewer viewer)
                ApplyDeviceChange(() => { devices.Revoke(viewer.Id); if (devices.Viewers.Count == 0) StopAvailability(); },
                    "Device revoked. It cannot reconnect using that pairing.", redraw: true);
        };
        trusted.Controls.Add(ButtonRow(revoke));
        hosts.SelectedIndexChanged += (_, _) => update.Enabled = forget.Enabled = hosts.SelectedItem is not null;
        viewers.SelectedIndexChanged += (_, _) => revoke.Enabled = viewers.SelectedItem is not null;
        update.Enabled = forget.Enabled = revoke.Enabled = false;
        page.Controls.Add(trusted, 1, 1);
        ShowPage(page);
        SetStatus(ReadyLabel, devices.LoadError ?? (devices.Viewers.Count == 0 ?
            "Pair a viewer from Chat and files during an approved session to enable availability." :
            "Paired devices can ask to view. Each request still needs approval in this window."));
    }

    private static ListBox DeviceList(string name, IEnumerable<object> entries)
    {
        var list = new ListBox { Width = 320, Height = 113, IntegralHeight = false, AccessibleName = name,
            HorizontalScrollbar = true, Margin = new Padding(0, 0, 0, 0) };
        list.Items.AddRange(entries.ToArray());
        return list;
    }

    private void ApplyDeviceChange(Action change, string message, bool redraw)
    {
        try { change(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or
            InvalidOperationException or System.Security.SecurityException or JsonException or InvalidDataException)
        { message = "Could not save or apply that setting."; }
        catch (SocketException) { message = "Could not listen on that address. Check the selected network and port 46836."; }
        if (redraw)
            ShowDevicePage();
        SetStatus(ReadyLabel, message);
    }

    private void ChangeRelay(RelaySetup? relay)
    {
        devices.SetRelay(relay);
        StopAvailability();
        RefreshChoices();
        RestoreAvailability();
    }

    private void RestoreAvailability()
    {
        if (closing || desktopLocked || availability is not null || devices.AvailableAddress is not { } saved ||
            !IPAddress.TryParse(saved, out IPAddress? address))
            return;

        if (!IsAssigned(address))
        {
            if (devices.Relay is null)
            {
                SetStatus(ReadyLabel, "The saved network address is unavailable. Choose an address in Devices.");
                return;
            }
            address = IPAddress.Loopback;
        }
        if (IPAddress.IsLoopback(address) && devices.Relay is null)
            return;

        try { StartAvailability(address, persist: false); }
        catch (Exception ex) when (ex is SocketException or ArgumentException or InvalidOperationException or CryptographicException)
        { SetStatus(ReadyLabel, "Paired availability could not start. Check the address in Devices."); }
    }

    private static bool IsAssigned(IPAddress address) => NetworkInterface.GetAllNetworkInterfaces()
        .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up)
        .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses).Any(item => item.Address.Equals(address));

    private void OnNetworkChanged(object? _, EventArgs __)
    {
        try
        {
            BeginInvoke(() =>
            {
                if (closing || desktopLocked)
                    return;
                if (pairedListener is not null)
                {
                    IPAddress current = pairedListener.Endpoint.Address;
                    if (!IsAssigned(current) || IPAddress.IsLoopback(current) &&
                        IPAddress.TryParse(devices.AvailableAddress, out IPAddress? preferred) &&
                        !preferred.Equals(current) && IsAssigned(preferred))
                        StopAvailability();
                }
                if (activity is null && !preferencesOpen)
                    RestoreAvailability();
            });
        }
        catch (InvalidOperationException) { }
    }

    private void StartAvailability(IPAddress address, bool persist)
    {
        var listener = devices.OpenListener(address);
        try
        {
            if (persist)
                devices.SetAvailableAddress(address);
        }
        catch { listener.Dispose(); throw; }

        pairedListener = listener;
        availability = new CancellationTokenSource();
        SetStatus(ReadyLabel, AvailabilityText(address));
        _ = ListenForPairedDevicesAsync(listener, availability);
    }

    private string AvailabilityText(IPAddress address) => devices.Relay is null ? $"Available to paired devices on {address}." :
        IPAddress.IsLoopback(address) ? "Opening paired internet availability." : $"Available on {address}. Opening the internet relay.";

    private void StopAvailability()
    {
        availability?.Cancel();
        pairedListener?.StopListening();
        availability = null;
        pairedListener = null;
    }

    private async Task ListenForPairedDevicesAsync(PeerListener listener, CancellationTokenSource lifetime)
    {
        using (lifetime)
        using (listener)
        {
            try
            {
                while (!lifetime.IsCancellationRequested)
                {
                    var incoming = devices.Relay is { } relay
                        ? await listener.AcceptEitherAsync(relay, devices.PairedRelayRoom, null, devices.Authenticate, lifetime.Token,
                            ready => ReportRelayStatus(lifetime, listener.Endpoint.Address, ready))
                        : await listener.AcceptAsync(devices.Authenticate, lifetime.Token);
                    using var peer = incoming.Peer;
                    if (activity is null && !preferencesOpen && !desktopLocked && !closing && !lifetime.IsCancellationRequested &&
                        displays.SelectedItem is DisplayChoice display)
                        await RunAsync(token => ServeHostAsync(peer, display, listener.Endpoint.Address, incoming.Name, token));
                    else
                    {
                        try { await peer.SendApprovalAsync(false, lifetime.Token); }
                        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
                    }
                }
            }
            catch (Exception ex) when (lifetime.IsCancellationRequested &&
                ex is SocketException or ObjectDisposedException or OperationCanceledException or InvalidOperationException) { }
            catch (Exception ex) when (ex is SocketException or IOException or CryptographicException)
            {
                if (availability == lifetime)
                {
                    pairedListener = null;
                    if (activity is null && !closing)
                        SetStatus(ReadyLabel, "Availability ended. Check the selected network in Devices.");
                }
            }
            finally
            {
                if (availability == lifetime)
                {
                    availability = null;
                    pairedListener = null;
                }
            }
        }
    }

    private void ReportRelayStatus(CancellationTokenSource lifetime, IPAddress address, bool ready)
    {
        try
        {
            BeginInvoke(() =>
            {
                if (closing || activity is not null || preferencesOpen || availability != lifetime)
                    return;
                string direct = IPAddress.IsLoopback(address) ? "" : $"Direct on {address}. ";
                SetStatus(ReadyLabel, direct + (ready ? "Paired internet relay ready." : "Internet relay unavailable. Retrying."));
            });
        }
        catch (InvalidOperationException) { }
    }
}
