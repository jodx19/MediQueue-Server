# 🏥 MediQueue EMR — Clinic Management System

> A production-ready Electronic Medical Records (EMR) system built with **.NET 9**, **Angular 18**, and **Clean Architecture**.

---

## 📐 Architecture

MediQueue follows **Clean Architecture** (also known as Onion Architecture), enforcing strict dependency rules:

```
MediQueue.Domain          ← Core (no external dependencies)
    ↑
MediQueue.Application     ← Use cases (MediatR, FluentValidation, DTOs)
    ↑
MediQueue.Infrastructure  ← Technical implementations (EF Core, Caching, etc.)
    ↑
MediQueue.API             ← Presentation (Controllers, SignalR Hubs, Middleware, Program.cs)
```

---

## 🏗️ Project Structure

```
MediQueue-Server/
├── MediQueue.Domain/          # Core entities & logic
├── MediQueue.Application/     # Use cases & DTOs
├── MediQueue.Infrastructure/  # Persistence & services
├── MediQueue.API/             # Controllers, hubs, middleware, Program.cs
├── MediQueue.Tests/           # Unit and integration tests
└── MediQueue.sln
```

The Angular 18 client lives in a separate repo: [MediQueue-Client](https://github.com/jodx19/MediQueue-Client).

---

## 🚀 Technology Stack

| Category | Technology |
|---|---|
| **Runtime** | .NET 9 |
| **Web Framework** | ASP.NET Core 9 |
| **ORM** | Entity Framework Core 9 (SQL Server) |
| **CQRS / Mediator** | MediatR 14 |
| **Validation** | FluentValidation 11 |
| **Caching** | MemoryCache (Dev) / Redis (Production Ready) |
| **Real-time** | SignalR |
| **Authentication** | JWT Bearer (ASP.NET Core Identity) |
| **Logging** | Serilog (Console logging enabled) |
| **Frontend** | Angular 18 |

---

## 🧩 Concepts Implemented

| Concept | Where it lives in the code | Verified how |
|---|---|---|
| **API Endpoints** | `MediQueue.API/Controllers/PatientsController.cs` | verified via code review |
| **Database** | `MediQueue.Infrastructure/Persistence/Context/ClinicDbContext.cs` | verified via code review |
| **Authentication** | `MediQueue.Infrastructure/DependencyInjection.cs` | verified via code review |
| **Background/Cron Jobs** | `MediQueue.Infrastructure/ExternalServices/InvoiceOverdueJob.cs` | verified via live test |
| **Caching** | `MediQueue.Infrastructure/Services/RedisCacheService.cs` | verified via live test |
| **LLM Integration** | `MediQueue.Infrastructure/ExternalServices/GptDrugInteractionService.cs` | verified via code review |

---

## 🛠️ Getting Started (Backend)

### 1. Configuration (`appsettings.json`)
Ensure your connection string is set in `MediQueue.API/appsettings.json` (copy `.env.example` for the other settings, and never commit real passwords or keys):
```json
{
  "ConnectionStrings": {
    "DefaultConnection": "Server=.;Database=MediQueueDb;Trusted_Connection=True;TrustServerCertificate=True"
  }
}
```

### 2. Database Setup
```bash
# From the root directory
cd MediQueue.API
dotnet ef database update --project ../MediQueue.Infrastructure --startup-project .
```

### 3. Running the App
```bash
dotnet run --project MediQueue.API
```
API available at: `http://localhost:5000/swagger`

---

## 🛠️ Frontend

See [MediQueue-Client](https://github.com/jodx19/MediQueue-Client) for setup (Angular 18, `npm install`, `npm start`).

---

## 📡 Key Endpoints

| URL | Description |
|---|---|
| `/swagger` | API Documentation |
| `/health` | Health Check (Database status) |
| `/hubs/clinic` | SignalR WebSocket hub |

---

*Built with ❤️ — Clean Architecture, SOLID principles, and a focus on scalability.*
