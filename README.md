# FileGuard

A senior design project that detects files that have been **tampered with or corrupted**.

A **client** (agent) runs on each monitored machine. It fingerprints every file in its configured folders with SHA-256 and saves the results to a small SQLite snapshot. The snapshot is uploaded to a **central server**, which keeps one database per client, compares each upload with the last one, and records which files are **new**, **changed**, **deleted**, or **unreadable**. A **web portal** hosted by the server shows scan results, a per-client file tree, trends and exportable reports, and lets admins **deploy new agents**.

If even one byte of a file changes, its SHA-256 fingerprint changes, so comparing fingerprints over time shows exactly which files were touched.

> The full specification lives in [`docs/`](docs/). This README is the overview; when the two disagree, `docs/` wins.

## Contents

- [How it works](#how-it-works)
- [Architecture](#architecture)
- [Deploying an agent](#deploying-an-agent)
- [Client: one scan](#client-one-scan)
- [Upload and merge](#upload-and-merge)
- [API](#api)
- [Web portal](#web-portal)
- [Database design](#database-design)
- [Error codes](#error-codes)
- [Path normalization](#path-normalization)
- [Getting started](#getting-started)
- [Repository layout](#repository-layout)
- [Project status](#project-status)
  - [Done](#done)
  - [To do](#to-do)
  - [Open questions](#open-questions)
- [Documentation](#documentation)

## How it works

| Part | What it does | Owner |
|---|---|---|
| **Client** | Runs on each monitored machine. Reads a config file, enrolls once, hashes files recursively, writes a local SQLite snapshot, uploads it. | Sam |
| **Secure API** | HTTPS, agent enrollment and API keys, portal login. Spec: [`api-contract.md`](docs/api-contract.md) (v1). | Teammates (implementation) |
| **Server** | Deploys agents, receives uploads, keeps one SQLite DB per client, merges each upload, serves data and reports. | Sam |
| **Web portal** | Scan imports, client file tree, trends, report export, Deploy new agent. Hosted by the server. Prototype: [`web-portal-prototype.md`](docs/web-portal-prototype.md). | Team |

Key decisions:

- The client sends a **fresh full snapshot** every scan. The client never diffs; the server does all comparison.
- Each upload also carries a small **metadata** JSON with what only the client knows: scan start/finish time, folders scanned, and its hostname, OS, version, interval and folders. File counts and new/changed/deleted totals are worked out by the server.
- The client scans **once at startup** and then every `scanIntervalMinutes`, timed from the start of each scan so the schedule doesn't drift.
- Files and folders that can't be read are **retried once** after the full scan, then recorded with a fixed [error code](#error-codes) instead of a hash. One bad file never stops a scan.
- The client keeps **at most 2 local snapshots**. The server does long-term storage.
- **Agents are deployed from the portal.** The server generates a config file with a one-time enrollment token; the client swaps it for its own API key. No long-lived secret is ever in a config file.
- The snapshot has **no client ID column**. The server learns who is sending from the API key, never from the uploaded data.
- The server keeps **one SQLite DB per client**, which changes **only when that client's upload arrives**. The portal only reads client data.
- **History is never deleted.** A changed file gets a new row, and the old row is marked inactive. Clients are revoked, never deleted.
- Files whose folder was removed from a client's config are **no longer monitored**, not deleted.
- A scan older than one already merged is **rejected**; the server logs it and shows a **portal alert** (usually a client clock problem).
- The server keeps the **2 newest raw uploads** per client, like the client keeps 2 snapshots.
- The agent runs as a **Windows Service** (phase 1: from the IDE on a test machine; phase 2: an installed executable).
- The portal is **plain HTML, CSS and JavaScript**, with a **UTC / local time** toggle.
- **HTTPS only.** API keys for agents; username + password sessions for portal users (`admin`, `viewer`).

## Architecture

```mermaid
flowchart LR
    subgraph Machine["Monitored machine"]
        Config[/"client-config.json"/]
        Key[/"agent.key<br/>(protected)"/]
        Files[("Monitored folders")]
        Client["Client agent<br/>(console app)"]
        Snap[("Snapshot DB<br/>scan_clientId_unixStart.db")]
        Config --> Client
        Key <--> Client
        Files -- "read + SHA-256" --> Client
        Client -- "write rows" --> Snap
    end

    subgraph ServerHost["Central server (ASP.NET Core, HTTPS)"]
        Enroll["Enroll<br/>token → API key"]
        Auth["API key auth<br/>→ clientId"]
        Merge["Validate + merge"]
        Index[("index.db<br/>clients, keys, users, audit")]
        PerClient[("clientId.db<br/>Data, Scans, Changes")]
        PortalApi["Portal API<br/>(session cookie)"]
        Static["Portal pages<br/>(wwwroot)"]
        Enroll --> Index
        Auth --> Merge
        Merge --> PerClient
        Merge --> Index
        PerClient --> PortalApi
        Index <--> PortalApi
    end

    Browser["Web portal<br/>(browser)"]

    Client -- "first run:<br/>POST /api/v1/agent/enroll" --> Enroll
    Snap -- "metadata + snapshot<br/>POST /api/v1/scans" --> Auth
    Static --> Browser
    Browser -- "/api/v1/portal/*" --> PortalApi
    PortalApi -. "Deploy new agent:<br/>client-config.json" .-> Config
```

Data flow, end to end:

```mermaid
flowchart TD
    Z["Admin: Deploy new agent in the portal"] --> Y["Server creates the client and a one-time enrollment token"]
    Y --> X["client-config.json copied to the machine"]
    X --> A["Client starts: read config"]
    A --> B["Walk folders, SHA-256 each file"]
    B --> C["Retry failures once"]
    C --> D["Write snapshot (table Data)"]
    D --> K{"Has an API key?"}
    K -- "No" --> W["Enroll: swap token for key, store it protected"]
    W --> E
    K -- "Yes" --> E["Upload over HTTPS: metadata + snapshot, Bearer key"]
    E --> F["Server: API key → client ID → that client's DB"]
    F --> G["Validate upload"]
    G --> H["Merge: new / changed / deleted / error"]
    H --> I["Scans row + Changes log"]
    I --> J["Portal: scan imports, file tree, trends, reports"]
```

## Deploying an agent

1. An admin clicks **Deploy new agent** in the portal and enters the computer name, scan interval, and optionally the folders to watch and notes.
2. The server creates the client (status `pending`), assigns its client ID from the computer name, and downloads a ready-to-use `client-config.json`. The file contains a **one-time enrollment token**, valid for 24 hours, instead of a key.
3. Copy the file and the client to the machine. Adjust `directories` there if needed.
4. On its first upload the client swaps the token for its **API key** and stores it protected with Windows DPAPI. The token is now used up, so a copy of the config can't register a second machine.
5. If a machine is rebuilt or its key is lost, an admin issues a **new config** for the same client. **Revoke** stops a client's uploads but keeps its history.

```mermaid
sequenceDiagram
    autonumber
    actor Admin
    participant P as Portal
    participant S as Server
    participant C as Client agent

    Admin->>P: Deploy new agent (name, interval, folders?)
    P->>S: POST /api/v1/portal/agents
    S->>S: Create pending client, store token hash
    S-->>P: client-config.json (token shown once)
    Admin->>C: Copy config to the machine
    C->>S: POST /api/v1/agent/enroll (token, hostname, OS, version)
    S->>S: Mark token used, store key hash, status = active
    S-->>C: clientId + API key
    C->>C: Store key at credentialPath (protected)
```

## Client: one scan

The schedule:

```mermaid
sequenceDiagram
    autonumber
    participant Sched as Scheduler
    participant Scan as Scanner
    participant DB as Snapshot DB
    participant Ret as Retention
    participant API as Server API

    Note over Sched: Program starts
    loop Every scanIntervalMinutes (first run immediately)
        Sched->>Scan: Scan all configured folders
        Scan->>DB: Create new file, insert all rows in one transaction
        Scan-->>Sched: Counts (hashed, errors, folders scanned)
        opt No API key stored yet
            Sched->>API: POST /api/v1/agent/enroll
            API-->>Sched: API key (stored protected)
        end
        Sched->>API: POST /api/v1/scans (metadata + snapshot), up to 3 tries
        API-->>Sched: Counts (new, changed, deleted, ...)
        Sched->>Ret: Delete all but the 2 newest snapshots
        Note over Sched: Wait the rest of the interval<br/>(start right away if the scan ran long)
    end
```

Inside a scan:

```mermaid
flowchart TD
    Start(["Start scan"]) --> NewDb["Create fresh snapshot DB,<br/>begin transaction"]
    NewDb --> Root{"For each root:<br/>does it exist?"}
    Root -- "No" --> DirNF["Record DIR_NOT_FOUND"]
    Root -- "Yes" --> Walk["Walk folders by hand<br/>(skip symlinks and junctions)"]
    Walk -- "folder can't be listed" --> FailDir["Add to failed-folder list"]
    Walk -- "file" --> Seen{"Path already seen?"}
    Seen -- "Yes" --> Walk
    Seen -- "No" --> Hash["Stream SHA-256"]
    Hash -- "OK" --> Row["Insert row"]
    Hash -- "error" --> RetryList["Add to retry list"]
    DirNF --> Pass2
    Row --> Pass2
    RetryList --> Pass2
    FailDir --> Pass2
    Pass2["After all roots:<br/>retry pass"] --> RD["Re-walk failed folders"]
    RD -- "fails again" --> DirUR["Record DIR_UNREADABLE"]
    RD -- "lists now" --> Hash2["Hash the files found"]
    Pass2 --> RF["Re-hash failed files"]
    RF -- "OK" --> Row2["Insert row"]
    RF -- "fails again" --> Code["Record error code<br/>(LOCKED, PERMISSION_DENIED,<br/>NOT_FOUND, UNREADABLE)"]
    DirUR --> Commit
    Hash2 --> Commit
    Row2 --> Commit
    Code --> Commit
    Commit(["Commit, close, log counts"])
```

If the scan itself fails (for example, the disk is full), its unfinished DB is deleted so it is never uploaded, and the schedule carries on.

A config as generated by **Deploy new agent** (the committed [`Client/client-config.example.json`](Client/client-config.example.json) still has the older `api` fields until the client's upload is built):

```json
{
  "clientId": "ws-acct-01",
  "scanIntervalMinutes": 5,
  "directories": [ "C:\\Test" ],
  "outputDir": "C:\\FIM\\scans",
  "logPath": "C:\\FIM\\client.log",
  "api": {
    "baseUrl": "https://fileguard.example.edu",
    "enrollmentToken": "fge_9f2c4a7b1e0d3c55_5d1e...c09a",
    "credentialPath": "C:\\FIM\\agent.key",
    "serverKeySha256": "7d1f04c3...e8a2c2a9"
  }
}
```

| Field | Rules |
|---|---|
| `clientId` | Assigned by the server. Used only for local file names and logs; never written to the DB or sent. |
| `scanIntervalMinutes` | Required, > 0. Fractions allowed (0.5 = every 30 seconds). |
| `directories` | Required, at least one (a generated config may start empty; fill it in on the machine). Normalized and de-duplicated on load. |
| `outputDir`, `logPath` | Required. Where snapshots and the log go. Keep them outside the scanned folders. |
| `api.baseUrl` | Required, `https://` only. |
| `api.enrollmentToken` | One-time token, used on first run. Harmless afterwards (used up and expired). |
| `api.credentialPath` | Where the client stores its API key, protected. |
| `api.serverKeySha256` | Optional. Pins the server's public key, so its self-signed certificate is trusted and can be reissued without changing clients. |

## Upload and merge

Built in phase 1, following [`server-spec.md`](docs/server-spec.md) and [`api-contract.md`](docs/api-contract.md).

```mermaid
sequenceDiagram
    autonumber
    participant C as Client
    participant A as API key auth
    participant S as Server
    participant I as index.db
    participant D as clientId.db

    C->>A: POST /api/v1/scans (metadata + scanDb)<br/>HTTPS, Bearer API key
    A->>A: Key → clientId (401 if unknown or revoked)
    A->>S: Upload + clientId
    S->>S: Check size limit (413), validate metadata
    S->>S: Save to temp file, validate snapshot (quick_check, columns, every row)
    alt Invalid metadata or snapshot
        S-->>C: 400
    else scanStartedAt already merged
        S-->>C: 200 with the earlier counts (no change)
    else Older than the latest merged scan
        S-->>C: 409
    else Valid and newer
        S->>S: Take per-client lock
        S->>D: Merge in ONE transaction, write Scans row
        S->>I: Update agent details, lastUploadAt
        S-->>C: 200 with counts
    end
```

Where each number on the portal's scan table comes from:

| Value | Source |
|---|---|
| Start time, duration, folders scanned | Client, in the upload `metadata` |
| OS, hostname, version, interval, monitored roots | Client, in the upload `metadata` (shown on the client's details) |
| Files found, hashed, failed | Server, counted from the snapshot rows |
| New, changed, deleted, unchanged | Server, from the merge |

How each uploaded row is merged against the client's current (active) rows:

```mermaid
flowchart TD
    R["Upload row"] --> E{"hash is an<br/>error code?"}
    E -- "Yes" --> SE{"Same error as the<br/>path's open error?"}
    SE -- "Yes" --> RP["Store nothing new<br/>seenCount + 1, lastSeen = this scan"]
    SE -- "No" --> ER["Insert with active = 0<br/>Keep last good row active<br/>Log ERROR, open it"]
    E -- "No" --> P{"Active row for<br/>this path?"}
    P -- "No" --> N["Insert active = 1<br/>Log NEW"]
    P -- "Yes" --> H{"Same hash?"}
    H -- "Yes" --> U["Skip (unchanged)"]
    H -- "No" --> CH["Old row → active = 0<br/>Insert new row active = 1<br/>Log CHANGED"]
    RP & ER & N & U & CH --> Done["After all rows: each active path<br/>missing from the upload"]
    Done --> Root{"Under one of the client's<br/>current roots?"}
    Root -- "No" --> UM["active = 0<br/>Log UNMONITORED<br/>(no longer monitored)"]
    Root -- "Yes" --> UF{"Under a folder that arrived as<br/>DIR_UNREADABLE / DIR_NOT_FOUND?"}
    UF -- "Yes" --> Keep["Keep active (unknown)"]
    UF -- "No" --> Del["active = 0<br/>Log DELETED"]
    UM & Keep & Del --> Counts["Write Scans row, commit"]
```

The life of one file path on the server:

```mermaid
stateDiagram-v2
    [*] --> Active: First seen (NEW)
    Active --> Active: Same hash (no change)
    Active --> Active: Different hash (CHANGED), old row superseded
    Active --> Active: Unreadable (ERROR), last good row stays active
    Active --> Deleted: Missing from upload (DELETED)
    Active --> Unmonitored: Folder removed from config (UNMONITORED)
    Deleted --> Active: Comes back (NEW)
    Unmonitored --> Active: Folder added back (NEW)
```

## API

Full spec: [`docs/api-contract.md`](docs/api-contract.md) (v1, proposed 2026-11-11). HTTPS only, JSON bodies, Unix-second times, errors as `application/problem+json` with a `code`.

| Area | Method and route | Auth | Purpose |
|---|---|---|---|
| Agent | `POST /api/v1/agent/enroll` | enrollment token | Swap a one-time token for the API key |
| Agent | `POST /api/v1/scans` | API key | Upload one scan (metadata + snapshot) |
| Login | `POST /api/v1/auth/login`, `POST /logout`, `GET /me` | session | Portal sign-in (cookie + CSRF token) |
| Portal | `GET /api/v1/portal/summary`, `/scans` | viewer | Scan imports tab |
| Portal | `GET /api/v1/portal/clients`, `/clients/{id}`, `/clients/{id}/tree`, `/clients/{id}/file` | viewer | Client files tab |
| Portal | `GET /api/v1/portal/clients/{id}/scans/{scanId}/changes` | viewer | Changes and failures in one scan |
| Portal | `GET /api/v1/portal/trends` | viewer | Trends tab |
| Portal | `POST /api/v1/portal/reports/export`, `/reports/changes.csv` | viewer | HTML report, CSV change list |
| Admin | `POST /api/v1/portal/agents` | admin | Deploy new agent (downloads `client-config.json`) |
| Admin | `POST /clients/{id}/enrollment`, `/clients/{id}/revoke`, `PATCH /clients/{id}` | admin | New config, revoke, edit |
| Admin | `GET/POST /api/v1/portal/users`, `PATCH /users/{name}` | admin | Portal users |

Credentials:

| Credential | Who holds it | Stored on the server as |
|---|---|---|
| Enrollment token `fge_…` | The deployed config file; single use, 24 h | Salted SHA-256 |
| API key `fgk_…` | The agent, at `credentialPath` (DPAPI-encrypted) | Salted SHA-256 |
| Portal password | The user | PBKDF2-SHA256, 600,000 iterations |
| Session cookie `fg_session` | The browser (`HttpOnly`, `Secure`, `SameSite=Strict`) | Server-side session ticket |
| Server HTTPS key | Only the server (`server.pfx`, created by the server on first start) | Clients hold its public-key pin (`serverKeySha256`) |

## Web portal

Built in phase 1 from the prototype in [`docs/webpage-example/`](docs/webpage-example/) (see [`web-portal-prototype.md`](docs/web-portal-prototype.md)); the real pages are in `Server/wwwroot`.

| Tab | Shows | Data from |
|---|---|---|
| **Scan imports** | Summary tiles; one row per upload (client, start, duration, folders, found, hashed, failed, new, changed, deleted); expand a row for its failures | `/portal/summary`, `/portal/scans`, `/changes?type=ERROR` |
| **Client files** | Folder tree per client with Changed / New / Deleted / error badges; details for the client, a folder or a file (with full hash history) | `/clients/{id}`, `/tree`, `/file` |
| **Trends** | Line chart of any per-scan measure, per client | `/portal/trends` |
| **Report tray** | Add tables, details and charts; export one HTML file | `/reports/export` |

Admins also get **Deploy new agent** near the top, client actions (new config, revoke, edit) and user management.

## Database design

### Client snapshot (one file per scan)

Shared schema; client, API and server all depend on it. Don't change it without the whole team agreeing.

```mermaid
erDiagram
    Data {
        INTEGER Key PK "row id"
        INTEGER fileSize "KiB rounded up; 0 if empty; NULL on some error rows"
        TEXT filePath "normalized absolute path (NOT NULL)"
        TEXT hash "64 lowercase hex, or an error code (NOT NULL)"
        INTEGER hashDate "Unix seconds (NOT NULL)"
    }
```

### Upload metadata (one per scan, sent next to the snapshot)

Not a table on the client: a JSON part of the upload. See [`api-contract.md`](docs/api-contract.md).

```mermaid
erDiagram
    ScanMetadata ||--|| Agent : "agent"
    ScanMetadata {
        int schemaVersion "1"
        long scanStartedAt "Unix seconds; idempotency + order key"
        long scanFinishedAt "Unix seconds"
        int foldersScanned "folders listed successfully"
    }
    Agent {
        string clientVersion
        string hostname
        string os
        double scanIntervalMinutes
        string_list directories "normalized roots"
    }
```

### Server

`index.db` holds clients, credentials, portal users and the audit log; each client gets its own `<clientId>.db`, created on its first upload.

```mermaid
erDiagram
    Clients ||--o{ ApiKeys : "has (one live)"
    Clients ||--o{ EnrollmentTokens : "issued"

    Clients {
        TEXT clientId PK "assigned from the display name; max 64"
        TEXT displayName
        TEXT notes
        TEXT status "pending, active, revoked"
        INTEGER createdAt
        TEXT createdBy "portal user"
        INTEGER enrolledAt
        TEXT dbFile
        TEXT hostname "from metadata"
        TEXT os "from metadata"
        TEXT clientVersion "from metadata"
        REAL scanIntervalMinutes "from metadata"
        TEXT directoriesJson "from metadata"
        INTEGER firstUploadAt
        INTEGER lastUploadAt
        INTEGER lastScanStartedAt
    }
    ApiKeys {
        TEXT keyId PK
        TEXT clientId FK
        BLOB salt
        BLOB hash "SHA-256(salt + secret)"
        INTEGER createdAt
        INTEGER revokedAt
    }
    EnrollmentTokens {
        TEXT tokenId PK
        TEXT clientId FK
        BLOB salt
        BLOB hash
        INTEGER createdAt
        TEXT createdBy
        INTEGER expiresAt
        INTEGER usedAt
        INTEGER revokedAt
    }
    PortalUsers {
        TEXT username PK
        TEXT passwordHash "PBKDF2-SHA256"
        TEXT role "admin, viewer"
        INTEGER disabled
        INTEGER createdAt
        INTEGER lastLoginAt
        INTEGER failedLogins
        INTEGER lockedUntil
    }
    AuditLog {
        INTEGER eventId PK
        INTEGER at
        TEXT username
        TEXT action "login, deploy_agent, enroll, revoke, ..."
        TEXT target
        TEXT detail "never secrets"
        TEXT remoteIp
    }
    Clients ||--o{ Alerts : "raises"
    Alerts {
        INTEGER alertId PK
        TEXT clientId FK
        TEXT type "scan_out_of_order"
        TEXT message
        INTEGER firstAt
        INTEGER lastAt
        INTEGER count "repeats while open"
        INTEGER acknowledgedAt
        TEXT acknowledgedBy
    }
```

The server also keeps the **2 newest raw uploads** per client as files, `uploads/<clientId>/scan_<scanStartedAt>.db`; older ones are deleted on each upload.

```mermaid
erDiagram
    Scans ||--o{ Changes : "logs"
    Data |o--o{ Changes : "oldKey / newKey"

    Data {
        INTEGER Key PK "server-assigned"
        INTEGER fileSize "KiB"
        TEXT filePath "indexed"
        TEXT hash "hash or error code"
        INTEGER hashDate "Unix seconds"
        INTEGER active "1 = current, 0 = superseded / deleted / error"
    }
    Scans {
        INTEGER scanId PK
        INTEGER scanStartedAt UK "metadata; idempotency key"
        INTEGER scanFinishedAt "metadata"
        INTEGER receivedAt
        INTEGER foldersScanned "metadata"
        INTEGER filesFound "counted"
        INTEGER hashedCount "counted"
        INTEGER errorCount "counted"
        INTEGER newCount "merge"
        INTEGER changedCount "merge"
        INTEGER deletedCount "merge"
        INTEGER unmonitoredCount "merge"
        INTEGER unchangedCount "merge"
    }
    Changes {
        INTEGER changeId PK
        INTEGER scanId FK
        TEXT changeType "NEW, CHANGED, DELETED, UNMONITORED, ERROR"
        TEXT filePath "indexed"
        INTEGER oldKey FK
        INTEGER newKey FK
        TEXT oldHash
        TEXT newHash
        INTEGER lastSeenScanId "ERROR only"
        INTEGER seenCount "ERROR only"
    }
    Changes ||--o| OpenErrors : "still going on"
    OpenErrors {
        TEXT filePath PK
        INTEGER changeId FK
    }
```

- At most one `active = 1` row per path (unique partial index `IX_Data_ActivePath`).
- Error rows are always stored with `active = 0`, and only when an error **starts or changes**. A repeat of the same error just extends it (`lastSeenScanId`, `seenCount`), the same way unchanged files store nothing. `OpenErrors` lists the errors still going on.
- WAL journal mode, so portal reads don't block upload writes.

## Error codes

Stored in `hash` when a file or folder still can't be read after its retry. Identical on client and server.

| Code | Applies to | Meaning |
|---|---|---|
| `LOCKED` | file | Another process holds a lock |
| `PERMISSION_DENIED` | file | No read access |
| `NOT_FOUND` | file | File vanished mid-scan |
| `UNREADABLE` | file | Any other I/O failure |
| `DIR_UNREADABLE` | folder | Folder couldn't be listed |
| `DIR_NOT_FOUND` | folder | A configured root doesn't exist (e.g. drive unplugged) |

A real hash is always 64 hex characters, so a code can never be mistaken for one.

## Path normalization

So the same file always produces the same string:

1. `Path.GetFullPath` (absolute, resolves `.` and `..`)
2. Replace `\` with `/`
3. Trim a trailing separator, except for a bare root like `C:/`
4. On Windows, lowercase. On Linux/macOS, keep the casing.

Example: `C:\Test\Sub\..\Report.TXT` → `c:/test/report.txt`

## Getting started

Requires the **.NET 10 SDK** and Windows. Full setup checklist: [`docs/dev-setup.md`](docs/dev-setup.md).

```sh
dotnet build          # must finish with 0 warnings, 0 errors
dotnet test
dotnet format         # run before every push
```

### Phase 1: run it from the IDE

**1. The server** (on the server machine, e.g. `DESKTOP-UBLTR99`):

1. Copy `Server/server-config.example.json` to `Server/server-config.json` (gitignored). For the demo set `publicBaseUrl` to `https://192.151.132.6`, `httpsPort` to `443` and `tls.names` to `["DESKTOP-UBLTR99", "192.151.132.6"]`. The example uses `https://localhost:7443` for testing on one machine.
2. `dotnet run --project Server`, or **F5** with the **Server** launch config. On first start the server creates its HTTPS key and certificate (`tls/server.pfx` and `server.cer`) and logs the key pin.
3. When Windows Firewall asks, choose **Allow** on private networks, or other machines can't connect. (On a single test machine using `localhost`, you can cancel.)
4. Open the portal at the `publicBaseUrl` and sign in as **`admin` / `1234`**. This test password exists only in `Server/appsettings.Development.json`, which loads only in the Development environment. Outside Development the server requires `FIM_ADMIN_PASSWORD` (12+ characters) and `FIM_CERT_PASSWORD` as environment variables.
5. The browser warns about the self-signed certificate. Click through, or import `server.cer` into *Trusted Root Certification Authorities* on your computer.

**2. A client** (on each test client machine):

1. In the portal, click **+ Deploy new agent**, enter the computer name (and optionally the folders and interval), and save the downloaded `client-config.json`.
2. Copy it to the client machine as `Client/client-config.json`, and add the folders to watch (e.g. `C:\Test`; in JSON write `C:\\Test`) if you didn't on the form.
3. `dotnet run --project Client -- Client/client-config.json`, or **F5** with the **Client** launch config (it reads `Client/client-config.json`).
4. The client scans immediately, enrolls on its first upload (the key is stored DPAPI-encrypted at `credentialPath`), uploads, then repeats every interval. **Ctrl+C** stops it.

Phase 2 (a published executable installed as a Windows Service) is still to do; a self-contained build is `dotnet publish Client -c Release -r win-x64 --self-contained`.

## Repository layout

```
Integrity.slnx               solution
global.json                  pinned .NET SDK
Directory.Build.props        shared build settings (warnings are errors)
Directory.Packages.props     central NuGet versions
Client/                      client agent (console app)
  Program.cs                 entry point, Ctrl+C handling
  ClientConfig.cs            load + validate config
  ScanScheduler.cs           startup scan + interval loop, builds the upload metadata
  Scanner.cs                 folder walk, hashing, retry pass, folder count
  ScanDatabase.cs            snapshot DB (table Data)
  AgentApi.cs                enroll + upload over HTTPS, public-key pinning, retries
  CredentialStore.cs         API key file, DPAPI-encrypted
  SnapshotRetention.cs       keep the 2 newest snapshots
  FileHasher.cs              streamed SHA-256, KiB rounding
  HashError.cs               shared error codes
  PathNormalizer.cs          path normalization
  FileLogger.cs              console + file log
Server/                      ASP.NET Core server
  Program.cs                 config, certificate, HTTPS-only Kestrel, auth, routes
  Configuration/             server-config.json loading, file logging
  Security/                  self-signed certificate + key pin, API keys/tokens, passwords, sessions, CSRF
  Data/                      index.db, per-client DBs, client IDs
  Ingest/                    metadata, snapshot validation, merge, raw upload retention
  Portal/                    portal queries, HTML report
  Endpoints/                 agent, auth, portal and admin routes
  wwwroot/                   the web portal (plain HTML, CSS, JavaScript)
Tests/                       xUnit tests (Client/ and Server/)
docs/                        specification
```

## Project status

> Keep these three sections current. When a feature is built, move it from **To do** to **Done**. When a question is answered, remove it from **Open questions** (and from [`docs/open-questions.md`](docs/open-questions.md)) and record the decision in the matching spec.

### Done

**Phase 1 build** (branch `phase-one`, kept as a safe fallback, not merged into `main`):

- **Repo setup:** .NET 10 solution with `Client`, `Server`, `Tests`; pinned SDK; shared build settings with warnings as errors; central package versions; `.editorconfig`, `.gitattributes`; VS Code extensions, settings, tasks and launch configs.
- **Client:** config loading and validation (new `api` fields, HTTPS-only, client ID rule); scan at startup then every interval; folder walk, streamed SHA-256, retry pass, all six error codes, folder count; snapshot DB; 2-snapshot retention; enrollment with the key stored DPAPI-encrypted; upload with metadata, public-key pinning and 3 attempts; clear logs for 401 and 409.
- **Server:** HTTPS-only Kestrel with a self-signed certificate it creates and reissues with the same key; `index.db` and per-client DBs; enrollment and API-key auth; upload validation and the full merge (NEW / CHANGED / DELETED / UNMONITORED / ERROR, errors stored once, idempotent, out-of-order rejected with a log line and a portal alert); 2 newest raw uploads kept; portal data, report and admin endpoints; session login with lockout, CSRF and roles; rate limits; problem+json errors; audit log.
- **Web portal:** sign-in; Scan imports, Client files (loaded one level at a time) and Trends tabs; report tray exported as one HTML file; Deploy new agent; client actions (new config, revoke, edit); alerts with acknowledgement; user management; UTC / Local toggle.
- **Tests:** 78 xUnit tests (client config, scanning, hashing, retention; server merge rules, upload validation, metadata, client IDs, credentials, passwords, certificate key pin, DPAPI key store).
- **Checked end to end** on one machine: deploy → enroll → upload → change/delete/add files → portal queries; out-of-order alert; reused token rejected; HTML and CSV exports.
- **Docs:** full specification in `docs/`, API spec v1, portal prototype, plus this README.

### To do

**Phase 1 follow-ups**
- Try the portal in a browser on the demo machines (the build was checked through the API; the pages haven't been clicked through yet).
- Run the client and server on separate machines in the Ohio Cyber Range sandbox.
- Team review of this branch's package change: `System.Security.Cryptography.ProtectedData` (client DPAPI) added to `Directory.Packages.props`; the unused `Microsoft.AspNetCore.OpenApi` reference removed from the server.

**Phase 2**
- Publish the client as an executable and install it as a Windows Service (`Microsoft.Extensions.Hosting.WindowsServices`, through a team PR) so it starts with the machine.
- Run the server outside Development with real `FIM_ADMIN_PASSWORD` and `FIM_CERT_PASSWORD` environment variables.

**Improvements**
- **Client management page in the web portal:** a list of all clients with their status, last check-in and actions, so they can be managed in one place.
  - **Remove a client:** an admin can remove a client, and the next time that client checks in, the server tells it to shut itself down.
  - **Keep or delete its data:** removing asks whether to keep the client's data (history stays viewable) or delete it.
    - Choosing **delete** first offers to **export the raw data** (the client's DB and kept raw uploads) as a download, then asks for a **second confirmation** before anything is deleted.
    - A `pending` client (config issued but never enrolled) has no data, so removing it is a single confirmation. Example: a client created with a mistake in its config.
  - Needs spec decisions first: the docs currently say clients are revoked, never deleted, and that history is never deleted (`server-spec.md`, `overview.md`). Deleting data changes that rule, and the "terminate" reply has to be added to `api-contract.md` with the team's agreement (today a revoked client just gets `401` and keeps running).
- **Add only selected scan imports to a report:** checkboxes on the Scan imports table, so "+ Add to report" can add just the chosen rows instead of every scan shown. The report export's `scanTable` item would need an optional list of scan IDs (`api-contract.md`, team agreement).
- **Live updates:** new uploads appear in the portal without pressing Refresh (Scan imports table, summary tiles, client tree and trends). Today only the alerts count refreshes by itself (every 60 seconds). Simple option: poll every 30 to 60 seconds; nicer option: the server pushes updates (Server-Sent Events).
- **Keep deleted files in the Client files tree:** a deleted file stays listed, marked **Deleted** with the date it was deleted, instead of disappearing after the next scan. Today the tree shows a deleted file only until the following scan, because the API spec lists only deletions from the latest scan (`api-contract.md`, tree endpoint; needs the team's agreement). Possibly a "Show deleted files" toggle so long-gone files don't clutter the tree. If a deleted file comes back, it shows as active again with its full history.

**Team**
- API teammates review and confirm [`api-contract.md`](docs/api-contract.md) v1 against this implementation.

**Tooling**
- Optional: GitHub Actions workflow running `dotnet build` and `dotnet test` on every pull request.

**Ideas for later** (not planned yet; see [`potential-features.md`](docs/potential-features.md))
- Warn about or skip configured folders that contain the client's own files (`outputDir`, log, app folder).

### Open questions

Full list: [`docs/open-questions.md`](docs/open-questions.md).

**To confirm** (proposed in API spec v1): API keys rather than certificates; enrollment tokens; whole-file upload with metadata (max 500 MiB); upload retry policy; `admin`/`viewer` roles where everyone sees every client; HTML + CSV exports, never stored.

Nothing else is open right now.

## Documentation

| File | What's in it |
|---|---|
| [`docs/overview.md`](docs/overview.md) | Purpose, parts, data flow, core decisions, glossary |
| [`docs/data-model.md`](docs/data-model.md) | Shared `Data` table, error codes, path normalization |
| [`docs/client-spec.md`](docs/client-spec.md) | Client config, enrollment, schedule, scan, upload, retention |
| [`docs/client-pseudocode.md`](docs/client-pseudocode.md) | Client pseudocode |
| [`docs/server-spec.md`](docs/server-spec.md) | Server storage, agent deployment, upload handling, merge rule, portal |
| [`docs/server-pseudocode.md`](docs/server-pseudocode.md) | Server pseudocode |
| [`docs/api-contract.md`](docs/api-contract.md) | API spec v1: every route, payload, status code and credential |
| [`docs/web-portal-prototype.md`](docs/web-portal-prototype.md) | Portal prototype: pages, features, placeholder data |
| [`docs/dev-setup.md`](docs/dev-setup.md) | Team setup checklist |
| [`docs/open-questions.md`](docs/open-questions.md) | Undecided items |
| [`docs/potential-features.md`](docs/potential-features.md) | Ideas for later |
| [`CLAUDE.md`](CLAUDE.md) | Instructions for Claude Code |
