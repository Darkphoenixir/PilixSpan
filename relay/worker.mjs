import { DurableObject } from "cloudflare:workers";

const pathPattern = /^\/v1\/([0-9a-f]{64})\/(host|viewer)$/;
const encoder = new TextEncoder();
const maxMessageBytes = 64 * 1024;

function reply(text, status) {
  return new Response(text, { status, headers: { "Cache-Control": "no-store" } });
}

function authorized(request, key) {
  const header = request.headers.get("Authorization");
  if (!key || !header || header.length !== key.length + 7 || !header.startsWith("Bearer ")) {
    return false;
  }
  const supplied = encoder.encode(header.slice(7));
  const expected = encoder.encode(key);
  return supplied.length === expected.length && crypto.subtle.timingSafeEqual(supplied, expected);
}

export default {
  async fetch(request, env) {
    const { pathname } = new URL(request.url);
    if (request.method === "GET" && pathname === "/health") {
      return reply("PilixSpan Relay v1", env.RELAY_ACCESS_KEY ? 200 : 503);
    }

    const route = pathPattern.exec(pathname);
    if (!route || request.method !== "GET") return reply("Not found", 404);
    if (!authorized(request, env.RELAY_ACCESS_KEY)) return reply("Relay authorization required", 401);
    if (request.headers.get("Upgrade")?.toLowerCase() !== "websocket") return reply("WebSocket required", 426);
    return env.RELAY_ROOMS.getByName(route[1]).fetch(request);
  },
};

export class RelayRoom extends DurableObject {
  fetch(request) {
    // The namespace is bound only to the front Worker, which validates the route and credential.
    const role = pathPattern.exec(new URL(request.url).pathname)?.[2];
    if (!role) return reply("Invalid relay route", 404);
    const host = this.openSocket("host");
    const viewer = this.openSocket("viewer");
    if (role === "host" && host) return reply("Host slot already in use", 409);
    if (role === "viewer" && (!host || viewer || host.deserializeAttachment()?.session)) {
      return reply(viewer ? "Session already in use" : "Host is not waiting", viewer ? 409 : 404);
    }

    const { 0: client, 1: server } = new WebSocketPair();
    this.ctx.acceptWebSocket(server, [role]);
    server.serializeAttachment({ role, session: null });

    if (role === "viewer") {
      const session = crypto.randomUUID();
      host.serializeAttachment({ role: "host", session });
      server.serializeAttachment({ role: "viewer", session });
      try {
        server.send("ready");
        host.send("ready");
      } catch {
        this.end(server, "Peer disconnected");
      }
    }

    return new Response(null, { status: 101, webSocket: client });
  }

  webSocketMessage(socket, message) {
    const record = socket.deserializeAttachment();
    const peer = this.partner(record);
    if (typeof message === "string" || message.byteLength > maxMessageBytes || !peer) {
      this.end(socket, "Invalid relay frame or unavailable peer");
      return;
    }
    try { peer.send(message); }
    catch { this.end(socket, "Peer unavailable"); }
  }

  webSocketClose(socket) { this.end(socket, "Peer disconnected"); }
  webSocketError(socket) { this.end(socket, "Peer unavailable"); }

  openSocket(role) {
    return this.ctx.getWebSockets(role).find(socket => socket.readyState === WebSocket.OPEN);
  }

  partner(record) {
    if (!record?.session) return undefined;
    const peer = this.openSocket(record.role === "host" ? "viewer" : "host");
    return peer?.deserializeAttachment()?.session === record.session ? peer : undefined;
  }

  end(socket, reason) {
    const peer = this.partner(socket.deserializeAttachment());
    if (peer) peer.close(1000, reason);
    if (socket.readyState === WebSocket.OPEN || socket.readyState === WebSocket.CLOSING) {
      socket.close(1000, reason);
    }
  }
}
