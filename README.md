<div align="center">

<img src="docs/images/cover.jpg" alt="PilixSpan, screen sharing for Windows" width="100%">

**View a Windows display from another PC, on the same network or across the internet.**

[![Windows x64](https://img.shields.io/badge/platform-Windows%20x64-17273B?style=flat-square)](https://github.com/Darkphoenixir/PilixSpan/releases)
[![Source version 0.4.0](https://img.shields.io/badge/source-v0.4.0-006958?style=flat-square)](PilixSpan.csproj)
[![Host approval required](https://img.shields.io/badge/session-host%20approval-006958?style=flat-square)](#session-privacy)

[**Windows downloads**](https://github.com/Darkphoenixir/PilixSpan/releases) · [Screenshots](#screenshots) · [Quick start](#quick-start) · [Internet setup](#connect-across-networks)

</div>

## Screenshots

![PilixSpan live viewer with a shared design review, session chat, and a pending file offer](docs/images/live-viewer.png)

*The viewer can fit the shared screen, switch to full screen, chat, and choose whether to save an incoming file.*

| Connection dashboard | Device settings |
| :---: | :---: |
| [![PilixSpan connection dashboard with a display selector, invite entry, and saved host](docs/images/connection-dashboard.png)](docs/images/connection-dashboard.png) | [![PilixSpan Devices page showing relay setup, availability, and trusted viewers](docs/images/trusted-devices.png)](docs/images/trusted-devices.png) |
| Share a display, enter an invite, or reconnect to a paired host. | Manage relay setup, sign-in launch, availability, and pairing revocation. |

*Screenshots were captured from the Windows app using demo data. The viewer screenshot used a synthetic desktop sent through the live relay.*

## Quick start

1. Get the Windows x64 ZIP from [Releases](https://github.com/Darkphoenixir/PilixSpan/releases). Extract it on both PCs and open `PilixSpan.exe`. Keep the bundled `runtime` folder beside it.
2. On the host, select the network address and display, then choose **Create invite**. Share the invite privately. It expires after five minutes or one authenticated connection.
3. On the viewer, paste the invite and choose **Connect**. On the host, verify the request and select **Allow viewing** in the existing PilixSpan window within 45 seconds.
4. Use **Stop sharing** on the host or **Disconnect** on the viewer. Minimizing the host’s sharing window, closing it, locking Windows, or signing out also ends sharing.

### Connect across networks

Use **v0.4 or newer** on both PCs. Open **Devices → Import relay setup** and import the same private `PilixSpan-Relay-Setup.json` file on each PC. Obtain the file from the relay operator and share it privately.

On the host, select your LAN address for direct-first connections with relay fallback, or select **Internet relay only**. Create an invite and wait for the relay-ready status. Both PCs use outbound HTTPS WebSockets for this path. The [Cloudflare deployment guide](relay/README.md) explains how to run a relay and create its setup file.

### Pair once and reconnect

During an approved invite session, open **Chat and files** on the viewer and select **Pair with this host**. The host approves the pairing with **Trust device**. After the session, the host can open **Devices**, choose an address, and select **Enable availability**.

On later visits, select the host under **Paired hosts** and choose **Connect to device**. Each viewing session still requires local approval. The host can revoke a viewer from **Devices**. The viewer can update a host’s IP while keeping the same device identity check.

## Session privacy

| Path | How it connects |
| --- | --- |
| Direct | TCP over a LAN or a routed private VPN. One-time invites use port `46835` and paired availability uses port `46836`. |
| Internet relay | Both PCs make outbound HTTPS WebSocket connections to a Cloudflare Worker. The Worker forwards the encrypted stream and can see metadata such as connection timing and traffic volume. |

PilixSpan uses pinned TLS between the two PCs on either path. One-time invite secrets are randomly generated. Saved pairings use an individually revocable credential, protected by Windows Data Protection. The host’s window and tray icon show the active session, and the host can pause screen capture or stop sharing at any time.

Sessions are view-only. The viewer can choose fit, actual size, or full screen. Each file transfer is limited to 4 MiB and requires the recipient to pick a save location.

<details>
<summary><strong>Connection troubleshooting</strong></summary>

- **Direct timeout.** Keep the host invite or paired availability open. On the viewer, run the host’s **Copy TCP test** command in PowerShell. For a paired session, use `Test-NetConnection -ComputerName <host-IP> -Port 46836` with the host’s address. Check `TcpTestSucceeded`, `InterfaceAlias`, and `SourceAddress`. [Microsoft Test-NetConnection reference](https://learn.microsoft.com/en-us/powershell/module/nettcpip/test-netconnection)
- **No route.** Direct connections need a path between the two PCs. Private IPv4 addresses such as `192.168.x.x` reach their local or routed private network. Guest Wi-Fi isolation, VLAN separation, VPN routing, and firewall policy can prevent a direct connection. [Private IPv4 addresses](https://www.rfc-editor.org/rfc/rfc1918) · [WireGuard quick start](https://www.wireguard.com/quickstart/)
- **Firewall or VPN.** On a network you administer, scope the inbound rule to `PilixSpan.exe`, the required port, and the intended viewer or VPN subnet. The relay path requires outbound HTTPS WebSockets on both networks. [Windows Firewall rules](https://learn.microsoft.com/en-us/windows/security/operating-system-security/network-security/windows-firewall/rules) · [ExpressVPN LAN access guide](https://www.expressvpn.com/support/troubleshooting/restore-lan-access/)
- **Relay unavailable.** Check that both PCs imported the same private setup, that the host is online, and that the invite or paired availability is active.
- **Certificate mismatch.** Verify the responding host and ask for a fresh invite or pair again. **Waiting for approval** means the encrypted connection is open and the host can act in the existing PilixSpan window.

</details>

## Build from source

Build with the .NET 10 SDK on Windows.

```powershell
dotnet build PilixSpan.csproj -c Release
```

See [relay/README.md](relay/README.md) for the Worker deployment and its access key. Keep relay setup files separate from source and release archives.

<details>
<summary><strong>Project references</strong></summary>

The host approval, chat, and file-exchange workflow was informed by [DorsanDesk](https://dorsandesk.ir/). The direct connection and known-host design drew on [RustDesk settings](https://rustdesk.com/docs/en/self-host/client-configuration/advanced-settings/), the [TigerVNC viewer](https://tigervnc.org/doc/vncviewer.html), and [Syncthing’s device ID source](https://github.com/syncthing/syncthing/blob/main/lib/protocol/deviceid.go).

</details>
