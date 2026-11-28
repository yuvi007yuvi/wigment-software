# MRF Weighment Management System

A configurable, multi-client, offline-first weighbridge management platform. It has a Windows desktop app (C# / WPF / .NET 10) with a local SQLite database, and syncs to a central Supabase PostgreSQL cloud.

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for design decisions and [docs/PHASES.md](docs/PHASES.md) for progress.

## Download

Get the latest Windows build from [Releases](https://github.com/yuvi007yuvi/wigment-software/releases/latest), and follow [docs/SETUP.md](docs/SETUP.md).

## Prerequisites

- Windows 10/11 x64
- .NET 10 SDK

## Build and test

```powershell
dotnet build MRF.Weighment.sln -c Release
dotnet test MRF.Weighment.sln
```

## Run

```powershell
dotnet run --project src/MRF.Weighment.Desktop
```

Data and logs are written to `%ProgramData%\MRF.Weighment\`.
