# CatStream API

Small HTTP API for the pet-feeder camera monitor. It replaces the backend role of the legacy Flask hub. A separate vision worker writes PostgreSQL. This process reads those tables, stores push tokens and label corrections, and proxies HLS from MediaMTX. It is meant to run on an Ubuntu server, bound to localhost, with a Cloudflare Tunnel in front.

Stack: ASP.NET Core minimal APIs on the current .NET LTS (.NET 10).

## Run locally

Install the .NET 10 SDK and PostgreSQL. The API does not create tables. Point it at a database the vision worker already migrated.

```bash
export DATABASE_URL='postgres://<DB_USER>:<DB_PASSWORD>@127.0.0.1:5432/<DB_NAME>'
dotnet run --project src/CatStream.Api
```

The process listens on `http://127.0.0.1:5080`. Check `GET /health`.

`postgres://` and `postgresql://` URLs are accepted, including `sslmode`. A standard Npgsql connection string works too.

## Publish

```bash
dotnet publish src/CatStream.Api/CatStream.Api.csproj -c Release -r linux-x64 --self-contained true -o /opt/catstream-api
```

Run the published apphost, `/opt/catstream-api/CatStream.Api`. The deploy job does this publish and restart. See Deploy.

## Environment

Values wrapped as `<PLACEHOLDER>` in `src/CatStream.Api/appsettings.json` are ignored. Empty values are ignored. Environment variables override the sample file.

| Variable | Default | Purpose |
| --- | --- | --- |
| `ASPNETCORE_URLS` | `http://127.0.0.1:5080` | Listen URL. Must be `127.0.0.1` or `localhost`. |
| `CATSTREAM_URLS` | unset | Used only when `ASPNETCORE_URLS` is unset. Same loopback rule. |
| `ASPNETCORE_ENVIRONMENT` | `Production` | Standard ASP.NET environment name. `dotnet run` uses `Development` via `launchSettings.json`. |
| `DATABASE_URL` | unset | `postgres://` URL or Npgsql connection string. Required for data endpoints. |
| `CATSTREAM_CONNECTION_STRING` | unset | Used when `DATABASE_URL` is unset. |
| `ConnectionStrings__Database` | unset | ASP.NET alias used when the two variables above are unset. |
| `CATSTREAM_MEDIAMTX_BASE_URL` | `http://localhost:8888` | MediaMTX HLS origin. Never publish this port. |
| `CatStream__MediaMtxBaseUrl` | same | ASP.NET alias, lower priority than `CATSTREAM_MEDIAMTX_BASE_URL`. |
| `CATSTREAM_CAMERA_IDS` | `cam1,cam2` | Comma-separated allow-list for `/api/cameras` and the video proxy. Include `cam0` here when that camera is deployed. |
| `CatStream__CameraIds` | same | ASP.NET alias. |
| `CATSTREAM_CAMERA_KINDS` | empty | Optional `id=kind` overrides. Kind is otherwise taken from `role`, then `location`. |
| `CatStream__CameraKinds` | same | ASP.NET alias. |
| `CATSTREAM_STATUS_MAX_AGE_SECONDS` | `30` | Heartbeat older than this is `offline`. `0` trusts the `connected` flag. |
| `CatStream__StatusMaxAgeSeconds` | same | ASP.NET alias. |
| `CATSTREAM_CORS_ORIGINS` | empty (CORS off) | Optional comma-separated absolute origins. Same-origin needs none. `*` is rejected. |
| `CatStream__CorsOrigins` | same | ASP.NET alias. |
| `CATSTREAM_WEB_ROOT` | unset | Directory of an Expo web export (`index.html`, other `.html` routes, `_expo/`). Missing directories are ignored after a warning. |
| `CatStream__WebRoot` | same | ASP.NET alias, lower priority than `CATSTREAM_WEB_ROOT`. |
| `CATSTREAM_ENTRA_ENABLED` | auto | `true` or `false`. When unset, Entra turns on only if a tenant id and a client id or audience are set. |
| `CatStream__EntraEnabled` | same | ASP.NET alias. |
| `AZURE_TENANT_ID` | unset | Entra tenant id. |
| `AzureAd__TenantId` | same | ASP.NET alias. |
| `AZURE_CLIENT_ID` | unset | Entra application (client) id. |
| `AzureAd__ClientId` | same | ASP.NET alias. |
| `AZURE_AUDIENCE` | the client id, when Entra is on and this is unset | Expected access-token audience. |
| `AzureAd__Audience` | same | ASP.NET alias. |
| `CATSTREAM_CF_ACCESS_TEAM` | unset | Cloudflare Access team name, or `<team>.cloudflareaccess.com`. |
| `CatStream__CloudflareAccessTeam` | same | ASP.NET alias. |
| `CATSTREAM_CF_ACCESS_AUD` | unset | Cloudflare Access application AUD tag. |
| `CatStream__CloudflareAccessAud` | same | ASP.NET alias. |
| `CATSTREAM_ENTRA_TENANT_ID` | unset | Entra tenant id for bearer auth. Bearer auth stays off when this or the audience is empty. |
| `CatStream__EntraTenantId` | same | ASP.NET alias. |
| `CATSTREAM_ENTRA_API_AUDIENCE` | unset | Expected access-token audience, usually `api://<api-id>`. The id without `api://` is also accepted. |
| `CatStream__EntraApiAudience` | same | ASP.NET alias. |
| `CATSTREAM_ENTRA_REQUIRED_SCOPE` | `CatStream.Access` | Space-free scope that the token `scp` claim must include. |
| `CATSTREAM_SNAPSHOT_DIR` | `/var/lib/catstream/snapshots` | Directory of event JPEGs written by the vision worker. Outside the install directories. |
| `CatStream__SnapshotDir` | same | ASP.NET alias, lower priority than `CATSTREAM_SNAPSHOT_DIR`. |
| `CATSTREAM_LABELS_PATH` | unset | Path to the model's `labels.json`. Required for `GET /api/labels` and for checking a correction label. |
| `CatStream__LabelsPath` | same | ASP.NET alias, lower priority than `CATSTREAM_LABELS_PATH`. |

The listen port is **5080** on **127.0.0.1**. Startup refuses any other host. Logs are structured JSON on stdout.

## Web app

Set `CATSTREAM_WEB_ROOT` to the Expo web export directory (the folder that contains `index.html`). `CatStream__WebRoot` is the lower-priority alias. The API and the web app are then served from this process, on one origin.

When the variable is unset, no files are served from disk and existing routes stay as they are. When it is set but the directory does not exist, startup logs a warning and the process still serves only the API.

When the directory exists, `UseDefaultFiles` and `UseStaticFiles` serve that folder. `GET /` uses `index.html`. `GET /events` serves `events.html` when that file exists, and `index.html` otherwise. The same rule applies to other extensionless GET and HEAD paths. Content types come from the file extension.

`GET /api/...` and `GET /health` are never replaced by the web shell. An unknown `/api/...` path still returns the API's JSON 404, `{ "error": "not_found" }`.

HTML responses use `Cache-Control: no-cache`. Files under `_expo/static/` and other files whose names contain a long hexadecimal hash use `Cache-Control: public, max-age=31536000, immutable`.

Static files are not behind the Entra check or the origin's Cloudflare Access JWT check. Cloudflare Access in front of the tunnel already admits the browser to the hostname, and the app has to download the shell before it can sign in and call `/api`. `/api` keeps whatever authentication is configured. `/health` stays anonymous.

CORS stays off unless `CATSTREAM_CORS_ORIGINS` is set. Same-origin requests do not need it. When origins are configured, only those exact origins are allowed, credentials are allowed, and a wildcard is never used. The allowed request headers are `authorization`, `cf-access-token`, `CF-Access-Client-Id`, and `CF-Access-Client-Secret`.

The deploy job rewrites `/etc/catstream-api/env` and does not set `CATSTREAM_WEB_ROOT`. A systemd drop-in keeps the value across deploys:

```ini
# /etc/systemd/system/catstream-api.service.d/web-root.conf
[Service]
Environment=CATSTREAM_WEB_ROOT=/opt/catstream-web
```

Reload systemd and restart the service after adding it. The service account has to be able to read the directory. The unit hides home directories, so put the export on a path such as `/opt/catstream-web`.

## Deploy

A push to `main` runs the `test` job, then the `deploy` job on the same self-hosted runner (`[self-hosted, linux]`). A manual `workflow_dispatch` run from `main` does the same. Pull requests only run tests. Deploys share one concurrency group and wait their turn, so a restart is not cancelled mid-flight.

The publish is self-contained for `linux-x64` (`-r linux-x64 --self-contained true`). `actions/setup-dotnet` installs the SDK into the job's temp directory (`DOTNET_INSTALL_DIR`), and that directory is removed when the job ends. The unit starts `/opt/catstream-api/CatStream.Api`, the apphost from that publish. The apphost includes the runtime, so the service keeps running after the SDK install is gone.

### One-time server setup

On the server, from a checkout of this repo, as the runner user:

```bash
sudo bash deploy/setup-server.sh "$USER"
```

The script creates `/opt/catstream-api` (owned by that user) and `/etc/catstream-api`, installs `deploy/catstream-api.service` and `deploy/catstream-api.sudoers` (the sudoers file is checked with `visudo -cf` before it is installed, then `visudo -c` checks the full configuration), and enables `catstream-api`. It does not start the process. The first deploy writes `/etc/catstream-api/env` and starts the service. Run the same command again after the unit or sudoers template changes. If the service is already active, the script restarts it.

The unit runs as the account passed to the script, with `ExecStart=/opt/catstream-api/CatStream.Api`, `Restart=always`, `WorkingDirectory=/opt/catstream-api`, and `EnvironmentFile=/etc/catstream-api/env`. Sandboxing is `NoNewPrivileges`, `ProtectSystem=strict`, `ProtectHome`, and a private `/tmp`. `HOME` is `/var/lib/catstream-api` (`StateDirectory=`) so the process still has a writable directory. `MemoryDenyWriteExecute` stays off so the .NET JIT can emit code. The env file is mode `600`, owned by root, and is not in git.

### Secret and variables

Set the database URL with an interactive prompt. Do not put the value on the command line:

```bash
gh secret set DATABASE_URL -R yeifermp-dev/catstream-api
gh secret set CATSTREAM_EXPO_ACCESS_TOKEN -R yeifermp-dev/catstream-api
```

`DATABASE_URL` is a `postgres://` URL or an Npgsql connection string. The deploy job stops if that secret is missing. `CATSTREAM_EXPO_ACCESS_TOKEN` is optional. The deploy job does not print either value.

Optional repository variables. Each command prompts for the value. Set one only when you need it:

```bash
gh variable set CATSTREAM_MEDIAMTX_BASE_URL -R yeifermp-dev/catstream-api
gh variable set CATSTREAM_CAMERA_IDS -R yeifermp-dev/catstream-api
gh variable set CATSTREAM_CAMERA_KINDS -R yeifermp-dev/catstream-api
gh variable set CATSTREAM_WEB_ROOT -R yeifermp-dev/catstream-api
gh variable set CATSTREAM_MIGRATE -R yeifermp-dev/catstream-api
gh variable set CATSTREAM_PUSH_ENABLED -R yeifermp-dev/catstream-api
gh variable set CATSTREAM_PUSH_ACTIVITIES -R yeifermp-dev/catstream-api
gh variable set CATSTREAM_PUSH_CAMERAS -R yeifermp-dev/catstream-api
gh variable set CATSTREAM_PUSH_MIN_INTERVAL_SECONDS -R yeifermp-dev/catstream-api
gh variable set CATSTREAM_PUSH_POLL_SECONDS -R yeifermp-dev/catstream-api
gh variable set CATSTREAM_PUSH_RECEIPT_DELAY_SECONDS -R yeifermp-dev/catstream-api
gh variable set CATSTREAM_CORS_ORIGINS -R yeifermp-dev/catstream-api
gh variable set CATSTREAM_CF_ACCESS_TEAM -R yeifermp-dev/catstream-api
gh variable set CATSTREAM_CF_ACCESS_AUD -R yeifermp-dev/catstream-api
```

| Variable | If unset |
| --- | --- |
| `CATSTREAM_MEDIAMTX_BASE_URL` | `http://localhost:8888` |
| `CATSTREAM_CAMERA_IDS` | omitted; the API keeps `cam1,cam2` |
| `CATSTREAM_CAMERA_KINDS` | omitted; kind comes from role, then location |
| `CATSTREAM_WEB_ROOT` | omitted; the mobile web export is not served |
| `CATSTREAM_MIGRATE` | omitted; startup does not apply migrations |
| `CATSTREAM_PUSH_ENABLED` | omitted; push sending stays off |
| `CATSTREAM_PUSH_ACTIVITIES` | omitted; `eating` |
| `CATSTREAM_PUSH_CAMERAS` | omitted; every camera |
| `CATSTREAM_PUSH_MIN_INTERVAL_SECONDS` | omitted; `900` |
| `CATSTREAM_PUSH_POLL_SECONDS` | omitted; `15` |
| `CATSTREAM_PUSH_RECEIPT_DELAY_SECONDS` | omitted; `900` |
| `CATSTREAM_EXPO_ACCESS_TOKEN` | omitted; no Expo access token |
| `CATSTREAM_CORS_ORIGINS` | omitted; no browser origins |
| `CATSTREAM_CF_ACCESS_TEAM` | omitted; the Cloudflare Access JWT check stays off |
| `CATSTREAM_CF_ACCESS_AUD` | omitted |
| `ENTRA_TENANT_ID` | omitted; written as `CATSTREAM_ENTRA_TENANT_ID` only when non-blank. Bearer auth stays off when it is empty |
| `ENTRA_API_AUDIENCE` | omitted; written as `CATSTREAM_ENTRA_API_AUDIENCE` only when non-blank |
| `ENTRA_API_SCOPE` | omitted; written as `CATSTREAM_ENTRA_REQUIRED_SCOPE` only when non-blank. The scope then defaults to `CatStream.Access` |

`ENTRA_SPA_CLIENT_ID` is not written into the service environment. Set `CATSTREAM_CF_ACCESS_TEAM` and `CATSTREAM_CF_ACCESS_AUD` together. Each optional value is written only when non-blank. `CATSTREAM_MEDIAMTX_BASE_URL` is the exception: a blank variable still writes `http://localhost:8888`. `CATSTREAM_WEB_ROOT` is the directory of the published mobile web export. `CATSTREAM_EXPO_ACCESS_TOKEN` is a repository secret and is not printed. Every deploy writes `ASPNETCORE_URLS=http://127.0.0.1:5080`.

### Status and logs

```bash
sudo systemctl status catstream-api --no-pager
sudo journalctl -u catstream-api -n 80 --no-pager
curl -fsS --noproxy '*' http://127.0.0.1:5080/health
```

The runner user can run those `systemctl` and `journalctl` commands, and `systemctl restart catstream-api`, without a password. `/health` returns HTTP 200 when the process and the database are up. The deploy job polls that URL for about 30 seconds and fails, printing the last journal lines, if it never returns 200.

Keep the socket on localhost. Terminate TLS at Cloudflare and point the tunnel at the local port. Do not publish MediaMTX. Video clients call `/api/video/{cameraId}/...` on this API; the API streams HLS from `CATSTREAM_MEDIAMTX_BASE_URL`.

Example tunnel ingress (hostname is yours):

```yaml
ingress:
  - hostname: api.example.com
    service: http://127.0.0.1:5080
  - service: http_status:404
```

`cloudflared tunnel --url http://127.0.0.1:5080` is enough for a quick tunnel. MediaMTX stays on localhost.

## Auth modes

`/health` is always anonymous. It checks database connectivity and returns `{ "status": "ok"|"degraded", "database": "ok"|"error" }`. A failed check uses HTTP 503.

1. **Edge only (default).** Entra and the Cloudflare Access JWT check are off. Put Cloudflare Access in front of the tunnel. This process trusts that path and does not inspect tokens.
2. **Microsoft Entra ID.** Set `AZURE_TENANT_ID` and `AZURE_CLIENT_ID` or `AZURE_AUDIENCE` (or set `CATSTREAM_ENTRA_ENABLED=true` with those values). The API validates the bearer JWT with Microsoft.Identity.Web. Other routes then require `Authorization: Bearer`.
3. **Cloudflare Access JWT.** Set `CATSTREAM_CF_ACCESS_TEAM` and `CATSTREAM_CF_ACCESS_AUD`. Access forwards the application JWT to the origin in `Cf-Access-Jwt-Assertion`. Non-browser clients send that same JWT in `cf-access-token`, and this process accepts that header too. When both headers are present, only `Cf-Access-Jwt-Assertion` is validated, so the second header cannot replace the token Access attached. The `CF_Authorization` cookie and query strings are not accepted. Validation requires the team issuer (`https://<team>.cloudflareaccess.com`), the configured audience, a signature checked against `https://<team>.cloudflareaccess.com/cdn-cgi/access/certs`, and a current lifetime. Malformed tokens are rejected.
4. **Both.** When both the older Entra settings and Cloudflare Access are configured, a request must pass both checks. The bearer mode below is different: either check is enough.

## Entra bearer or Cloudflare Access

GitHub Actions variables `ENTRA_TENANT_ID`, `ENTRA_API_AUDIENCE`, and `ENTRA_API_SCOPE` are written into the service environment as `CATSTREAM_ENTRA_TENANT_ID`, `CATSTREAM_ENTRA_API_AUDIENCE`, and `CATSTREAM_ENTRA_REQUIRED_SCOPE`. `ENTRA_SPA_CLIENT_ID` is for the web client. This process does not read it. `CATSTREAM_ENTRA_REQUIRED_SCOPE` defaults to `CatStream.Access` when it is unset. A full scope URI is reduced to the part after the last `/` before it is compared with the token `scp` claim, which carries only that short name. `CatStream__EntraTenantId`, `CatStream__EntraApiAudience`, and `CatStream__EntraRequiredScope` are the lower-priority aliases.

If the tenant id or the audience is empty, or the tenant id is not a UUID, bearer auth stays off. Startup logs one information line, `entra bearer auth disabled`, and the process still starts. The older `AZURE_TENANT_ID` mode and the Cloudflare Access check are unchanged in that case.

When the tenant id and audience are set, bearer auth is on for every `/api` route, including `/api/video/` and `/api/events/{id}/snapshot`. `/health` and the web shell stay anonymous. A token is accepted when its issuer and metadata address are `https://login.microsoftonline.com/<tenant>/v2.0`, the signature matches the OIDC signing keys, the lifetime is current, and the audience is either `CATSTREAM_ENTRA_API_AUDIENCE` or the API client id formed by removing a leading `api://`. The `scp` claim must contain the required scope as a space-separated value. A token with only `roles` and no `scp` is rejected.

The same routes also accept a Cloudflare Access JWT when `CATSTREAM_CF_ACCESS_TEAM` and `CATSTREAM_CF_ACCESS_AUD` are set. One success is enough: a valid bearer token or a valid Access token. This replaces the older "both required" behavior only while the new tenant and audience variables are set. Startup logs `auth modes:` with entra bearer, cloudflare access, and legacy entra each `on` or `off`. If entra bearer is on and Cloudflare Access is not configured, startup warns and names `CATSTREAM_CF_ACCESS_TEAM` and `CATSTREAM_CF_ACCESS_AUD` only.

The deploy job reads GitHub Actions variables `CF_ACCESS_TEAM_DOMAIN` and `CF_ACCESS_AUD`, and writes them to `CATSTREAM_CF_ACCESS_TEAM` and `CATSTREAM_CF_ACCESS_AUD` when both are non-blank. The older variables `CATSTREAM_CF_ACCESS_TEAM` and `CATSTREAM_CF_ACCESS_AUD` are still read when the new pair is blank. In the Cloudflare Zero Trust dashboard, the team domain is on **Zero Trust → Settings → Custom Pages** (the `<team>.cloudflareaccess.com` value, or the team name alone). The AUD tag is the Application Audience (AUD) tag on **Zero Trust → Access → Applications → the application → Overview**.

A rejected `/api` call returns HTTP 401 `{ "error": "unauthorized" }` and `WWW-Authenticate: Bearer`. One information line, `api auth rejected:`, gives the reason: `no header`, `invalid token`, `wrong audience`, or `missing scope`. The token is not logged.

`/api/video/` and `/api/events/{id}/snapshot` also accept the bearer token in the `access_token` query parameter, for players and image tags that cannot set a header. Other routes ignore that parameter. The value is removed before a video request is forwarded upstream, and request logs record the path without the query. When that query token is what authorized the playlist request, the proxy adds the same `access_token` to segment, variant, and key URIs inside the `.m3u8` response, so a player that cannot send headers can keep requesting media. A request authorized by the `Authorization` header does not get that query added. Putting a bearer token in a query string or in a playlist can leak it through browser history, Referer headers, and intermediary logs. Prefer the `Authorization` header when the client can set it.

When `CATSTREAM_CORS_ORIGINS` is set, `Authorization` is already an allowed request header, along with the Access headers. Origins still come only from that variable.

Cloudflare Access in front of the tunnel still runs before this process sees the request. An Entra bearer token does not satisfy that edge check. After bearer validation is confirmed, the Access application needs a Bypass policy, or a Service Auth policy for non-browser clients, that covers the API paths. Until that policy exists, clients must still pass Access at the edge, and this process will accept the Access JWT without an Entra token.

To verify: call `GET /api/labels` with `Authorization: Bearer` and expect a response other than 401 when the token is valid. Repeat with only `Cf-Access-Jwt-Assertion` or `cf-access-token` and expect the same. Call `/api/events` with `access_token` in the query and expect 401. Call `/api/video/<camera>/index.m3u8?access_token=...` and expect the token not to appear on the media origin request.

## HTTP API

JSON, camelCase.

- `GET /health`
- `GET /api/cameras`
- `GET /api/events?limit=50&before=<ISO-8601>&cameraId=<id>` (`limit` defaults to 50, maximum 200). Events are sorted by `startedAt` descending. `before` is exclusive: a row is included only when `startedAt` is strictly earlier than that timestamp.
- `GET /api/events/{id}` returns one event in the same shape as a list row.
- `DELETE /api/events/{id}` removes that event. `{id}` must be a uuid. Success is HTTP 204. An unknown event is HTTP 404. A value that is not a uuid is HTTP 400.
- `DELETE /api/events?confirm=all` removes every event and returns `{ "deleted": n }`. Without `confirm=all` the response is HTTP 400 and nothing is deleted.
- `GET /api/labels` returns `{ "labels": [ ... ] }` in `labels.json` order.
- `GET /api/events/{id}/snapshot` returns the event JPEG.
- `PUT /api/events/{id}/correction` stores a label, or `skip` or `unclear`.
- `GET /api/stats/daily?date=YYYY-MM-DD&tz=<IANA>`
- `GET /api/video/{cameraId}/{path}` proxies MediaMTX HLS playlists and segments
- `GET /api/push/web/vapid-public-key`
- `POST /api/push/web/subscriptions`
- `DELETE /api/push/web/subscriptions`

Camera `name` comes from `cameras.name`. `kind` is `food`, `water`, or `room`. A `cameras.role` value of one of those words wins. Otherwise the earliest of those words in `cameras.location` wins. A location with none of them returns `kind: null`. `CATSTREAM_CAMERA_KINDS` overrides both, as comma-separated `id=kind` entries (`food`, `water`, or `room`). Kinds are not chosen from the camera id. `status` is `online` when `camera_status.connected` is true and `updated_at` is within `CATSTREAM_STATUS_MAX_AGE_SECONDS` (default 30). A false `connected` flag or an older heartbeat is `offline`. No status row is `unknown`. `lastSeenAt` is `camera_status.updated_at`. `CATSTREAM_CAMERA_IDS` limits which cameras are listed and which HLS paths are proxied.

`events.cat` and `events.activity` are returned as stored, including a room-view activity of `present`. `label` is the lowercase `<cat>_<activity>` form. `confidence` is a number from 0 to 1, or null. Each event also includes `predictedLabel`, `snapshotConfidence`, `hasSnapshot`, and `correction`. `predictedLabel` and `snapshotConfidence` come from the worker columns `predicted_label` and `snapshot_confidence` when those columns exist, and are null otherwise. `hasSnapshot` is true when `snapshot_path` is present and not blank. The path itself is never returned. `correction` is `{ "label", "status", "updatedAt" }` or null. Daily eating and drinking counts group `cat` and `activity` for events whose `started_at` falls on the requested calendar date in the given IANA timezone. `present` rows are not included in either count, and a cat with only `present` rows is omitted. A correction does not change those counts.

`/api` error responses use a small JSON body. Authentication failures return `{ "error": "unauthorized" }` for 401 and 403. An unknown `/api` path returns `{ "error": "not_found" }`. A malformed `/api` request returns `{ "error": "bad_request" }` when the handler does not already include a more specific reason. Validation failures keep that short reason in the same `error` field, for example `limit must be between 1 and 200`.

`hlsUrl` is relative, for example `/api/video/cam1/index.m3u8`. Playlist references are rewritten so a browser or app that resolves a relative segment, a root-relative path, or an absolute MediaMTX URL, still requests it through this proxy. Query strings are kept in both directions.

MediaMTX v1.18 and later answers `index.m3u8` with `302 Location: /{camera}/index.m3u8?cookieCheck=1` and `Set-Cookie: cookieCheck=1`. The follow-up sets `hlsSession` when that cookie is present, and otherwise puts `session` on playlist URIs. Variant playlists, `init.mp4`, and segments do not redirect; without `hlsSession` or `session` they are rejected. The proxy finishes that cookie check itself, so the browser receives the playlist. It forwards only the `cookieCheck` and `hlsSession` cookies, and any cookie it returns uses `Path=/api/video/{cameraId}/`. A `Location` from the origin is not sent to the client. No new setting controls this.

## Event corrections

`GET /api/labels` reads `CATSTREAM_LABELS_PATH`. `CatStream__LabelsPath` (`CatStream:LabelsPath`) is the lower-priority alias. The placeholder `<LABELS_PATH>` in appsettings is ignored. The file is read on each request, not cached at startup. A relative path is resolved from the process working directory, not from the content root. The file may be a JSON array of strings, or an object with a `classes` array of strings. Other fields on that object are ignored. An object with a `labels` array is also accepted. Order is the array order. The handler does not contain a built-in label list. When the path is unset, the file cannot be read, the JSON is invalid, or the label list is missing or empty, the response is HTTP 503 `{ "error": "labels are unavailable" }`. The response does not include the filesystem path. The log names the reason (`not configured`, `file not found`, `permission denied`, `invalid JSON`, `wrong shape or empty`, or `file is too large`) and the path. It does not include the file contents.

`PUT /api/events/{id}/correction` accepts `{ "label": "<one of labels>" }` or `{ "status": "skip" }` or `{ "status": "unclear" }`. A label is stored with status `labeled`. `skip` and `unclear` store a null label. Sending both a label and a status is rejected. An unknown label is HTTP 400 `{ "error": "unknown label" }`. An unknown event is HTTP 404. The same event is updated in place. The response is the stored correction: `{ "label", "status", "updatedAt" }`. `skip` and `unclear` do not need the labels file. Checking a label does. This route does not read the snapshot directory.

A label that cannot be checked returns HTTP 503 `{ "error": "labels are unavailable" }`. The log category `CatStream.Labels` says `labels file is unavailable:` and the reason (`not configured`, `file not found`, `permission denied`, `invalid JSON`, `wrong shape or empty`, or `file is too large`) and the path. It does not include the file contents. A database failure returns HTTP 503 `{ "error": "database unavailable" }`. The log category `CatStream.Corrections` says `correction upsert failed:` and one of `database is not configured`, `DB unreachable`, `permission denied on <table>`, `relation missing <table>`, or `database error`. The log does not include the submitted label or other row values. This API does not write `schema_migrations`. Confirm the table and grants with `SELECT to_regclass('public.event_corrections');` and `\dp event_corrections` plus `\dp event_corrections_id_seq`. The role that is not the table owner needs:

```sql
GRANT SELECT, INSERT, UPDATE ON event_corrections TO <API_ROLE>;
GRANT USAGE ON SEQUENCE event_corrections_id_seq TO <API_ROLE>;
GRANT SELECT ON events TO <API_ROLE>;
```

`003_event_corrections.sql` applies the first two when a role named `api_role` exists. `SELECT` on `events` is not granted here; it is the same read access the rest of `/api` already uses.

`GET /api/events/{id}/snapshot` returns `image/jpeg` with `Cache-Control: private`. `{id}` is the event uuid. The stored path is relative to `CATSTREAM_SNAPSHOT_DIR` (default `/var/lib/catstream/snapshots`, the directory the worker writes, outside the install directories). The file is served only when every path component stays inside that directory. `..`, an absolute path, and a symlink that resolves outside the directory are rejected with HTTP 400 `{ "error": "invalid snapshot" }`. A missing column, a blank path, a missing file, and a directory are HTTP 404. The body never includes the filesystem path.

The API service user needs read (`r`) on the snapshot files and read and execute (`r-x`) on the directories under `/var/lib/catstream/snapshots`, plus execute (`x`) on `/var/lib/catstream`. The snapshot root is setgid mode `2750`, directories under it stay in the shared group, and files are mode `0640`. Membership in that shared group provides the access. No write access is needed to read a snapshot, and no access to `/opt` paths is needed. If a directory or file denies access, the snapshot request returns HTTP 404, not HTTP 500. The process logs that failure once for the request, and the log line does not include the filesystem path.

Deleting an event also tries to unlink its snapshot. The path check is the same one the snapshot route uses, so a stored path cannot escape the snapshot directory. Unlink needs write on the directory. With mode `2750` the shared group can read and search but not unlink, so the delete often leaves the file behind. That failure is logged once, without the file contents, and the HTTP delete still succeeds. The recommended fix is for the worker, which owns the directory, to delete snapshot files whose event row is gone. That keeps mode `2750`. Giving the shared group write on the snapshot directories (mode `2770`, setgid kept, files still `0640`) lets this process unlink them instead, and is the wider option.

The deploy job rewrites `/etc/catstream-api/env` and does not set these variables. Keep them in a systemd drop-in:

```ini
# /etc/systemd/system/catstream-api.service.d/corrections.conf
[Service]
Environment=CATSTREAM_SNAPSHOT_DIR=/var/lib/catstream/snapshots
Environment=CATSTREAM_LABELS_PATH=<LABELS_PATH>
```

Reload systemd and restart the service after adding it. Omit `CATSTREAM_SNAPSHOT_DIR` to use the default above.

Corrections are stored by `src/CatStream.Api/Migrations/003_event_corrections.sql`. Startup applies that file when `event_corrections` is absent and `DATABASE_URL` is set, including when `CATSTREAM_MIGRATE` is false. The statement is `CREATE TABLE IF NOT EXISTS` plus `CREATE INDEX IF NOT EXISTS`, with a foreign key to `events (id)`. It is safe to run again. If the database role cannot create the table, startup logs `event_corrections is missing and was not created` with the SQLSTATE and does not stop. `PUT /api/events/{id}/correction` then returns HTTP 503 `{ "error": "event_corrections is unavailable" }`.

To create it immediately, replace `<EVENTS_OWNER>`, `<API_ROLE>`, and `<WORKER_ROLE>` in `db/manual/create_event_corrections.sql`, then run:

```bash
psql 'postgres://<DB_USER>:<DB_PASSWORD>@<DB_HOST>:<DB_PORT>/<DB_NAME>' -v ON_ERROR_STOP=1 -f db/manual/create_event_corrections.sql
```

`<EVENTS_OWNER>` is the role that owns `events` (the role that applies the vision worker migrations). That role should own `event_corrections`. `<API_ROLE>` needs `SELECT`, `INSERT`, and `UPDATE` on the table and `USAGE` on `event_corrections_id_seq`. `<WORKER_ROLE>` needs `SELECT` only. The worker reads corrections and does not write them.

The migrate command still applies `002_push.sql`, then this file, then `004_web_push.sql`, then `005_event_delete.sql`. It is safe to run again. `events.id` is `uuid`, and `event_corrections.event_id` is that same `uuid`. `GET /api/events/{id}`, `DELETE /api/events/{id}`, the snapshot route, and the correction route accept it. Deleting an event deletes its correction through `ON DELETE CASCADE`. `DELETE /api/events?confirm=all` runs in one transaction.

The worker migration `003_event_snapshots.sql` adds `events.snapshot_path text` (relative to the snapshot directory), `events.predicted_label text`, and `events.snapshot_confidence real`. This service does not create those columns. When any of them is absent, event reads still succeed, `hasSnapshot` is false, and the snapshot route returns HTTP 404. The worker migration does not grant on `event_corrections`.

The role that runs startup or the migrate command owns `event_corrections`. `db/manual/create_event_corrections.sql` sets the owner to the role that owns `events`. The migration also applies the grants below when roles named `api_role` and `worker_role` already exist. For any other role name, run:

```sql
GRANT SELECT, INSERT, UPDATE ON event_corrections TO <API_ROLE>;
GRANT USAGE ON SEQUENCE event_corrections_id_seq TO <API_ROLE>;
GRANT SELECT ON event_corrections TO <WORKER_ROLE>;
```

`<API_ROLE>` is the role this process uses. `<WORKER_ROLE>` is the vision worker role. The worker only needs to read corrections so it can keep snapshots that have one. The API role does not receive `DELETE` on `event_corrections`. Cascade delete uses the foreign key.

`events` is created by the worker, and this process otherwise only needs `SELECT` on the worker tables. Deleting an event also needs:

```sql
GRANT DELETE ON TABLE events TO <API_ROLE>;
```

`005_event_delete.sql` applies that grant when a role named `api_role` exists and the role running the migration owns `events` or is a superuser. It does not change the worker schema and does not require a worker-repo migration. If the API role is not the owner of `events`, the owner runs the statement above. Until that grant exists, delete routes return HTTP 503.

## Push notifications

The mobile app registers an Expo push token with this API. Delivery is off until `CATSTREAM_PUSH_ENABLED=true`. The sender then polls `events` for rows newer than a stored cursor. The first poll records the cursor and does not notify for rows that already exist. Later rows can send a notification. If no token is registered, the cursor still advances, so a later registration does not receive that backlog.

By default only `eating` events are sent, for every camera. A `present` row is not notified. `CATSTREAM_PUSH_ACTIVITIES` can be `eating`, `drinking`, or both. `CATSTREAM_PUSH_CAMERAS` limits the camera ids. Each event id is sent at most once. The same cat is not notified again until `CATSTREAM_PUSH_MIN_INTERVAL_SECONDS` has passed (default 900). The text is `<cat> is <activity>`, for example an eating row becomes `<cat> is eating`. The data payload is `{ "eventId", "cameraId" }`.

Tokens and Web Push subscriptions are stored in API-owned tables from `src/CatStream.Api/Migrations/002_push.sql` and `src/CatStream.Api/Migrations/004_web_push.sql`. Those files do not change the vision worker schema. `004_web_push.sql` does not alter `event_corrections`. Apply the migrations once before enabling push:

```bash
DATABASE_URL='postgres://<DB_USER>:<DB_PASSWORD>@127.0.0.1:5432/<DB_NAME>' /opt/catstream-api/CatStream.Api migrate
```

`CATSTREAM_MIGRATE=true` runs `002_push.sql`, then `003_event_corrections.sql`, then `004_web_push.sql`, then `005_event_delete.sql` on startup. It is safe to run again. The API role needs `SELECT` on the worker tables and `DELETE` on `events`. See Event corrections for that grant. The migrate command needs `CREATE` on schema `public` (a read-only role cannot create tables). If that role owns the new tables, it already has the rights it needs. If a different role serves the API, grant:

```sql
GRANT SELECT, INSERT, UPDATE, DELETE ON push_tokens TO <DB_USER>;
GRANT SELECT, UPDATE ON push_state TO <DB_USER>;
GRANT SELECT, INSERT ON push_sent TO <DB_USER>;
GRANT SELECT, INSERT, DELETE ON push_tickets TO <DB_USER>;
GRANT SELECT, INSERT, UPDATE, DELETE ON web_push_subscriptions TO <DB_USER>;
GRANT USAGE, SELECT ON SEQUENCE web_push_subscriptions_id_seq TO <DB_USER>;
```

The process also needs outbound HTTPS to Expo's push API at `https://exp.host/--/api/v2/push/send` and `https://exp.host/--/api/v2/push/getReceipts`. Set `CATSTREAM_EXPO_ACCESS_TOKEN` when the Expo project uses enhanced push security. Tickets that come back `DeviceNotRegistered`, and receipts with that error, disable the token. Receipts are checked after `CATSTREAM_PUSH_RECEIPT_DELAY_SECONDS` (default 900).

`POST /api/push/tokens` with `{ "token", "platform" }` inserts or updates a token. `platform` is `ios` or `android`. The token must look like `ExponentPushToken[...]` or `ExpoPushToken[...]`. `DELETE /api/push/tokens/{token}` removes it. Both routes use the same authentication as the rest of `/api`. Native clients send `cf-access-token` or `Cf-Access-Jwt-Assertion`. An Entra bearer token is required when that mode is on. There is no anonymous push route.

The deploy job rewrites `/etc/catstream-api/env` and does not set these variables. Keep them in a systemd drop-in so the next deploy leaves them in place.

| Variable | Default | Purpose |
| --- | --- | --- |
| `CATSTREAM_MIGRATE` | `false` | Apply `002_push.sql`, then `003_event_corrections.sql`, then `004_web_push.sql`, then `005_event_delete.sql` on startup. |
| `CatStream__Migrate` | same | ASP.NET alias. |
| `CATSTREAM_PUSH_ENABLED` | `false` | Poll events and send Expo notifications. |
| `CatStream__PushEnabled` | same | ASP.NET alias. |
| `CATSTREAM_PUSH_ACTIVITIES` | `eating` | Comma-separated `eating` and/or `drinking`. |
| `CatStream__PushActivities` | same | ASP.NET alias. |
| `CATSTREAM_PUSH_CAMERAS` | empty (all cameras) | Comma-separated camera ids. |
| `CatStream__PushCameras` | same | ASP.NET alias. |
| `CATSTREAM_PUSH_MIN_INTERVAL_SECONDS` | `900` | Minimum gap between notifications for one cat. `0` disables the gap. |
| `CatStream__PushMinIntervalSeconds` | same | ASP.NET alias. |
| `CATSTREAM_PUSH_POLL_SECONDS` | `15` | How often the sender looks for new rows. |
| `CatStream__PushPollSeconds` | same | ASP.NET alias. |
| `CATSTREAM_PUSH_RECEIPT_DELAY_SECONDS` | `900` | How long to wait before asking Expo for receipts. |
| `CatStream__PushReceiptDelaySeconds` | same | ASP.NET alias. |
| `CATSTREAM_EXPO_ACCESS_TOKEN` | unset | Optional Expo access token. Sent as `Authorization: Bearer`. |
| `CatStream__ExpoAccessToken` | same | ASP.NET alias. |

## Web Push

Web Push (VAPID) is off until `CATSTREAM_WEBPUSH_ENABLED=true`. It uses the same poll, cursor, activity filter, camera filter, and per-cat minimum interval as native push. `present` is never sent. The sender runs when native push is enabled, when Web Push is enabled, or when both are enabled. A row is recorded in `push_sent` after a delivery attempt, so the two channels share one interval.

The notification JSON is `{ "title": "CatStream", "body": "<cat> is <activity>", "url": "/events", "eventId": "<event uuid>", "tag": "event-<event uuid>" }`. `title` and `body` match the Expo message. `eventId` is the event uuid string. The Web Push `Topic` header is that uuid without hyphens. TTL is 3600 seconds. Urgency is `normal`. The body is encrypted with RFC 8291 `aes128gcm` and signed with RFC 8292 VAPID (`ClosureOSS.WebPush`).

`GET /api/push/web/vapid-public-key` returns `{ "publicKey": "<base64url>" }` when Web Push is enabled. When it is disabled, the same route returns HTTP 404 and `{ "enabled": false }`. `POST` and `DELETE` use that same 404 while the feature is off.

`POST /api/push/web/subscriptions` accepts `PushSubscription.toJSON()`: `{ "endpoint", "keys": { "p256dh", "auth" } }`. `endpoint` must be an absolute `https` URL with no user info. `p256dh` is a base64url uncompressed P-256 point. `auth` is a base64url 16-byte secret. The row is stored for the caller. A new endpoint returns 201. The same caller updating that endpoint returns 200 and clears `failure_count`. Another caller's endpoint returns 409 `{ "error": "endpoint is already registered" }`.

`DELETE /api/push/web/subscriptions` with `{ "endpoint" }` returns 204 when that caller's row is removed, and 204 when the endpoint is already gone. An endpoint owned by someone else returns 404 `{ "error": "not_found" }` and stays in place.

Both writes use the same `/api` authentication as the rest of the API. The stored `user_key` is the caller identity, used only to scope subscribe and unsubscribe. Delivery stays a broadcast, as with `push_tokens`, which has no per-user column. When the request principal is authenticated, the key is the Entra `oid` claim, or `sub` when `oid` is absent. Otherwise the key is the Access JWT `sub` claim, or `email` when `sub` is absent. The value is read from `Cf-Access-Jwt-Assertion`, or from `cf-access-token` when that is the only header. The `CF_Authorization` cookie is ignored. A missing identity returns 401. The key, the endpoint, and the key material are not written to logs.

A push service response of 404 or 410 deletes that subscription. Any other send error increments `failure_count` and logs the subscription id and status code. A successful send sets `last_success_at` and clears `failure_count`.

Startup fails with a message that names the missing or invalid setting when Web Push is enabled and the public key, private key, or subject is missing or does not form a P-256 pair. Disabled Web Push ignores those settings. The private key is never logged and is not part of this repository.

| Variable | Default | Purpose |
| --- | --- | --- |
| `CATSTREAM_WEBPUSH_ENABLED` | `false` | Accept subscriptions and send Web Push from the shared poll. |
| `CatStream__WebPushEnabled` | same | ASP.NET alias. |
| `CATSTREAM_VAPID_PUBLIC_KEY` | unset | Base64url uncompressed P-256 public key. Returned by the public-key route. |
| `CatStream__VapidPublicKey` | same | ASP.NET alias. |
| `CATSTREAM_VAPID_PRIVATE_KEY` | unset | Base64url 32-byte private scalar, or a PEM EC private key. Ignored when the file below is set. |
| `CatStream__VapidPrivateKey` | same | ASP.NET alias. |
| `CATSTREAM_VAPID_PRIVATE_KEY_FILE` | unset | Preferred private-key source. PEM or a one-line base64url scalar. Mode `0600`, owned by the service account. |
| `CatStream__VapidPrivateKeyFile` | same | ASP.NET alias. |
| `CATSTREAM_VAPID_SUBJECT` | unset | `mailto:<ADMIN_EMAIL>` or an absolute http(s) URL. Sent as the VAPID `sub` claim. |
| `CatStream__VapidSubject` | same | ASP.NET alias. |

Generate a key pair and keep the private value in a mode `0600` file:

```bash
npx web-push generate-vapid-keys --json
umask 077
install -m 600 /dev/null /etc/catstream-api/vapid-private.pem
# Write the privateKey value into that file, then:
chmod 600 /etc/catstream-api/vapid-private.pem
```

An OpenSSL P-256 private key is accepted in the same file. This prints only the matching public key:

```bash
umask 077
openssl ecparam -name prime256v1 -genkey -noout -out /etc/catstream-api/vapid-private.pem
chmod 600 /etc/catstream-api/vapid-private.pem
openssl ec -in /etc/catstream-api/vapid-private.pem -pubout -conv_form uncompressed -outform DER \
  | tail -c 65 | openssl base64 -A | tr '+/' '-_' | tr -d '='
```

`0400` is also accepted. Group or world permissions are rejected. A relative path is resolved from the process working directory; an absolute path is clearer. The deploy job rewrites `/etc/catstream-api/env` and does not set these variables, so a systemd drop-in keeps them across deploys:

```ini
# /etc/systemd/system/catstream-api.service.d/web-push.conf
[Service]
Environment=CATSTREAM_WEBPUSH_ENABLED=true
Environment=CATSTREAM_VAPID_PUBLIC_KEY=<VAPID_PUBLIC_KEY>
Environment=CATSTREAM_VAPID_PRIVATE_KEY_FILE=/etc/catstream-api/vapid-private.pem
Environment=CATSTREAM_VAPID_SUBJECT=mailto:<ADMIN_EMAIL>
```

Web Push delivery is outbound HTTPS from this process to the endpoint stored on each subscription. Push services do not call this API. The routes stay under `/api` and use the existing Entra and Cloudflare Access checks. Access does not need a bypass, a service token, or an inbound allow rule for push delivery. In the default edge-only setup, Access still forwards `Cf-Access-Jwt-Assertion`, and this process reads the identity claim from that header. When `CATSTREAM_CF_ACCESS_TEAM` and `CATSTREAM_CF_ACCESS_AUD` are set, the existing middleware validates the token before the claim is used. The host needs outbound HTTPS to each subscription's push-service origin, in addition to the Expo push API when native push is on.

## Schema

This service does not create or alter the vision worker tables. Integration tests create a disposable copy from `tests/CatStream.Api.Tests/Fixtures/001_init.sql`.

That file is the vision worker migration `migrations/001_init.sql`, applied at worker startup and by `python -m catstream_vision migrate`. The `events_cat_check` list in this copy uses the placeholders `CatA` and `CatB` in place of the worker's real cat names.

- `cameras (id, name, location, created_at, updated_at)`
- `events (id uuid, camera_id, cat, activity, started_at, ended_at, duration_seconds, confidence, created_at)`
- `camera_status (camera_id, connected, fps, mode, model_loaded, updated_at)`

The worker stores eating and drinking sessions, and may store room-view `present` sessions. `confidence` is a number from 0 to 1, or null when the worker stored null. `endedAt` is JSON null when the worker stored null. This service does not migrate the worker database.

The worker migration `003_event_snapshots.sql` may add `events.snapshot_path text` (a path relative to `CATSTREAM_SNAPSHOT_DIR`), `events.predicted_label text`, and `events.snapshot_confidence real`. This service reads those columns when they exist. `snapshot_path` is not part of the JSON. `event_corrections` is created by this service. See Event corrections.

## Tests

```bash
export CATSTREAM_TEST_DATABASE_URL='Host=127.0.0.1;Port=5432;Username=<DB_USER>;Password=<DB_PASSWORD>;Database=<DB_NAME>'
dotnet test CatStream.slnx
```

CI runs on a self-hosted Linux runner. A PostgreSQL 16 container is published on `127.0.0.1:55433` so it does not use the runner's existing server on port 5432. Pushes to `main` deploy after this job passes. See Deploy.
