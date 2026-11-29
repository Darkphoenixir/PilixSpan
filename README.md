# PilixSpan for Windows

PilixSpan shares one Windows display directly with another PC. Both PCs need an IPv4 route over the same LAN or a private VPN. The app uses no account, discovery service, or relay. Sessions are view-only and require local approval.

## Start a session

1. Extract the Windows x64 ZIP on both PCs and open `PilixSpan.exe`. Keep the `runtime` folder next to the executable.
2. On the host, select the network address the viewer can reach and the display you want to share. Choose **Create invite** and send the code privately to the viewer. The code expires after five minutes or one authenticated connection.
3. On the other PC, paste the code and choose **Connect**. The request appears in the existing PilixSpan window without opening a pop-up or bringing it to the foreground. On the host, check the viewer and choose **Allow viewing** within 45 seconds.
4. To end the session, choose **Stop sharing** on the host or **Disconnect** on the viewer. Closing or minimizing the host's sharing window also stops capture. Windows lock and sign-out end the session.

The host accepts one-time invites on TCP port `46835`. Paired availability uses TCP port `46836` on the selected address. If Windows asks about firewall access, allow it on the private network you intend to use. A guest Wi-Fi network with client isolation or a VPN without a route between the PCs can block the connection.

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
- Install version 0.3 on both PCs to pair devices. The 0.3 viewer can also open earlier invite versions.

## Build from source

With the .NET 10 SDK on Windows, run `dotnet build PilixSpan.csproj -c Release`. The Windows x64 package includes an app-local .NET 10 Windows Desktop runtime.

## DorsanDesk inspection

The DorsanDesk reference supplied the host and guest workflow, chat, and file exchange. PilixSpan uses its own interface and direct connection protocol. [DorsanDesk product page](https://dorsandesk.ir/)

The direct endpoint and known-host design was informed by documentation and source from these projects. [RustDesk settings](https://rustdesk.com/docs/en/self-host/client-configuration/advanced-settings/) · [TigerVNC viewer](https://tigervnc.org/doc/vncviewer.html) · [Syncthing device ID source](https://github.com/syncthing/syncthing/blob/main/lib/protocol/deviceid.go)
