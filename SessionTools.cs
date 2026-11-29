namespace PilixSpan;

internal sealed class SessionTools : UserControl
{
    private readonly SessionWire wire;
    private readonly CancellationToken cancellation;
    private readonly Action stop;
    private readonly ListBox transcript = new() { Dock = DockStyle.Fill, IntegralHeight = false, Margin = new Padding(0, 4, 0, 4),
        AccessibleName = "Session chat", HorizontalScrollbar = true };
    private readonly TextBox message = new() { Width = 210, MaxLength = 500, PlaceholderText = "Write a message",
        AccessibleName = "Chat message" };
    private readonly Label outgoingStatus = new() { AutoSize = true, Visible = false };
    private readonly Label incomingStatus = new() { AutoSize = true, Visible = false };
    private readonly Button offerFile = MainForm.ActionButton("Send file", secondary: true);
    private readonly Button save = MainForm.ActionButton("Save as…");
    private readonly Button decline = MainForm.ActionButton("Decline file", secondary: true);
    private readonly SessionPairing? pairing;
    private FileOffer? incoming;
    private string? destination;
    private byte[]? outgoing;
    private bool sent;

    internal SessionTools(SessionWire wire, CancellationToken cancellation, Action stop, SessionPairing? pairing = null)
    {
        this.wire = wire;
        this.cancellation = cancellation;
        this.stop = stop;
        this.pairing = pairing;
        Dock = DockStyle.Fill;
        Padding = new Padding(14);
        Margin = new Padding(0);
        BackColor = Color.White;
        var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = pairing is null ? 6 : 7, Margin = new Padding(0) };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.Controls.Add(new Label { Text = "Session chat", AutoSize = true, Font = new Font("Segoe UI", 12F, FontStyle.Bold) });
        content.Controls.Add(transcript);
        var send = MainForm.ActionButton("Send");
        var messageRow = MainForm.ButtonRow(message, send);
        messageRow.Margin = new Padding(0, 4, 0, 2);
        content.Controls.Add(messageRow);
        content.Controls.Add(outgoingStatus);
        content.Controls.Add(incomingStatus);
        var fileRow = MainForm.ButtonRow(offerFile, save, decline);
        fileRow.Margin = new Padding(0, 4, 0, 0);
        content.Controls.Add(fileRow);
        if (pairing is not null)
        {
            content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            content.Controls.Add(pairing);
            pairing.PairRequested += () => IncomingActivity?.Invoke();
        }
        outgoingStatus.TextChanged += (_, _) => outgoingStatus.Visible = outgoingStatus.Text.Length != 0;
        incomingStatus.TextChanged += (_, _) => incomingStatus.Visible = incomingStatus.Text.Length != 0;
        content.Resize += (_, _) => outgoingStatus.MaximumSize = incomingStatus.MaximumSize =
            new Size(Math.Max(1, content.ClientSize.Width - 8), 0);
        Controls.Add(content);

        save.Visible = decline.Visible = false;
        send.Click += async (_, _) =>
        {
            string text = message.Text.Trim();
            if (text.Length == 0 || text.Any(char.IsControl))
                return;
            await RunActionAsync(send, async () =>
            {
                message.Clear();
                await wire.SendChatAsync(text, cancellation);
                AddLine("You", text);
            });
        };
        message.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                send.PerformClick();
            }
        };
        offerFile.Click += async (_, _) => await RunActionAsync(offerFile, OfferAsync);
        save.Click += async (_, _) => await RunActionAsync(save, AcceptAsync);
        decline.Click += async (_, _) => await RunActionAsync(decline, DeclineAsync);
    }

    internal event Action? IncomingActivity;

    internal async Task HandleAsync(SessionPacket packet)
    {
        if (pairing is not null && packet is SessionPacket.PairRequest or SessionPacket.PairGrant or SessionPacket.PairDeclined)
        {
            await pairing.ReceiveAsync(packet);
            return;
        }
        switch (packet)
        {
            case SessionPacket.Chat:
                AddLine("Peer", await wire.ReadChatAsync(cancellation));
                IncomingActivity?.Invoke();
                break;
            case SessionPacket.FileOffer when incoming is null:
                incoming = await wire.ReadOfferAsync(cancellation);
                incomingStatus.Text = $"File offered · {incoming.Name} ({incoming.Length:N0} bytes)";
                offerFile.Visible = false;
                save.Visible = decline.Visible = true;
                IncomingActivity?.Invoke();
                break;
            case SessionPacket.FileAccepted when outgoing is { } bytes && !sent:
                sent = true;
                _ = SendAcceptedFileAsync(bytes);
                break;
            case SessionPacket.FileDeclined when outgoing is not null && !sent:
                FinishOutgoing("The peer declined your file.");
                break;
            case SessionPacket.FileData when incoming is { } accepted && destination is { } path:
                await ReceiveFileAsync(accepted, path);
                break;
            case SessionPacket.FileSaved when outgoing is not null && sent:
                FinishOutgoing("The peer saved your file.");
                break;
            case SessionPacket.FileFailed when outgoing is not null && sent:
                FinishOutgoing("The peer could not save your file.");
                break;
            default:
                throw new InvalidDataException("A session message arrived out of order.");
        }
    }

    private async Task OfferAsync()
    {
        using var picker = new OpenFileDialog { Title = "Choose a file to send", CheckFileExists = true };
        if (picker.ShowDialog(FindForm()) != DialogResult.OK)
            return;
        cancellation.ThrowIfCancellationRequested();

        string name = Path.GetFileName(picker.FileName);
        if (name.Length > 160 || name.Any(char.IsControl))
        {
            outgoingStatus.Text = "Choose a file with a shorter name.";
            return;
        }
        try
        {
            await using var source = new FileStream(picker.FileName, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            long length = source.Length;
            if (length > FileOffer.MaxBytes)
            {
                outgoingStatus.Text = "Choose a file up to 4 MiB.";
                return;
            }
            var bytes = new byte[(int)length];
            await source.ReadExactlyAsync(bytes, cancellation);
            outgoing = bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!cancellation.IsCancellationRequested)
                outgoingStatus.Text = "Could not read that file.";
            return;
        }

        try
        {
            await wire.SendOfferAsync(new FileOffer(name, outgoing.Length), cancellation);
            outgoingStatus.Text = "Waiting for the peer to accept your file.";
        }
        catch
        {
            outgoing = null;
            throw;
        }
    }

    private async Task AcceptAsync()
    {
        using var picker = new SaveFileDialog { Title = "Save received file", FileName = $"Received {incoming!.Name.TrimEnd('.', ' ')}",
            AddExtension = false, OverwritePrompt = false };
        if (picker.ShowDialog(FindForm()) != DialogResult.OK)
            return;
        await AcceptToAsync(picker.FileName);
    }

    private async Task AcceptToAsync(string path)
    {
        cancellation.ThrowIfCancellationRequested();
        if (File.Exists(path))
        {
            incomingStatus.Text = "Choose a new name. Existing files are kept.";
            return;
        }

        destination = path;
        save.Visible = decline.Visible = false;
        incomingStatus.Text = "Receiving the accepted file…";
        await wire.SendSignalAsync(SessionPacket.FileAccepted, cancellation);
    }

    private async Task DeclineAsync()
    {
        incoming = null;
        save.Visible = decline.Visible = false;
        offerFile.Visible = true;
        incomingStatus.Text = "Incoming file declined.";
        await wire.SendSignalAsync(SessionPacket.FileDeclined, cancellation);
    }

    private async Task SendAcceptedFileAsync(byte[] bytes)
    {
        try { await wire.SendFileAsync(bytes, cancellation); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        { stop(); }
    }

    private async Task ReceiveFileAsync(FileOffer offer, string target)
    {
        byte[] bytes = await wire.ReadFileAsync(offer.Length, cancellation);
        string directory = Path.GetDirectoryName(target)!;
        string temporary = Path.Combine(directory, $".peerlink-{Guid.NewGuid():N}.tmp");
        bool created = false;
        bool saved = false;
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous))
            {
                created = true;
                await output.WriteAsync(bytes, cancellation);
            }
            cancellation.ThrowIfCancellationRequested();
            File.Move(temporary, target, overwrite: false);
            saved = true;
            incomingStatus.Text = "File saved.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            incomingStatus.Text = "Could not save the file. Existing files are kept.";
        }
        finally
        {
            incoming = null;
            destination = null;
            offerFile.Visible = true;
            if (created && !saved)
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        await wire.SendSignalAsync(saved ? SessionPacket.FileSaved : SessionPacket.FileFailed, cancellation);
    }

    private void FinishOutgoing(string text)
    {
        outgoing = null;
        sent = false;
        outgoingStatus.Text = text;
        offerFile.Enabled = true;
    }

    private async Task RunActionAsync(Button button, Func<Task> action)
    {
        button.Enabled = false;
        try { await action(); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        { stop(); }
        catch (ArgumentException) { outgoingStatus.Text = "The name or message is too long."; }
        finally
        {
            if (!IsDisposed)
                button.Enabled = button != offerFile || outgoing is null;
        }
    }

    private void AddLine(string author, string text)
    {
        if (transcript.Items.Count >= 150)
            transcript.Items.RemoveAt(0);
        transcript.Items.Add($"{author}  {text}");
        transcript.TopIndex = transcript.Items.Count - 1;
    }
}
