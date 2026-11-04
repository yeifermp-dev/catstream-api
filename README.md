# CatStream API

Small read-only HTTP API for the pet-feeder camera monitor. It replaces the backend role of the legacy Flask hub. A separate vision worker writes PostgreSQL; this process only reads those tables and proxies HLS from MediaMTX. It is meant to run on an Ubuntu server, bound to localhost, with a Cloudflare Tunnel in front.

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
dotnet publish src/CatStream.Api/CatStream.Api.csproj -c Release -o /opt/catstream-api
```

Run the published output with `dotnet /opt/catstream-api/CatStream.Api.dll`.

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
| `CATSTREAM_CAMERA_IDS` | `cam1,cam2` | Comma-separated allow-list for `/api/cameras` and the video proxy. |
| `CatStream__CameraIds` | same | ASP.NET alias. |
| `CATSTREAM_STATUS_MAX_AGE_SECONDS` | `30` | Heartbeat older than this is `offline`. `0` trusts the `connected` flag. |
| `CatStream__StatusMaxAgeSeconds` | same | ASP.NET alias. |
| `CATSTREAM_CORS_ORIGINS` | empty (no browser origins) | Comma-separated absolute origins. Applied only to `/api/*`, including video, with credentials and an explicit header list. |
| `CatStream__CorsOrigins` | same | ASP.NET alias. |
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

The listen port is **5080** on **127.0.0.1**. Startup refuses any other host. Logs are structured JSON on stdout.

## Deploy

Run the published DLL under systemd on the Ubuntu host. Keep the socket on localhost. Terminate TLS at Cloudflare and point the tunnel at the local port. Do not publish MediaMTX. Video clients call `/api/video/{cameraId}/...` on this API; the API streams HLS from `CATSTREAM_MEDIAMTX_BASE_URL`.

Example unit:

```ini
[Unit]
Description=CatStream API
After=network.target

[Service]
WorkingDirectory=/opt/catstream-api
ExecStart=/usr/bin/dotnet /opt/catstream-api/CatStream.Api.dll
Restart=on-failure
Environment=ASPNETCORE_ENVIRONMENT=Production
Environment=ASPNETCORE_URLS=http://127.0.0.1:5080
Environment=DATABASE_URL=postgres://<DB_USER>:<DB_PASSWORD>@127.0.0.1:5432/<DB_NAME>
Environment=CATSTREAM_MEDIAMTX_BASE_URL=http://localhost:8888

[Install]
WantedBy=multi-user.target
```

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
3. **Cloudflare Access JWT.** Set `CATSTREAM_CF_ACCESS_TEAM` and `CATSTREAM_CF_ACCESS_AUD`. Access adds `Cf-Access-Jwt-Assertion` when it proxies a request. Non-browser clients such as `cloudflared` send that same JWT in `cf-access-token`. If the assertion header is present it is the one that is checked, so a second header cannot replace it. `cf-access-token` is checked only when the assertion header is absent. Either token is validated against `https://<team>.cloudflareaccess.com/cdn-cgi/access/certs` (signature, issuer, audience, and expiry).
4. **Both.** When both are configured, a request must pass both checks.

`401` and `403` responses use `{ "error": "unauthorized" }`. Empty `400` and `404` responses use `{ "error": "bad request" }` and `{ "error": "not found" }`.

Browser calls to `/api/*` and `/api/video/*` are allowed only for origins listed in `CATSTREAM_CORS_ORIGINS`. The policy allows credentials and these request headers: `Authorization`, `cf-access-token`, `CF-Access-Client-Id`, `CF-Access-Client-Secret`, `Cf-Access-Jwt-Assertion`, `Range`, `If-Range`, `Accept`, and `Content-Type`. A wildcard origin or header list is not used with credentials. `/health` does not send CORS headers.

## HTTP API

JSON, camelCase.

- `GET /health`
- `GET /api/cameras`
- `GET /api/events?limit=50&before=<ISO-8601>&cameraId=<id>` (`limit` defaults to 50, maximum 200). Events are sorted by `startedAt` descending. `before` is exclusive. `confidence` is a fraction from 0 to 1, or null.
- `GET /api/stats/daily?date=YYYY-MM-DD&tz=<IANA>`
- `GET /api/video/{cameraId}/{path}` proxies MediaMTX HLS playlists and segments

Camera `name` comes from `cameras.name`. `kind` is `food` or `water` when `cameras.location` contains that word (the earlier word wins if both appear). A location with neither word returns `kind: null`. `status` is `online` when `camera_status.connected` is true and `updated_at` is within `CATSTREAM_STATUS_MAX_AGE_SECONDS` (default 30). A false `connected` flag or an older heartbeat is `offline`. No status row is `unknown`. `lastSeenAt` is `camera_status.updated_at`. `CATSTREAM_CAMERA_IDS` limits which cameras are listed and which HLS paths are proxied.

`events.cat` and `events.activity` (`eating` or `drinking`) are returned as stored. `label` is the lowercase `<cat>_<activity>` form. Daily eating and drinking counts group those columns for events whose `started_at` falls on the requested calendar date in the given IANA timezone.

`hlsUrl` is relative, for example `/api/video/cam1/index.m3u8`. Playlist segment and `URI` references are rewritten to paths under `/api/video/{cameraId}/`, including when MediaMTX wrote an absolute URL. Those entries do not point at MediaMTX.

## Schema

This service does not create or alter tables. Integration tests create a disposable copy from `tests/CatStream.Api.Tests/Fixtures/001_init.sql`.

That file is the vision worker migration `migrations/001_init.sql`, applied at worker startup and by `python -m catstream_vision migrate`. The `events_cat_check` list in this copy uses the placeholders `CatA` and `CatB` in place of the worker's real cat names.

- `cameras (id, name, location, created_at, updated_at)`
- `events (id uuid, camera_id, cat, activity, started_at, ended_at, duration_seconds, confidence, created_at)`
- `camera_status (camera_id, connected, fps, mode, model_loaded, updated_at)`

The worker stores eating and drinking sessions only. `confidence` and `endedAt` are JSON null when the worker stored null. This service does not migrate the worker database.

## Tests

```bash
export CATSTREAM_TEST_DATABASE_URL='Host=127.0.0.1;Port=5432;Username=<DB_USER>;Password=<DB_PASSWORD>;Database=<DB_NAME>'
dotnet test CatStream.slnx
```

CI runs on a self-hosted Linux runner. A PostgreSQL 16 container is published on `127.0.0.1:55433` so it does not use the runner's existing server on port 5432. There is no deploy job.
