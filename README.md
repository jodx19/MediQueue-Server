# MediQueue Server

[![CI](https://github.com/jodx19/MediQueue-Server/actions/workflows/ci.yml/badge.svg)](https://github.com/jodx19/MediQueue-Server/actions/workflows/ci.yml)
![.NET 9](https://img.shields.io/badge/.NET-9-512BD4)
![ASP.NET Core](https://img.shields.io/badge/ASP.NET_Core-9-512BD4)

Backend API for **MediQueue**, a multi-tenant clinic management and electronic medical record (EMR) system. It handles patients, doctors, appointments, clinical visits, invoicing, notifications and reporting, and pushes real-time updates to the web client over SignalR.

The Angular client lives in [MediQueue-Client](https://github.com/jodx19/MediQueue-Client).

## Features

- **Appointments**: book, confirm, check in, start, complete, cancel, reschedule and mark no-show, plus a background job that processes missed appointments
- **Patients and doctors**: patient records (medical history, allergies, chronic conditions, current medications), doctor profiles, qualifications and working shifts
- **Clinical visits**: diagnoses, prescriptions, lab and imaging requests, referrals, procedures and medical attachments
- **Drug interaction check**: a service that asks an OpenAI model (GPT-4o-mini) to check a new drug against the patient's current list
- **Invoices and payments**: invoices, items and payments, with a background job for overdue invoices (the payment gateway is a stub, no real provider is integrated)
- **Dashboard, reports, audit logs, notifications, settings**
- **Multi-tenancy**: tenants are resolved per request by middleware
- **Authentication**: staff login, patient login, registration, refresh tokens, logout and a password reset flow
- **Real time**: SignalR hub at `/hubs/clinic`
- **Notifications**: email (MailKit), SMS (Unifonic, with a console implementation for development)
- **File storage**: Azure Blob Storage, with a stub for local use
- **Operations**: Hangfire dashboard at `/hangfire`, health checks, Serilog logging, security headers, global exception handling, per-IP rate limiting on auth endpoints

## Architecture

Clean Architecture, with dependencies pointing inward:

```text
MediQueue.Domain          Entities, value objects, enums, domain events (no external packages)
        ^
MediQueue.Application     Commands and queries (MediatR), validators (FluentValidation), DTOs, AutoMapper profiles
        ^
MediQueue.Infrastructure  EF Core, repositories, Hangfire jobs, caching, email, SMS, blob storage, token service
        ^
MediQueue.API             Controllers, SignalR hub, middleware, Program.cs
```

```text
MediQueue-Server/
├── MediQueue.Domain/
├── MediQueue.Application/
├── MediQueue.Infrastructure/
├── MediQueue.API/
├── MediQueue.Tests/
│   ├── MediQueue.UnitTests/          xUnit, Moq, FluentAssertions
│   └── MediQueue.IntegrationTests/   xUnit, ASP.NET Core test host
└── MediQueue.sln
```

## Tech stack

| Area | Technology |
|---|---|
| Runtime | .NET 9, ASP.NET Core 9 |
| Data access | Entity Framework Core 9 with SQL Server or PostgreSQL (Npgsql) |
| CQRS and validation | MediatR 12, FluentValidation 11, AutoMapper |
| Auth | ASP.NET Core Identity, JWT bearer tokens |
| Background jobs | Hangfire (SQL Server or PostgreSQL storage) |
| Caching | Redis when configured, in-memory cache otherwise |
| Real time | SignalR |
| Logging and health | Serilog, ASP.NET Core health checks |
| API docs | Swagger (Swashbuckle) |
| Tests | xUnit, Moq, FluentAssertions |

## Getting started

Requirements: .NET 9 SDK and a SQL Server or PostgreSQL database. Redis is optional.

```bash
git clone https://github.com/jodx19/MediQueue-Server.git
cd MediQueue-Server

# configure the app (see "Configuration" below)
cp .env.example .env

dotnet restore MediQueue.sln
dotnet run --project MediQueue.API
```

Useful URLs while the API runs:

| URL | Purpose |
|---|---|
| `/swagger` | API documentation |
| `/health/ready` | Health check |
| `/hubs/clinic` | SignalR hub |
| `/hangfire` | Hangfire dashboard (basic auth) |

The `Migrations` folder holds the EF Core migrations for PostgreSQL. The `Migrations_SqlServer_Legacy` folder keeps the earlier SQL Server migrations.

## Configuration

Settings come from `MediQueue.API/appsettings.json`, environment variables or an untracked `appsettings.Production.json`. Start from `MediQueue.API/appsettings.Production.example.json` and `.env.example`, which list the variables for the database, Redis, JWT, email, Azure Storage, SMS, CORS and the Hangfire dashboard.

- Set your own JWT secret, database password and Hangfire dashboard username and password (`Hangfire:DashboardUsername`, `Hangfire:DashboardPassword`). Do not rely on defaults.
- Never commit real passwords, keys or publish profiles. `.gitignore` already excludes `.env`, `appsettings.Production.json` and publish profiles.

## Tests

```bash
dotnet test MediQueue.Tests/MediQueue.UnitTests
dotnet test MediQueue.Tests/MediQueue.IntegrationTests
```

CI currently builds the solution on every push and pull request.

## Author

Mahmoud El Safi. Built as an ITI graduation project.
