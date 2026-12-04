# AQUAWISE backend and IoT

IoT smart water monitoring, leak detection and maintenance management. ACLC College of Mandaue capstone 2026. The full spec is [AQUAWISE PRD.pdf](AQUAWISE%20PRD.pdf).

This repo holds the backend lead's part: the server stack, the API, the database and the ESP32 firmware.

```
ESP32 nodes ──MQTT/TLS :8883──► Mosquitto ──► API (ASP.NET Core) ──► PostgreSQL
                                               ▲
Vue web app / Flutter app ──HTTPS :443──► Caddy
```

## What's here

| Path | What |
|---|---|
| [docker-compose.yml](docker-compose.yml) | The four services: `db`, `mqtt`, `api`, `proxy`. Same file on the VM and the laptop fallback |
| [backend/](backend/) | ASP.NET Core API (.NET 10): SQL migrations, auth, CRUD APIs, MQTT ingestion, tests |
| [backend/Aquawise.Api/Data/Migrations/](backend/Aquawise.Api/Data/Migrations/) | The schema (31 tables) and rig seed data, applied on API startup |
| [docs/schema-review.md](docs/schema-review.md) | Review of PRD §7: what changed and why, and decisions for the team |
| [mqtt/config/](mqtt/config/) | Mosquitto: TLS listener, per-device passwords, topic ACL |
| [proxy/Caddyfile](proxy/Caddyfile) | HTTPS (Let's Encrypt), routes `/api`, `/hubs`, web app |
| [firmware/](firmware/) | ESP32 node firmware (PlatformIO): NODE-01 utility, NODE-02 zones |
| [infra/vm/bootstrap.sh](infra/vm/bootstrap.sh), [docs/vm-setup.md](docs/vm-setup.md) | Cloud VM setup runbook |
| [scripts/](scripts/) | Secrets, broker users, device credentials, cert sync, ACL test, backups |

## Run it

**On the VM:** follow [docs/vm-setup.md](docs/vm-setup.md).

**API on your laptop** (needs the .NET 10 SDK and Docker Desktop):

```bash
cp .env.example .env    # set POSTGRES_PASSWORD and MQTT_BACKEND_PASSWORD to aquawise-dev
scripts/init-env.sh && scripts/gen-dev-certs.sh localhost && scripts/mqtt-init.sh
docker compose -f docker-compose.yml -f docker-compose.dev.yml up -d db mqtt
cd backend/Aquawise.Api && dotnet run
```

Then open http://localhost:5080/scalar (or the port `dotnet run` prints). Sign in with `admin@aquawise.local` / `Admin12345!` (development only).

**Tests:** `cd backend && dotnet test`

**Firmware:** see [firmware/platformio.ini](firmware/platformio.ini). Copy `include/secrets.example.h` to `include/secrets.h`, fill it in, then `pio run -e node02 -t upload`.

## API (Day 1)

Interactive reference: `/scalar`. OpenAPI document: `/openapi/v1.json`.

| Area | Endpoints | Who |
|---|---|---|
| Auth | `POST /api/auth/login`, `/refresh`, `/logout`; `GET/PUT /api/me`; `PUT /api/me/password` | everyone |
| Users | `GET/POST /api/users`, `GET/PUT /api/users/{id}`, `POST …/deactivate`, `…/reactivate` | Admin |
| Facilities, zones | `GET /api/facilities`, `GET /api/facilities/{id}/zones`, `GET /api/zones/{id}` | all (own facilities) |
| | `POST/PUT` facilities and zones | Admin |
| Equipment | `GET /api/equipment`, `/{id}`, `/by-qr/{code}`, `/{id}/qr` (PNG label) | all (own facilities) |
| | `POST/PUT /api/equipment` | Admin |
| Devices | `GET/POST /api/devices`, `GET/PUT /{id}`, `GET/POST /{id}/channels`, `PUT /{id}/channels/{channelId}` | Admin |
| | `GET /api/devices/health` (status strip) | Admin, FM, Supervisor |
| Health | `GET /health` (database + MQTT state) | anonymous |

Conventions (PRD §6.4, §7.1):
- JSON is camelCase.
- Enums are `UPPER_SNAKE`, in JSON and in query filters.
- Lists take `page`, `pageSize`, `sort` (`-name` for descending) and `q`.
- Errors are RFC 7807 problem details with a stable `code`, e.g. `VALIDATION_FAILED`, `DUPLICATE`, `INVALID_CREDENTIALS`, `ACCOUNT_INACTIVE`.

Configuration changes (users, facilities, zones, equipment, devices, channels, settings) are written to `audit_log` automatically, with who, when, before and after.

## MQTT contract (PRD §6.2)

| Topic | QoS / retain | Payload |
|---|---|---|
| `aquawise/{code}/telemetry` | 1 / no | `{"seq","boot","ts","interval_s","flow":[{ch,pulses}],"tank":[{ch,cm}],"pump":[{ch,amps}],"contact":[{ch,wet}]}` |
| `aquawise/{code}/heartbeat` | 0 / no | `{"ts","boot","fw","ip","rssi","uptime_s","free_heap","buffered","dropped"}` |
| `aquawise/{code}/status` | 1 / yes | `online`, or `offline` (last-will) |
| `aquawise/{code}/config` | 1 / yes | `{"interval_s": 5..60}` (backend → node) |

How the backend handles these messages:
- **Raw values only.** The node sends raw values; the backend converts them (pulses ÷ K, tank geometry).
- **Bad messages are logged, not stored.** Rejected messages go to `ingest_rejections` with a reason (`MALFORMED_JSON`, `UNKNOWN_DEVICE`, `OUT_OF_RANGE`, `DUPLICATE_READING`, …).
- **One bad channel doesn't drop the rest.** The other channels in the same message are still stored.

## Next (Day 2 on the sprint plan)

- Hourly and daily roll-ups.
- STALE/OFFLINE sweep every 15 s.
- SignalR events. The JWT already accepts `?access_token=` on `/hubs`.
