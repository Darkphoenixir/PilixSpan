# PilixSpan for Windows

PilixSpan shares one Windows display with another PC. It tries the direct route over a LAN or private VPN first. With relay setup on both PCs, it can fall back to an encrypted connection through the internet. Sessions are view-only and require local approval.

## Start a session

1. Extract the Windows x64 ZIP on both PCs and open `PilixSpan.exe`. Keep the `runtime` folder next to the executable.
2. On the host, select the network address the viewer can reach and the display you want to share. Choose **Create invite** and send the code privately to the viewer. The code expires after five minutes or one authenticated connection.
3. On the other PC, paste the code and choose **Connect**. The request appears in the existing PilixSpan window without opening a pop-up or bringing it to the foreground. On the host, check the viewer and choose **Allow viewing** within 45 seconds.
4. To end the session, choose **Stop sharing** on the host or **Disconnect** on the viewer. Closing or minimizing the host's sharing window also stops capture. Windows lock and sign-out end the session.

The host accepts one-time invites on TCP port `46835`. Paired availability uses TCP port `46836` on the selected address. Both ports are TCP.

## Connect from a different network

1. Run PilixSpan 0.4 on both PCs. In **Devices**, select **Import relay setup** and choose the same private `PilixSpan-Relay-Setup.json` file on each PC. That file grants access to the relay. Keep it private and distribute it separately from the app ZIP.
2. On the host, select the local network address for automatic direct-first connections, or select **Internet relay only**. Choose **Create invite** and wait until the invite shows that the relay is ready.
3. On the viewer, paste the new invite and choose **Connect**. The host approves inside PilixSpan as usual. For later sessions, pair the PCs once and enable availability on the host. Saved devices can also use the relay.

Both PCs open outbound HTTPS WebSocket connections to the relay. You don't need to forward a router port for this path. PilixSpan still verifies the pinned certificate and runs its own TLS session between the two PCs. The relay forwards encrypted data and sees connection metadata such as when the two devices connect and how much encrypted data they send. The [relay deployment notes](relay/README.md) describe the Worker and its access key.

If you operate your own routed private network, choose the host’s private tunnel address for a direct connection. A private LAN address such as `192.168.x.x` cannot reach the host across the public internet on its own. A consumer VPN that only routes internet traffic through a provider’s exit node does not by itself put both PCs on a shared private network. [Private IPv4 addresses](https://www.rfc-editor.org/rfc/rfc1918) · [WireGuard quick start](https://www.wireguard.com/quickstart/)

## Diagnose a timeout

1. On the host, leave the invite screen open or enable paired availability on the interface you intend to use. Check the address and port shown by PilixSpan. The invite screen has a **Copy TCP test** button.
2. On the viewer, run the copied command in PowerShell while the host is listening. For a paired connection, use `Test-NetConnection -ComputerName <host-private-or-tunnel-IP> -Port 46836`, replacing the address placeholder. Check `TcpTestSucceeded`, `InterfaceAlias`, and `SourceAddress`. [Microsoft Test-NetConnection reference](https://learn.microsoft.com/en-us/powershell/module/nettcpip/test-netconnection)
3. If direct TCP fails from another location, confirm both PCs imported the same relay setup and that the host is online. If the app reports the relay is unreachable, check whether each network allows outbound HTTPS WebSockets. If you expect a direct connection, check the address and route. Guest Wi-Fi isolation, separate VLANs, an unavailable VPN, and firewall policy can all block the path. On a network you administer, permit inbound TCP only for `PilixSpan.exe`, the required port, and the intended viewer or VPN subnet. [Windows Firewall rules](https://learn.microsoft.com/en-us/windows/security/operating-system-security/network-security/windows-firewall/rules)
4. Once TCP succeeds, use the error in PilixSpan to check the next stage. A certificate mismatch means the responding device’s identity differs from the invite or saved pairing. When the app shows **Waiting for approval**, look inside the host’s existing PilixSpan window. The host must approve the request within 45 seconds.

If ExpressVPN is running alongside your LAN or private VPN, check its local network access and routing settings on the two PCs. [ExpressVPN LAN access guide](https://www.expressvpn.com/support/troubleshooting/restore-lan-access/)

## Pair once and reconnect

1. On the viewer, open **Chat and files** during an approved invite session and choose **Pair with this host**.
2. On the host, open **Chat and files**, verify the peer, and choose **Trust device**.
3. On the host, end the session. In **Devices**, choose the network address and select **Enable availability**, then **Done**.
4. Next time, select the host under **Paired hosts** and choose **Connect to device**. The host approves the viewing request in its existing window. No new invite is needed.

On the host, **Devices** can reopen PilixSpan at Windows sign-in. It opens as a regular desktop window and restores availability if the selected network address is assigned. Windows lock pauses availability. Unlocking restores it. To stop listening, choose **Disable availability** or close PilixSpan. **Revoke pairing** blocks a viewer's existing credential. If a host's private IP changes, the viewer can update it in **Devices** while keeping the original identity check. If the host address selected for availability changes, enable availability on its new address.

## Session behavior

PilixSpan uses TLS with a SHA-256 certificate pin and a random 128-bit secret. One-time invites use a per-invite certificate. Paired devices use a persistent host pin and an individually revocable pairing secret. The saved IP routes the connection. Windows Data Protection protects the saved device book for the current user. The host's window and tray icon show the active session.

- **Pause** stops screen capture and clears the viewer's last image. The host can resume or change the stream quality while connected. Data saver, Balanced, and Detail target up to 800 × 450, 1280 × 720, and 1920 × 1080 for widescreen displays, respectively. Display size, capture speed, and network throughput determine the realized quality and frame rate.
- The viewer can choose **Fit**, **Actual size**, or **Full screen**. Use F11 to toggle full screen or Esc to exit it.
- **Chat and files** opens inside the session window. A file offer appears there, and the recipient chooses whether and where to save it. Each file can be up to 4 MiB. Received files are never opened automatically, and existing files are kept.
- Use version 0.4 on both PCs for internet invites. Version 0.4 can also view earlier direct invites and use existing saved pairings.

## Build from source

With the .NET 10 SDK on Windows, run `dotnet build PilixSpan.csproj -c Release`. The Windows x64 package includes an app-local .NET 10 Windows Desktop runtime.

## DorsanDesk inspection

The DorsanDesk reference supplied the host and guest workflow, chat, and file exchange. PilixSpan uses its own interface and direct connection protocol. [DorsanDesk product page](https://dorsandesk.ir/)

The direct endpoint and known-host design was informed by documentation and source from these projects. [RustDesk settings](https://rustdesk.com/docs/en/self-host/client-configuration/advanced-settings/) · [TigerVNC viewer](https://tigervnc.org/doc/vncviewer.html) · [Syncthing device ID source](https://github.com/syncthing/syncthing/blob/main/lib/protocol/deviceid.go)
