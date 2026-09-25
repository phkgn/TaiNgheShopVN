# TaiNgheVN — Headphone Shop 🎧

Clean Architecture ASP.NET Core 8 MVC solution for managing headphone (tai nghe) products and orders.

## Project Structure

```
TaiNgheVN.sln
├── TaiNgheVN.Core/              # Entities, Interfaces (no dependencies)
│   ├── Entities/
│   │   ├── Product.cs
│   │   ├── Order.cs
│   │   └── OrderItem.cs
│   └── Interfaces/
│       ├── IRepository.cs
│       ├── IProductRepository.cs
│       └── IOrderRepository.cs
│
├── TaiNgheVN.Infrastructure/     # EF Core DbContext, Repositories
│   ├── Data/
│   │   ├── AppDbContext.cs
│   │   └── Migrations/
│   └── Repositories/
│       ├── Repository.cs
│       ├── ProductRepository.cs
│       └── OrderRepository.cs
│
└── TaiNgheVN.Web/                # ASP.NET Core MVC (UI + DI + Startup)
    ├── Controllers/
    ├── Views/
    ├── Program.cs
    └── appsettings.json
```

## Prerequisites

- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (or later — the SDK is backwards compatible)
- (Optional) [Visual Studio 2022 17.8+](https://visualstudio.microsoft.com/) **or** [VS Code](https://code.visualstudio.com/) with C# Dev Kit

## Database

| Environment | Provider | Connection String |
|-------------|----------|-------------------|
| Development | **SQLite** | `Data Source=TaiNgheVN.db` |
| Production  | SQL Server | Change `DatabaseProvider` to `"SqlServer"` and update `DefaultConnection` in `appsettings.json` |

The database is **auto-migrated** on startup (including seed data with 3 sample headphone products).

### Switching to SQL Server

In `appsettings.json`:
```json
{
  "DatabaseProvider": "SqlServer",
  "ConnectionStrings": {
    "DefaultConnection": "Server=localhost;Database=TaiNgheVN;Trusted_Connection=True;TrustServerCertificate=True;"
  }
}
```

## How to Run

### Option A — VS Code (CLI)

```bash
# 1. Clone / open the folder
cd TaiNgheShopVN

# 2. Restore dependencies
dotnet restore TaiNgheVN.sln

# 3. Run the web app
dotnet run --project TaiNgheVN.Web

# 4. Open in browser
#    https://localhost:5001  or  http://localhost:5000
```

> **Hot-reload:** Use `dotnet watch --project TaiNgheVN.Web` for live reload during development.

### Option B — Visual Studio 2022

1. Open `TaiNgheVN.sln`.
2. Set **TaiNgheVN.Web** as the Startup Project (right-click → *Set as Startup Project*).
3. Press **F5** (or Ctrl+F5 for no-debugger).
4. The browser opens automatically.

## EF Core Migrations

```bash
# Add a new migration
dotnet ef migrations add <MigrationName> \
  --project TaiNgheVN.Infrastructure \
  --startup-project TaiNgheVN.Web \
  --output-dir Data/Migrations

# Update database manually (not needed — auto-migrated on startup)
dotnet ef database update \
  --project TaiNgheVN.Infrastructure \
  --startup-project TaiNgheVN.Web
```

## Seed Data

The initial migration seeds 3 products:

| Product | Price (VND) | Stock |
|---------|------------|-------|
| Sony WH-1000XM5 | 8,490,000 | 25 |
| Apple AirPods Pro 2 | 6,190,000 | 40 |
| Samsung Galaxy Buds2 Pro | 4,490,000 | 30 |

## License

MIT
