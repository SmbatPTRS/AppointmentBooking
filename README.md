# AppointmentBooking

AppointmentBooking is a university team project for managing appointments at a single business. Clients find available times, book appointments, and cancel bookings in Telegram. Staff manage their offerings and schedules, and the owner manages the business, employees, and shared service catalogue. An ASP.NET Core API exposes these workflows through Swagger.

## Features

| Role | What they can do |
| --- | --- |
| Client | Browse employees and services, see available times, book an appointment, and view or cancel their own bookings. |
| Employee | Manage their offerings, display name, working hours, breaks, and days off. View their appointments and mark them complete after they end. |
| Owner | Manage business settings, staff profiles, shared services, and employee offerings. Activate or deactivate staff, services, and offerings. |

Employees can offer the same service at different prices and durations. Each booking preserves the price and duration confirmed by the client. PostgreSQL prevents overlapping confirmed bookings for the same employee and enforces a unique request ID per client so a retry cannot create a second booking.

## Quick start

**Prerequisites:** .NET 8 SDK (8.0.400 or later in the .NET 8 series), Docker with Compose v2, and a Telegram bot token if you want to run the bot.

### 1. Configure and start PostgreSQL

From the repository root, copy the example configuration if you don't already have a local `.env`.

```bash
cp src/AppointmentBooking.Api/.env.example src/AppointmentBooking.Api/.env
```

In `src/AppointmentBooking.Api/.env`, set the same database password in `POSTGRES_PASSWORD` and `ConnectionStrings__DefaultConnection`. Keep `Telegram__Enabled=false` while setting up the database. Keep the `.env` file out of Git.

```bash
docker compose --env-file src/AppointmentBooking.Api/.env up -d --wait postgres
dotnet tool restore
dotnet restore AppointmentBooking.sln
```

### 2. Apply migrations and seed the business

From the repository root:

```bash
cd src/AppointmentBooking.Api
ASPNETCORE_ENVIRONMENT=Development dotnet ef database update \
  --project ../AppointmentBooking.Infrastructure --startup-project .
ASPNETCORE_ENVIRONMENT=Development dotnet run --no-launch-profile -- \
  --seed-business-settings \
  --Seed:DisplayName="Appointment Studio" \
  --Seed:StaffLabel="Employee" \
  --Seed:TimeZoneId="Asia/Yerevan" \
  --Seed:CurrencyCode="AMD"
```

Run migrations and the seed command explicitly on a fresh database. You can rerun the seed command safely because it preserves existing settings.

### 3. Run the API and Telegram bot

From `src/AppointmentBooking.Api`:

```bash
dotnet run --launch-profile http
```

Open [Swagger](http://localhost:5080/swagger/index.html), [API health](http://localhost:5080/health), or [database health](http://localhost:5080/health/db).

To enable the bot, set `Telegram__BotToken` and `Owner__TelegramUserId` in `.env`, set `Telegram__Enabled=true` and `Telegram__Mode=Polling`, then restart the API. Run one poller per bot token. Have the owner, employee, and client accounts each send `/start` to register in the current database.

### 4. Authorize in Swagger

Add a key and the numeric Telegram ID of a registered user to `.env`. Use the owner's ID to test changes to business settings.

```dotenv
ApiAccess__Keys__0__Key=replace_with_a_long_random_key
ApiAccess__Keys__0__TelegramUserId=123456789
```

Restart the API, open Swagger, choose **Authorize**, and paste the key into **ApiKey**. Swagger sends it in the `X-Api-Key` header. Try `GET /api/business-settings` to check the setup. Use separate indexed key entries for different roles.

## Demo walkthrough

1. As the owner, add a registered employee in **Staff management** and create a service under **Shared services**.
2. Create an **Offering** for that employee and set its price and duration. As the employee, configure working hours under **Schedule**.
3. As a client, choose **Book an appointment**, pick an available slot, and confirm. Use **My bookings** to cancel and verify that the slot becomes available again.
4. As the employee, use **Staff appointments** to view bookings. Check that an appointment can only be completed after its end time.

## Project layout

| Project | Responsibility |
| --- | --- |
| `AppointmentBooking.Domain` | Entities and booking status rules |
| `AppointmentBooking.Application` | Use cases, permissions, DTOs, and persistence contracts |
| `AppointmentBooking.Infrastructure` | EF Core mappings, migrations, and PostgreSQL repositories and locking |
| `AppointmentBooking.Api` | HTTP endpoints, Swagger, API-key authentication, and Telegram polling |
| `tests/` | Unit and PostgreSQL integration tests |

## Tests

From the repository root:

```bash
dotnet test AppointmentBooking.sln --configuration Release
```

Integration tests use Testcontainers to start disposable PostgreSQL databases. GitHub Actions runs unit and integration tests in separate jobs.

## Documentation

- [Setup and deployment](docs/setup-and-deployment.md)
- [Architecture](docs/architecture.md) and [database model](docs/database.dbml)
- [Business rules](docs/business-rules.md) and [access contract](docs/access-contract.md)
- [HTTP endpoints and Telegram flows](docs/api-and-bot-flows.md)
- [Acceptance tests](docs/acceptance-tests.md)
