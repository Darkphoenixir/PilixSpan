# PilixSpan Cloudflare relay

`worker.mjs` is a Cloudflare Worker with a Durable Object named `RelayRoom`. Each room holds one host and one viewer. The Worker checks an access key and forwards binary WebSocket messages. PilixSpan's pinned TLS handshake, pairing credentials, host approval, and session data use the encrypted stream between the two PCs. The Worker creates no screen or file storage.

## Deploy another instance

Upload `worker.mjs` as an ES module using the Workers Script Upload API. Use a Durable Object binding named `RELAY_ROOMS` with class `RelayRoom`. On the first upload only, use a migration with `new_tag` set to `v1` and `new_sqlite_classes` set to `["RelayRoom"]`. Supply a new 32-byte random, base64url-encoded value as the `RELAY_ACCESS_KEY` secret binding. Publish the Worker to an HTTPS hostname. [Cloudflare upload metadata](https://developers.cloudflare.com/workers/configuration/multipart-upload-metadata/) · [Durable Object WebSockets](https://developers.cloudflare.com/durable-objects/best-practices/websockets/)

Give each of your two PCs the same private setup JSON. Use the Worker’s HTTPS origin for `url` and its relay access key for `key`. Both fields are strings. Keep the file out of your repository and release ZIP. To rotate access, replace the Worker secret and reimport the new file on both PCs.

`GET /health` checks that the service is reachable and that its secret is configured. The authenticated WebSocket routes are under `/v1/`. Cloudflare meters Durable Object requests and can reject requests once the account reaches its limits. Start with the app’s default **Data saver** preset on relayed sessions. [Cloudflare Durable Objects pricing and limits](https://developers.cloudflare.com/durable-objects/platform/pricing/)
