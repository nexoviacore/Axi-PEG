# AxPeg

> **High-Performance Workflow & Process Execution Engine**  
> Modern, modular, interface-driven .NET 8.0 Web API migrated from legacy Delphi/Pascal workflow engines.

[![Build & Test](https://img.shields.io/badge/build-passing-brightgreen.svg)]()
[![Framework](https://img.shields.io/badge/.NET-8.0-blue.svg)]()
[![Architecture](https://img.shields.io/badge/Architecture-Clean%20%2F%20SOLID-orange.svg)]()

AxPeg provides business process workflow state evaluation, task sequence generation, action approvals, parent-subtask tree tracking, dynamic parameter resolution, and integration with Redis caching and RabbitMQ messaging queues.

> [!NOTE]
> This service replaces legacy Delphi modules (`uStoredata 2.pas`, `uAxPEG 1.pas`, `uAxPEGActions 1.pas`, `uASBPegRestObj.pas`) with a fully asynchronous, thread-safe, and testable C# Web API.

---

## Features

- **Workflow Evaluation & Validation**: State validation, task limit checks, index skipping, and multi-branch condition checks.
- **Task Action Operations**: Asynchronous task approval (`Approve`), rejection (`Reject`), forward delegation (`Forward`), and return tracking (`Return`).
- **Dynamic Database Isolation**: Multi-tenant database connection management via `IAxExtend`.
- **Event Messaging & Caching**: Distributed notification publishing via RabbitMQ (STOMP client) and key-value state caching via Redis.
- **Serilog Diagnostics**: Split event logging for runtime telemetry (`info-.txt`) and exception monitoring (`error-.txt`).
- **Robust Exception Handling**: Custom middleware ensuring standardized `ServiceResponse<T>` JSON error payloads without stack trace leaks.

---

## Architecture & Project Structure

The project follows clean architectural boundaries separating Controllers, Services, Repositories, and Infrastructure abstractions:

```text
AxPeg/
├── Controllers/
│   └── SBPegRestController.cs          # HTTP API endpoints (/api/v1/SBPegRest)
├── Dtos/
│   ├── Request/                        # Payload contracts (InitiateRequest)
│   └── Response/                       # Standard response contract (ServiceResponse<T>)
├── Services/
│   ├── Interfaces/                     # Service abstractions (IAxPegEngine)
│   ├── Storage/                        # FormDataStore: port of uStoredata 2.pas (TStoreData)
│   ├── Peg/                            # AxPegEngine: port of uAxPEG 1.pas (TAxPEG)
│   ├── Peg/Actions/                    # AxPegActionsEngine: port of uAxPEGActions 1.pas (TAxPEGActions)
│   ├── PegRest/                        # AsbPegRestEngine: port of uASBPegRestObj.pas (TASBPegObj)
│   └── FormRuntime/                    # Form runtime on ARM's AxStructDef / AxParser / AxValidate
├── Repositories/
│   ├── Interfaces/                     # Data access abstractions
│   └── AxPegRepository.cs          # Database operations, sequence generation, change history
├── Lib/
│   ├── Interfaces/                     # Infrastructure service abstractions
│   ├── RedisCacheService.cs            # Redis cache integration
│   └── AxRuntime.cs                    # Axpert runtime helpers (Gen_id, timestamps)
├── Exceptions/
│   ├── CustomExceptions.cs             # Domain exception types
│   └── GlobalExceptionMiddleware.cs    # Global exception handler middleware
├── Program.cs                          # Application bootstrapper & DI setup
└── appsettings.json                    # Application configuration & Serilog rules
```

### Module Mapping

| Legacy Delphi Module | Modern .NET Component | Primary Responsibility |
| :--- | :--- | :--- |
| `uStoredata 2.pas` | `Services/Storage/FormDataStore*.cs` | Form load/save, sequences, history, outbound |
| `uAxPEG 1.pas` | `Services/Peg/AxPegEngine*.cs` | Process evaluation, task creation, status, amendments |
| `uAxPEGActions 1.pas` | `Services/Peg/Actions/AxPegActionsEngine*.cs` | Task actions (Approve, Reject, Forward, Return, Check, Send, ...) |
| `uASBPegRestObj.pas` | `Services/PegRest/AsbPegRestEngine*.cs` | REST actions behind `SBPegRestController` |

File-level detail: `docs/migration/pascal-to-dotnet-file-map.md`.

---

## API Reference

All endpoints are versioned under `/api/v1/SBPegRest` and need the AxAuth bearer token (`Authorization: Bearer <token>`), checked as ARM's AxPut does.

The PEG action routes (`GetMetaData`, `AxApprove`, `AxReject`, `AxCheck`, `AxForward`, `AxReturn`, `AxSend`, `AxWithdraw`, `AxSkip`, `AxRecall`, `AxPegInitiate`, which ARM AxPut calls to start the process of a saved record, and `AxPegSaveAmend`, which holds an AxPut edit of an amendment form) take the ARM AxPut shape, `ARMSessionId` at the top level next to the action object, and answer the legacy JSON with HTTP 200 (errors in the body):

```json
{
  "ARMSessionId": "<from the AxAuth login>",
  "axapprove": {
    "trace": "true",
    "transid": "pthy",
    "taskid": "100000000024449",
    "taskname": "Approver2 - PEG Test Form",
    "processname": "PEG TEST",
    "keyfield": "status",
    "keyvalue": "...",
    "statusreason": "",
    "statustext": "Approved from Postman",
    "nextleveltask": "",
    "ispeg": "true",
    "userdata": {}
  }
}
```

The app, user and password come from the ARM session, and each route sets `status` itself (the values ARM's `ARMPEG.cs` sends: approved, rejected, checked, forwarded, returned, checked for AxSend, skipped; withdrawn and recalled). `CanInitiate` (body) and `IsV2Process` (query string) also take `ARMSessionId` instead of an app name, and answer `ServiceResponse<T>`. No route takes `axpapp` / `appName`: the application is always the ARM session's `APPNAME`, as in AxPut.

### Request & Response Examples

#### CanInitiate (`POST /api/v1/SBPegRest/CanInitiate`)

**Request Body:**
```json
{
  "ARMSessionId": "<from the AxAuth login>",
  "processName": "PEG TEST",
  "taskName": "Approver2 - PEG Test Form",
  "indexNo": "1",
  "keyValue": "..."
}
```

#### IsV2Process (`GET /api/v1/SBPegRest/IsV2Process?ARMSessionId=...&processName=PEG%20TEST`)

#### Responses

A PEG action answers the legacy JSON, for example `{"status":"success","msg":"AxApprove completed successfully."}`. A missing or invalid `ARMSessionId` answers HTTP 400 as AxPut does, for example `{"result":{"messagetype":"Custom","message":"SessionId is not valid"}}`.

> [!TIP]
> Swagger UI is enabled in development mode for interactive API exploration at `http://localhost:5012/swagger/index.html`.

---

## Getting Started

### Prerequisites

- [.NET 8.0 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- Local or remote SQL Database (managed via `AxExtend.dll` binaries in `../AxExtend/`)
- Redis instance (optional for caching)
- RabbitMQ server (optional for notification publishing)

### Installation & Build

1. Navigate to the project directory:
   ```bash
   cd AxPeg
   ```

2. Restore dependencies:
   ```bash
   dotnet restore
   ```

3. Build the solution:
   ```bash
   dotnet build
   ```

### Running Locally

To launch the ASP.NET Core web host locally:

```bash
dotnet run --project AxPeg.csproj
```

The API will start listening on configured HTTP/HTTPS ports (default: `http://localhost:5012`).

---

## Running Tests

Automated unit and service tests are located in `AxPeg.Tests`.

Run all tests:

```bash
dotnet test ..\AxPeg.Tests\AxPeg.Tests.csproj
```

> [!IMPORTANT]
> Ensure all build artifacts are closed before running tests to prevent file lock issues on Windows environments.
