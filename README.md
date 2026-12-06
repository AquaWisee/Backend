# AQUAWISE Backend

Backend for **AQUAWISE**, an IoT system for smart water monitoring, leak detection and maintenance management in a facility. It is a capstone project.

ESP32 sensor nodes measure water flow, tank level, pump current and water on the floor. The backend stores and checks those readings, raises alerts for possible leaks, and runs the repair work orders. It also serves the Vue web dashboard and the Flutter mobile app.

```
ESP32 nodes ──MQTT/TLS :8883──► Mosquitto ──► API (ASP.NET Core) ──► PostgreSQL
                                               │  ▲
                              Supabase Storage ◄┘  │ Firebase (push)
Vue web app / Flutter app ──HTTPS :443──► Caddy ───┘
```

## Features

- **Live monitoring:** sensor readings are converted from raw values (pulses ÷ K-factor, tank geometry) and rolled up per hour and per day. They are sent live over SignalR.
- **Device health:** a node that stops sending heartbeats shows as OFFLINE within 60 s. A sensor that stops sending readings shows as STALE.
- **Leak detection rules:** continuous flow, after-hours flow, high daily use, water on the floor, low/critical tank and pump running too long. Each rule's thresholds can be changed per zone, and every change is audited.
- **Alerts:** repeats of the same problem update one open alert instead of making new ones. Alerts can be acknowledged, dismissed (reason required) or resolved.
- **Work orders:** created from an alert and assigned to a technician, who works it through inspect → repair → submit. A supervisor then verifies it or returns it. Updates carry photos and are safe to retry.
- **Notifications:** an in-app inbox and Firebase push to the technician's phone.
- **Calibration:** flow sensor K-factor trials, plus accuracy tests marked PASS or FAIL.
- **Costs and reports:** cost estimates from water rates that have effective dates. Reports export as PDF or CSV for consumption, alerts, maintenance, tanks and accuracy.
- **Security:** JWT with refresh tokens, roles (Admin, Facility Manager, Supervisor, Technician) and per-device MQTT passwords with topic ACLs. An append-only audit log records who changed what.

## Tech stack

| Part | Technology |
|---|---|
| API | ASP.NET Core minimal APIs, .NET 10, EF Core + Npgsql |
| Database | PostgreSQL (plain SQL migrations, applied on startup) |
| Device messaging | Mosquitto MQTT broker over TLS, MQTTnet client |
| Live updates | SignalR (`/hubs/live`) |
| Files | Supabase Storage (falls back to local disk) |
| Push | Firebase Cloud Messaging |
| Reports | QuestPDF (PDF), CSV |
| Hosting | Docker Compose behind Caddy (automatic HTTPS) |
| Firmware | ESP32, PlatformIO |

## Repository layout

| Path | What |
|---|---|
| [backend/Aquawise.Api/](backend/Aquawise.Api/) | The API: endpoints, ingestion, rules engine, work orders, reports |
| [backend/Aquawise.Api/Data/Migrations/](backend/Aquawise.Api/Data/Migrations/) | Database schema and seed data |
| [backend/Aquawise.Api.Tests/](backend/Aquawise.Api.Tests/) | Unit tests |
| [docker-compose.yml](docker-compose.yml) | The four services: `db`, `mqtt`, `api`, `proxy` |
| [mqtt/config/](mqtt/config/) | Mosquitto: TLS listener, passwords, topic ACL |
| [proxy/Caddyfile](proxy/Caddyfile) | HTTPS and routing for `/api`, `/hubs` and the web app |
| [firmware/](firmware/) | ESP32 node firmware |
| [infra/vm/](infra/vm/), [scripts/](scripts/) | VM setup, secrets, broker users, device credentials, backups |

## Running locally

Needs the .NET 10 SDK and Docker Desktop.

1. Create `.env` and fill it with random values:
   ```bash
   cp .env.example .env
   scripts/init-env.sh && scripts/gen-dev-certs.sh localhost && scripts/mqtt-init.sh
   ```
2. Start PostgreSQL and Mosquitto:
   ```bash
   docker compose -f docker-compose.yml -f docker-compose.dev.yml up -d db mqtt
   ```
3. Give the API its settings with user-secrets. They are stored outside the repo. Use the passwords from your `.env`:
   ```bash
   cd backend/Aquawise.Api
   dotnet user-secrets set "ConnectionStrings:Aquawise" "Host=localhost;Port=5432;Database=aquawise;Username=aquawise;Password=<POSTGRES_PASSWORD>"
   dotnet user-secrets set "Mqtt:Password" "<MQTT_BACKEND_PASSWORD>"
   dotnet user-secrets set "Jwt:SigningKey" "<any random string, 32+ characters>"
   dotnet user-secrets set "Bootstrap:AdminEmail" "<your admin email>"
   dotnet user-secrets set "Bootstrap:AdminPassword" "<your admin password>"
   ```
   Optional: `Supabase:Url` and `Supabase:ServiceRoleKey` for file storage, and `Firebase:CredentialsPath` for push. Without them, files are saved to local disk and pushes are only logged.
4. Run it:
   ```bash
   dotnet run
   ```
   Open http://localhost:5080/scalar for the interactive API reference. Sign in with the admin account from step 3.

Run the tests with `cd backend && dotnet test`.

Never commit `.env`, `secrets/`, Firebase JSON files or real passwords. `.gitignore` already excludes them.

## Deployment

On the cloud VM, all four services run from [docker-compose.yml](docker-compose.yml). Every secret comes from `.env`. Run [infra/vm/bootstrap.sh](infra/vm/bootstrap.sh) first, then `scripts/init-env.sh`, then `docker compose up -d`. Caddy gets the HTTPS certificate automatically.

## API

The full reference is at `/scalar`. The OpenAPI document is at `/openapi/v1.json`.

| Area | Base path |
|---|---|
| Auth | `/api/auth/*`, `/api/me` |
| Users, facilities, zones, equipment, devices | `/api/users`, `/api/facilities`, `/api/zones`, `/api/equipment`, `/api/devices` |
| Readings and dashboard | `/api/zones/{id}/readings`, `/api/facilities/{id}/dashboard` |
| Alerts and rules | `/api/alerts`, `/api/zones/{id}/rules`, `/api/equipment/{id}/rules` |
| Work orders | `/api/work-orders`, `/api/work-orders/mine` |
| Notifications | `/api/notifications`, `/api/device-tokens` |
| Calibration | `/api/channels/{id}/calibrations`, `/api/accuracy-tests` |
| Costs and reports | `/api/facilities/{id}/water-rates`, `/api/facilities/{id}/costs`, `/api/reports` |
| Live events | SignalR hub at `/hubs/live` |

Conventions:
- JSON is camelCase.
- Enums are `UPPER_SNAKE`.
- Lists take `page`, `pageSize`, `sort` and `q`.
- Errors are RFC 7807 problem details with a stable `code`.

## MQTT topics

| Topic | QoS / retain | Payload |
|---|---|---|
| `aquawise/{code}/telemetry` | 1 / no | Raw readings: flow pulses, tank cm, pump amps, wet contacts |
| `aquawise/{code}/heartbeat` | 0 / no | Firmware, IP, signal, uptime, buffered count |
| `aquawise/{code}/status` | 1 / yes | `online`, or `offline` (last-will) |
| `aquawise/{code}/config` | 1 / yes | `{"interval_s": 5..60}`, sent from the backend to the node |

Nodes send raw values only. Bad messages are recorded with a reason instead of being stored as readings.
