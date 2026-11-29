using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using Microsoft.Win32;

namespace PilixSpan;

internal sealed partial class MainForm : Form
{
    private static readonly Color Ink = Color.FromArgb(20, 35, 53);
    private static readonly Color Muted = Color.FromArgb(66, 83, 104);
    private static readonly Color Accent = Color.FromArgb(0, 105, 88);
    private static readonly Color Surface = Color.FromArgb(234, 240, 247);
    private static readonly Color Mint = Color.FromArgb(194, 249, 230);

    private readonly TableLayoutPanel layout = new();
    private readonly Panel body = new() { Dock = DockStyle.Fill, Margin = new Padding(0) };
    private readonly Label status = TextLabel("Ready", 10F, FontStyle.Bold, Accent);
    private readonly Label footer = TextLabel("Choose how you want to connect.", 10F, FontStyle.Regular, Muted);
    private readonly ComboBox addresses = Choice();
    private readonly ComboBox displays = Choice();
    private readonly TextBox joinCode = Input("Paste the invite code");
    private readonly Button hostButton = ActionButton("Create invite");
    private readonly Button joinButton = ActionButton("Connect");
    private readonly PictureBox preview = new()
    {
        Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Ink,
        Margin = new Padding(0, 0, 0, 12), AccessibleName = "Shared display"
    };
    private readonly Label previewMessage = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
        BackColor = Ink, ForeColor = Color.White, Margin = new Padding(0), Text = "Waiting for the first frame…" };
    private readonly NotifyIcon tray = new() { Icon = SystemIcons.Application, Text = "PilixSpan • Ready" };
    private readonly Control home;
    private CancellationTokenSource? activity;
    private Rectangle? normalBounds;
    private Size normalMinimum;
    private bool sharing;
    private bool closing;
    private Button? fullScreenToggle;
    private Rectangle? viewerBounds;
    private FormWindowState viewerWindowState;

    internal MainForm(DeviceBook? deviceBook = null)
    {
        devices = deviceBook ?? new DeviceBook();
        Name = "PilixSpan";
        Text = "PilixSpan";
        Icon = SystemIcons.Application;
        BackColor = Surface;
        ForeColor = Ink;
        ClientSize = new Size(936, 474);
        MinimumSize = new Size(855, 474);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 11F);
        KeyPreview = true;
        KeyDown += (_, e) =>
        {
            if (fullScreenToggle is not null && (e.KeyCode == Keys.F11 || e.KeyCode == Keys.Escape && viewerBounds.HasValue))
            {
                ToggleViewerFullScreen();
                e.Handled = e.SuppressKeyPress = true;
            }
        };

        layout.Dock = DockStyle.Fill;
        layout.Margin = new Padding(0);
        layout.Padding = new Padding(28, 20, 28, 14);
        layout.ColumnCount = 1;
        layout.RowCount = 3;
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(layout);

        var heading = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3,
            Margin = new Padding(0, 0, 0, 16), Padding = new Padding(18, 8, 18, 8), BackColor = Ink };
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var title = TextLabel("PilixSpan", 24F, FontStyle.Bold, Color.White);
        title.Margin = new Padding(0);
        status.Anchor = AnchorStyles.Right;
        status.Margin = new Padding(0);
        status.BackColor = Mint;
        status.Padding = new Padding(10, 3, 10, 3);
        heading.Controls.Add(title, 0, 0);
        devicesButton.Anchor = AnchorStyles.Right;
        devicesButton.Click += (_, _) => ToggleDevices();
        heading.Controls.Add(devicesButton, 1, 0);
        heading.Controls.Add(status, 2, 0);
        layout.Controls.Add(heading, 0, 0);
        layout.Controls.Add(body, 0, 1);
        footer.Margin = new Padding(0, 12, 0, 0);
        footer.Dock = DockStyle.Top;
        layout.Controls.Add(footer, 0, 2);

        home = BuildHome();
        ShowPage(home);
        RefreshChoices();
        RefreshSavedHosts();
        tray.DoubleClick += (_, _) => { WindowState = FormWindowState.Normal; Activate(); };
        Resize += (_, _) =>
        {
            if (WindowState == FormWindowState.Minimized && sharing)
                StopActivity();
        };
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        tray.Visible = true;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        RestoreAvailability();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        closing = true;
        StopActivity();
        StopAvailability();
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        tray.Dispose();
        preview.Image?.Dispose();
        preview.Image = null;
        base.OnFormClosed(e);
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionLogoff or
            SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect)
        {
            try { BeginInvoke(() => { desktopLocked = true; StopActivity(); StopAvailability(); }); }
            catch (InvalidOperationException) { }
        }
        else if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect)
        {
            try { BeginInvoke(() => { desktopLocked = false; RestoreAvailability(); }); }
            catch (InvalidOperationException) { }
        }
    }

    private Control BuildHome()
    {
        var cards = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(0) };
        cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        cards.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var share = Card(new Padding(0, 0, 8, 0));
        share.Controls.Add(TextLabel("Share a display", 19F, FontStyle.Bold, Ink));
        share.Controls.Add(TextLabel("Choose a display, then send a one-time invite.", 10F, FontStyle.Regular, Muted));
        share.Controls.Add(Caption("Network address", addresses));
        share.Controls.Add(addresses);
        share.Controls.Add(Caption("Display to share", displays));
        share.Controls.Add(displays);
        var refresh = ActionButton("Refresh", secondary: true);
        refresh.Click += (_, _) => RefreshChoices();
        share.Controls.Add(ButtonRow(hostButton, refresh));
        hostButton.Click += async (_, _) =>
        {
            if (addresses.SelectedItem is NetworkChoice network && displays.SelectedItem is DisplayChoice display)
                await RunAsync(token => HostAsync(network.Address, display, token));
        };

        var connect = Card(new Padding(8, 0, 0, 0));
        connect.Controls.Add(TextLabel("View a display", 19F, FontStyle.Bold, Ink));
        connect.Controls.Add(TextLabel("Use the invite from the PC you want to view.", 10F, FontStyle.Regular, Muted));
        connect.Controls.Add(Caption("Invite code", joinCode));
        connect.Controls.Add(joinCode);
        connect.Controls.Add(ButtonRow(joinButton));
        connect.Controls.Add(TextLabel("The host must approve before you can see their display.", 10F, FontStyle.Regular, Muted));
        joinCode.MaxLength = 180;
        joinCode.TextChanged += (_, _) => joinButton.Enabled = !string.IsNullOrWhiteSpace(joinCode.Text);
        joinButton.Enabled = false;
        joinButton.Click += async (_, _) =>
        {
            string code = joinCode.Text;
            joinCode.Clear();
            await RunAsync(token => JoinAsync(Invite.Decode(code), token));
        };
        AddSavedHosts(connect);
        cards.Controls.Add(share, 0, 0);
        cards.Controls.Add(connect, 1, 0);
        return cards;
    }

    private void RefreshChoices()
    {
        var selectedAddress = (addresses.SelectedItem as NetworkChoice)?.Address;
        var selectedDisplay = (displays.SelectedItem as DisplayChoice)?.Name;
        addresses.Items.Clear();
        foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces().OrderBy(adapter =>
            adapter.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 ? 0 : 1))
        {
            if (adapter.OperationalStatus != OperationalStatus.Up ||
                adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;

            foreach (UnicastIPAddressInformation entry in adapter.GetIPProperties().UnicastAddresses)
            {
                if (Invite.IsPrivate(entry.Address) && !IPAddress.IsLoopback(entry.Address))
                    addresses.Items.Add(new NetworkChoice(entry.Address, adapter.Name));
            }
        }

        displays.Items.Clear();
        int number = 0;
        foreach (Screen display in Screen.AllScreens.OrderByDescending(screen => screen.Primary))
            displays.Items.Add(new DisplayChoice(display.DeviceName, ++number, display.Primary, display.Bounds.Size));

        if (addresses.Items.Count > 0)
        {
            var match = addresses.Items.Cast<NetworkChoice>().FirstOrDefault(choice => choice.Address.Equals(selectedAddress));
            addresses.SelectedItem = match ?? addresses.Items[0];
        }
        if (displays.Items.Count > 0)
        {
            var match = displays.Items.Cast<DisplayChoice>().FirstOrDefault(choice => choice.Name == selectedDisplay);
            displays.SelectedItem = match ?? displays.Items[0];
        }

        hostButton.Enabled = addresses.SelectedItem is not null && displays.SelectedItem is not null;
        if (!hostButton.Enabled)
            SetStatus(ReadyLabel, "Connect this PC to a private IPv4 network, then refresh.");
        else
            SetStatus(ReadyLabel, "Both PCs need a route to each other over your LAN or private VPN.");
    }

    private async Task RunAsync(Func<CancellationToken, Task<string>> run)
    {
        if (activity is not null)
            return;

        using var cancellation = new CancellationTokenSource();
        activity = cancellation;
        devicesButton.Visible = false;
        string result;
        try { result = await run(cancellation.Token); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { result = "Session ended."; }
        catch (OperationCanceledException) { result = "The connection timed out."; }
        catch (EndOfStreamException) { result = "The peer closed the connection."; }
        catch (AuthenticationException) { result = "Could not verify the peer's encrypted connection. Try a new invite."; }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
        { result = "Another listener is using port 46835 on this address."; }
        catch (SocketException) { result = "Could not reach the selected address. Check the network and firewall."; }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        { result = "The connection closed or returned unreadable data."; }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException) { result = ex.Message; }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or
            System.Security.Cryptography.CryptographicException)
        { result = "Windows could not start or continue the session."; }
        finally { activity = null; }

        if (!closing)
        {
            EndSharing();
            if (viewerBounds.HasValue)
                ToggleViewerFullScreen();
            fullScreenToggle = null;
            preview.Image?.Dispose();
            preview.Image = null;
            ShowPage(home);
            devicesButton.Visible = true;
            RefreshSavedHosts();
            SetStatus(ReadyLabel, result);
        }
    }

    private async Task<string> HostAsync(IPAddress address, DisplayChoice display, CancellationToken cancellation)
    {
        SetStatus("Creating invite", "Opening a listener on the selected private address.");
        using var host = await Task.Run(() => new HostInvite(address), cancellation);
        cancellation.ThrowIfCancellationRequested();

        var invite = Card();
        invite.Controls.Add(TextLabel("Send this invite to your viewer", 19F, FontStyle.Bold, Ink));
        invite.Controls.Add(TextLabel("One use · Expires in five minutes", 11F, FontStyle.Regular, Muted));
        var code = Input("");
        code.Text = host.Code.Encode();
        code.ReadOnly = true;
        invite.Controls.Add(Caption("Invite code", code));
        invite.Controls.Add(code);
        var copy = ActionButton("Copy invite");
        copy.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(code.Text);
                SetStatus("Waiting for viewer", "Invite copied. Share it privately with your viewer.");
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                code.Focus();
                code.SelectAll();
                SetStatus("Waiting for viewer", "The clipboard is busy. Copy the selected invite when it is available.");
            }
        };
        invite.Controls.Add(ButtonRow(copy, StopButton("Cancel invite")));
        invite.Controls.Add(TextLabel("The viewing request will appear here when your peer connects.", 10F, FontStyle.Regular, Muted));
        ShowPage(invite);
        SetStatus("Waiting for viewer", $"Listening on {host.Code.Endpoint}.");

        PeerConnection accepted;
        using (var expiry = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
        {
            expiry.CancelAfter(HostInvite.Lifetime);
            try { accepted = await host.AcceptAsync(expiry.Token); }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            { return "Invite expired. Create a new one to try again."; }
        }

        using var peer = accepted;
        return await ServeHostAsync(peer, display, address, null, cancellation);
    }

    private async Task<string> ServeHostAsync(PeerConnection peer, DisplayChoice display, IPAddress address,
        string? trustedName, CancellationToken cancellation)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var wire = new SessionWire(peer.Channel);
        Task<SessionPacket> firstPacket = wire.ReadKindAsync(session.Token);
        try
        {
            bool approved = await AskForApprovalAsync(peer, display, trustedName, firstPacket, session.Token);
            session.Token.ThrowIfCancellationRequested();
            if (!approved)
            {
                await peer.SendApprovalAsync(false, session.Token);
                return "Viewing request declined or expired.";
            }

            var settings = new ShareSettings();
            SessionPairing? pairing = trustedName is null ?
                new SessionPairing(wire, devices, peer.Address, address, session.Token, StopActivity) : null;
            var tools = new SessionTools(wire, session.Token, StopActivity, pairing);
            ShowSharing(peer, display, settings, tools);
            await peer.SendApprovalAsync(true, session.Token);

            Task receiver = ReceiveViewerMessagesAsync(wire, tools, firstPacket, session.Token);
            Task sender = Task.Run(() => ScreenStream.SendAsync(wire, display.Name, settings, session.Token), session.Token);
            Task finished = await Task.WhenAny(sender, receiver);
            session.Cancel();
            await Task.WhenAll(finished, finished == sender ? receiver : sender);
            return "The viewer disconnected.";
        }
        finally
        {
            session.Cancel();
            try { await firstPacket; }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidDataException) { }
        }
    }

    private async Task<bool> AskForApprovalAsync(PeerConnection peer, DisplayChoice display, string? trustedName, Task viewerClosed,
        CancellationToken cancellation)
    {
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = Card();
        request.Controls.Add(TextLabel("Allow this viewer?", 19F, FontStyle.Bold, Ink));
        string viewer = trustedName is null ? peer.Address.ToString() : $"{trustedName} · Paired device · {peer.Address}";
        request.Controls.Add(TextLabel(viewer, 11F, FontStyle.Bold, Ink));
        request.Controls.Add(TextLabel($"Requested display · {display}", 11F, FontStyle.Regular, Muted));
        request.Controls.Add(TextLabel("They will see what appears on that display until you stop sharing.",
            11F, FontStyle.Regular, Muted));
        var allow = ActionButton("Allow viewing");
        var decline = ActionButton("Decline", secondary: true);
        allow.Click += (_, _) => decision.TrySetResult(true);
        decline.Click += (_, _) => decision.TrySetResult(false);
        request.Controls.Add(ButtonRow(decline, allow));
        ShowPage(request);
        SetStatus("Approval required", "Requests expire after 45 seconds. Only approve a viewer you expect.");

        Task<bool> pending = decision.Task.WaitAsync(PeerConnection.ApprovalWindow, cancellation);
        Task finished = await Task.WhenAny(pending, viewerClosed);
        if (finished == viewerClosed)
        {
            decision.TrySetResult(false);
            await viewerClosed;
            throw new EndOfStreamException();
        }

        try { return await pending; }
        catch (TimeoutException) { return false; }
    }

    private static async Task ReceiveViewerMessagesAsync(SessionWire wire, SessionTools tools,
        Task<SessionPacket> first, CancellationToken cancellation)
    {
        SessionPacket packet = await first;
        while (true)
        {
            await tools.HandleAsync(packet);
            await Task.Yield();
            packet = await wire.ReadKindAsync(cancellation);
        }
    }

    private void ShowSharing(PeerConnection peer, DisplayChoice display, ShareSettings settings, SessionTools tools)
    {
        if (!Screen.AllScreens.Any(screen => screen.DeviceName == display.Name))
            throw new InvalidOperationException("The selected display was disconnected.");
        normalBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        normalMinimum = MinimumSize;
        WindowState = FormWindowState.Normal;
        MaximizeBox = false;
        MinimumSize = new Size(LogicalToDeviceUnits(615), LogicalToDeviceUnits(340));
        ClientSize = new Size(LogicalToDeviceUnits(642), LogicalToDeviceUnits(308));
        KeepWorkingArea();
        var banner = Card();
        banner.Controls.Add(TextLabel("Sharing your display", 17F, FontStyle.Bold, Ink));
        banner.Controls.Add(TextLabel($"{display.ShortName} · Viewer {peer.Address}", 11F, FontStyle.Regular, Muted));
        var quality = Choice();
        quality.Width = 124;
        quality.AccessibleName = "Stream quality";
        quality.Items.AddRange(CaptureQuality.Presets);
        quality.SelectedItem = settings.Quality;
        quality.SelectedIndexChanged += (_, _) => settings.Quality = (CaptureQuality)quality.SelectedItem!;
        var pause = ActionButton("Pause", secondary: true);
        pause.Click += (_, _) =>
        {
            settings.Paused = !settings.Paused;
            pause.Text = settings.Paused ? "Resume" : "Pause";
            SetStatus(settings.Paused ? "Sharing paused" : "Sharing live", "Minimize or close the host window to stop sharing.");
        };
        var toggle = ActionButton("Chat and files", secondary: true);
        banner.Controls.Add(ButtonRow(StopButton("Stop sharing", primary: true), pause, quality, toggle));

        var hostLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Margin = new Padding(0), RowCount = 2 };
        var sharingRow = new RowStyle(SizeType.Percent, 100);
        hostLayout.RowStyles.Add(sharingRow);
        hostLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        hostLayout.Controls.Add(banner, 0, 0);
        hostLayout.Controls.Add(tools, 0, 1);
        tools.Visible = false;
        tools.IncomingActivity += () => { if (!tools.Visible) toggle.Text = "Chat and files • New"; };
        toggle.Click += (_, _) =>
        {
            bool show = !tools.Visible;
            tools.Visible = show;
            sharingRow.SizeType = show ? SizeType.Absolute : SizeType.Percent;
            sharingRow.Height = show ? LogicalToDeviceUnits(164) : 100;
            toggle.Text = show ? "Hide chat and files" : "Chat and files";
            MinimumSize = new Size(MinimumSize.Width, LogicalToDeviceUnits(show ? 525 : 340));
            ClientSize = new Size(ClientSize.Width, LogicalToDeviceUnits(show ? 560 : 308));
            KeepWorkingArea();
        };
        hostLayout.RowStyles[1].SizeType = SizeType.AutoSize;
        tools.VisibleChanged += (_, _) => hostLayout.RowStyles[1].SizeType = tools.Visible ? SizeType.Percent : SizeType.AutoSize;
        ShowPage(hostLayout);
        SetStatus("Sharing live", "Minimize or close the host window to stop sharing.");
        sharing = true;
        TopMost = true;
    }

    private void KeepWorkingArea()
    {
        Rectangle work = Screen.FromControl(this).WorkingArea;
        Location = new Point(Math.Max(work.Left, Math.Min(Left, work.Right - Width)),
            Math.Max(work.Top, Math.Min(Top, work.Bottom - Height)));
    }

    private void EndSharing()
    {
        if (!sharing)
            return;

        sharing = false;
        TopMost = false;
        MaximizeBox = true;
        MinimumSize = normalMinimum;
        if (normalBounds is Rectangle restore)
            Bounds = restore;
        normalBounds = null;
    }

    private async Task<string> JoinAsync(Invite invite, CancellationToken cancellation)
    {
        var connecting = Card();
        connecting.Controls.Add(TextLabel("Waiting for the host", 19F, FontStyle.Bold, Ink));
        connecting.Controls.Add(TextLabel($"Connecting directly to {invite.Endpoint}.", 11F, FontStyle.Regular, Muted));
        connecting.Controls.Add(ButtonRow(StopButton("Cancel connection")));
        ShowPage(connecting);
        SetStatus("Connecting", "The host must approve the request.");
        using PeerConnection peer = await PeerConnection.ConnectAsync(invite, cancellation);
        if (!await peer.ReadApprovalAsync(cancellation))
            return "The host declined the viewing request or it expired.";

        var wire = new SessionWire(peer.Channel);
        SessionPairing? pairing = invite.Protocol == Invite.Version && !DeviceBook.IsPairedTicket(invite) ?
            new SessionPairing(wire, devices, peer.Address, null, cancellation, StopActivity) : null;
        SessionTools? tools = invite.Protocol >= Invite.ToolsVersion ? new SessionTools(wire, cancellation, StopActivity, pairing) : null;
        var viewer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, Margin = new Padding(0) };
        viewer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var toolsColumn = new ColumnStyle(SizeType.Absolute, 0);
        viewer.ColumnStyles.Add(toolsColumn);
        viewer.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        viewer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var screen = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 6), BackColor = Ink };
        screen.Controls.Add(preview);
        screen.Controls.Add(previewMessage);
        SetPreview(null, "Waiting for the first frame…");
        viewer.Controls.Add(screen, 0, 0);

        var scale = Choice();
        scale.AccessibleName = "Display scale";
        scale.Width = 114;
        scale.Items.AddRange(new[] { "Fit", "Actual size" });
        scale.SelectedIndex = 0;
        preview.SizeMode = PictureBoxSizeMode.Zoom;
        scale.SelectedIndexChanged += (_, _) => preview.SizeMode = scale.SelectedIndex == 0 ?
            PictureBoxSizeMode.Zoom : PictureBoxSizeMode.CenterImage;
        fullScreenToggle = ActionButton("Full screen", secondary: true);
        fullScreenToggle.Click += (_, _) => ToggleViewerFullScreen();
        var actions = ButtonRow(StopButton("Disconnect"), scale, fullScreenToggle);
        if (tools is not null)
        {
            tools.Visible = false;
            tools.Margin = new Padding(10, 0, 0, 6);
            viewer.Controls.Add(tools, 1, 0);
            var chatToggle = ActionButton("Chat and files", secondary: true);
            chatToggle.Click += (_, _) =>
            {
                tools.Visible = !tools.Visible;
                toolsColumn.Width = tools.Visible ? LogicalToDeviceUnits(360) : 0;
                chatToggle.Text = tools.Visible ? "Hide chat and files" : "Chat and files";
                var chatHeight = LogicalToDeviceUnits(545);
                if (tools.Visible && WindowState == FormWindowState.Normal && ClientSize.Height < chatHeight)
                {
                    ClientSize = new Size(ClientSize.Width, chatHeight);
                    KeepWorkingArea();
                }
            };
            tools.IncomingActivity += () => { if (!tools.Visible) chatToggle.Text = "Chat and files • New"; };
            actions.Controls.Add(chatToggle);
        }
        viewer.Controls.Add(actions, 0, 1);
        viewer.SetColumnSpan(actions, 2);
        ShowPage(viewer);
        string details = $"Connected directly to {peer.Address} · View only";
        SetStatus("Viewing live", details);
        while (true)
        {
            if (tools is null)
            {
                PresentFrame(await ScreenStream.ReadFrameAsync(peer.Channel, cancellation), cancellation);
                continue;
            }

            SessionPacket packet = await wire.ReadKindAsync(cancellation, expectScreenTraffic: true);
            if (packet == SessionPacket.Frame)
            {
                PresentFrame(await wire.ReadFrameAsync(cancellation), cancellation);
                if (status.Text == "Sharing paused")
                    SetStatus("Viewing live", details);
            }
            else if (packet == SessionPacket.Paused)
            {
                SetPreview(null, "The host paused screen sharing");
                SetStatus("Sharing paused", details);
            }
            else
            {
                await tools.HandleAsync(packet);
                await Task.Yield();
            }
        }
    }

    private void PresentFrame(Bitmap frame, CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested)
        {
            frame.Dispose();
            cancellation.ThrowIfCancellationRequested();
        }
        SetPreview(frame);
    }

    private void SetPreview(Bitmap? frame, string? text = null)
    {
        Image? old = preview.Image;
        preview.Image = frame;
        old?.Dispose();
        preview.Visible = frame is not null;
        previewMessage.Visible = frame is null;
        if (text is not null)
            previewMessage.Text = text;
    }

    private void ToggleViewerFullScreen()
    {
        if (viewerBounds is Rectangle restore)
        {
            viewerBounds = null;
            WindowState = FormWindowState.Normal;
            FormBorderStyle = FormBorderStyle.Sizable;
            Bounds = restore;
            WindowState = viewerWindowState;
        }
        else
        {
            viewerWindowState = WindowState;
            viewerBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            FormBorderStyle = FormBorderStyle.None;
            WindowState = FormWindowState.Maximized;
        }
        if (fullScreenToggle is not null)
            fullScreenToggle.Text = viewerBounds.HasValue ? "Exit full screen" : "Full screen";
    }

    private void StopActivity() => activity?.Cancel();

    private void SetStatus(string label, string detail)
    {
        status.Text = label;
        tray.Text = $"PilixSpan • {label}";
        footer.Text = detail;
    }

    private void ShowPage(Control page)
    {
        Control? previous = body.Controls.Count == 0 ? null : body.Controls[0];
        if (previous is not null)
        {
            body.Controls.Remove(previous);
            if (previous != home)
            {
                if (previous.Contains(preview))
                {
                    preview.Parent?.Controls.Remove(preview);
                    previewMessage.Parent?.Controls.Remove(previewMessage);
                }
                previous.Dispose();
            }
        }
        body.Controls.Add(page);
    }

    private Button StopButton(string title, bool primary = false)
    {
        var button = ActionButton(title, secondary: !primary);
        button.Click += (_, _) => StopActivity();
        return button;
    }

    private static FlowLayoutPanel Card(Padding? margin = null) => new()
    {
        Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false,
        Margin = margin ?? new Padding(0), Padding = new Padding(19), BackColor = Color.White,
        AutoScroll = true
    };

    internal static FlowLayoutPanel ButtonRow(params Control[] controls)
    {
        var row = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false, Margin = new Padding(0, 10, 0, 0) };
        row.Controls.AddRange(controls);
        return row;
    }

    private static Label TextLabel(string text, float size, FontStyle style, Color color) => new()
    {
        Text = text, AutoSize = true, Font = new Font("Segoe UI", size, style), ForeColor = color,
        Margin = new Padding(0, 0, 0, 8), MaximumSize = new Size(475, 0), UseMnemonic = false
    };

    private static Label Caption(string text, Control target)
    {
        target.AccessibleName = text;
        var label = TextLabel(text, 10F, FontStyle.Bold, Ink);
        label.Margin = new Padding(0, 12, 0, 4);
        return label;
    }

    private static ComboBox Choice() => new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList, Width = 310, Margin = new Padding(0, 0, 0, 4)
    };

    private static TextBox Input(string placeholder) => new()
    {
        Width = 310, PlaceholderText = placeholder, Margin = new Padding(0, 0, 0, 4)
    };

    internal static Button ActionButton(string text, bool secondary = false)
    {
        var button = new Button { Text = text, Height = 40, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, MinimumSize = new Size(0, 40),
            Padding = new Padding(12, 2, 12, 2), Margin = new Padding(0, 0, 8, 0),
            FlatStyle = FlatStyle.Flat, BackColor = secondary ? Surface : Accent,
            ForeColor = secondary ? Ink : Color.White, UseVisualStyleBackColor = false };
        button.FlatAppearance.BorderSize = 0;
        return button;
    }

    private sealed record NetworkChoice(IPAddress Address, string Adapter)
    {
        public override string ToString() => $"{Address} · {Adapter}";
    }

    private sealed record DisplayChoice(string Name, int Number, bool Primary, Size Size)
    {
        internal string ShortName => $"Display {Number}{(Primary ? " (primary)" : "")}";
        public override string ToString() => $"{ShortName} · {Size.Width} × {Size.Height}";
    }
}
