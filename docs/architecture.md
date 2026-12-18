# czytAI & słuchAI — System Architecture

> Visual diagrams for this architecture live in [`docs/architecture.drawio`](./architecture.drawio) (3 tabs: **System Architecture**, **Project Dependencies**, and **Runtime Flow (IPC)**).

---

## 1. Overview & Design Goals

**czytAI & słuchAI** is structured as a **Hexagonal (Ports & Adapters)** multi-project .NET 10 system with **three independently swappable axes**:

1. **Input Environment** *(driving adapter, out-of-process)* — `CzytAI.PdfReader` today; any future external application (browser extension, EPUB reader, OCR screen watcher, IDE/game plugin) connects over localhost WebSocket JSON-RPC 2.0 with **zero changes to the Agent app**.
2. **Agent / LLM Engine** *(swappable at startup)* — Google Gemini (`CloudAgent`), local Ollama (`LocalAgent`), or any `Microsoft.Extensions.AI` client (`MicrosoftAIChatModelClient`).
3. **Music Streaming Provider** *(driven adapter, swappable at startup)* — Spotify Connect or Spotify Link (`CzytAI.Music.Spotify`) today; YouTube Music, Apple Music, Tidal, or local audio files can be added as sibling projects referencing only `CzytAI.Contracts`.

### Core Architectural Principles

- **Compile-time isolation:** Dependencies strictly point inward toward `CzytAI.Contracts`. Accidental cross-layer imports (e.g., referencing PDFium inside `AgentApp`, or Spotify inside `Core`) fail at compile time and are additionally guarded by `ArchitectureIsolationTests`.
- **Standalone companion model:** `CzytAI.AgentApp` and `CzytAI.PdfReader` are independent desktop executables that can be launched or closed in any order. Both own their own UI, theme, and persisted settings with no cross-app theme sync.
- **Capability-based music ports (ISP):** Music providers implement small required interfaces (`IMusicProvider`, `IMusicPlayer`, `IMusicCatalog`) and optionally implement capability interfaces (`IPlaybackStateReader`, `IUserListeningHistorySource`, `IPlaylistSource`). Features gracefully adapt when an optional capability is absent.
- **Startup-only composition:** Provider and LLM selection happens explicitly in `CzytAI.AgentApp/App.xaml.cs` with no runtime hot-swapping complexity.

---

## 2. Multi-Project Solution Layout

Solution file: [`src/czytAI-i-sluchAI-ai.slnx`](../src/czytAI-i-sluchAI-ai.slnx)

```mermaid
flowchart TD
    CONTRACTS["CzytAI.Contracts<br/>(net10.0 • zero deps)"]
    CORE["CzytAI.Core<br/>(net10.0 • headless)"]
    SPOTIFY["CzytAI.Music.Spotify<br/>(net10.0)"]
    UISHARED["CzytAI.Ui.Shared<br/>(net10.0-windows • WPF)"]
    AGENTAPP["CzytAI.AgentApp<br/>(WinExe • WPF)"]
    PDFAPP["CzytAI.PdfReader<br/>(WinExe • WPF)"]
    TESTS["CzytAI.Tests<br/>(xUnit)"]

    CORE --> CONTRACTS
    SPOTIFY --> CONTRACTS
    AGENTAPP --> CONTRACTS
    AGENTAPP --> CORE
    AGENTAPP --> SPOTIFY
    AGENTAPP --> UISHARED
    PDFAPP --> CONTRACTS
    PDFAPP --> UISHARED
    TESTS --> CONTRACTS
    TESTS --> CORE
    TESTS --> SPOTIFY
    TESTS --> PDFAPP
```

| Project | Target / Output | Direct Project References | Responsibilities |
|---|---|---|---|
| **`CzytAI.Contracts`** | `net10.0` ClassLib | *(none)* | All ports, domain records (`MusicTrack`, `TrackRequest`, `EnvironmentSignal`, `EnvironmentUpdate`), and JSON-RPC 2.0 wire DTOs. Zero third-party NuGet dependencies. |
| **`CzytAI.Core`** | `net10.0` ClassLib | `CzytAI.Contracts` | `Agent` loop with dynamic per-call tool resolution, `CloudAgent`/`LocalAgent`, model clients, `SystemPromptProvider` + neutral `SystemPrompt.md`, universal music tools, `RemoteAgentToolProxy`, `RemoteEnvironmentHost`, `SoundtrackCoordinator`, `SoundtrackPromptBuilder`, decoupled music domain services, and `LocalTrackCatalog` (SQLite RAG). |
| **`CzytAI.Music.Spotify`** | `net10.0` ClassLib | `CzytAI.Contracts` | `SpotifyMusicProvider`, startup DI extensions (`AddSpotifyConnect`, `AddSpotifyLink`), OAuth PKCE & Client Credentials auth, `SpotifyWebApiClient`, `SpotifyConnectPlayer`, `SpotifyLinkPlayer`, `SpotifyDesktopApp`, `SpotifyCatalogAdapter`, and optional capability adapters. |
| **`CzytAI.Ui.Shared`** | `net10.0-windows` WPF ClassLib | *(none)* | Shared `LightTheme.xaml`, `DarkTheme.xaml`, `NeonOverdriveTheme.xaml`, `Icons.xaml`, `Styles.xaml`, `WindowTitleBarHelper`, `ObservableObject`, `AsyncRelayCommand`, and branding assets. |
| **`CzytAI.AgentApp`** | `net10.0-windows` WinExe (WPF) | `Contracts`, `Core`, `Music.Spotify`, `Ui.Shared` | Standalone curator companion window (`AgentWindow`), `MainViewModel`, startup composition root (`App.xaml.cs`), `SecretsLoader`, Overdrive effects, and `agent_state.json`. **Zero PDF/PDFium references.** |
| **`CzytAI.PdfReader`** | `net10.0-windows` WinExe (WPF) | `Contracts`, `Ui.Shared` (+ `bblanchon.PDFium.Win32`) | Standalone PDF viewer (`PdfReaderWindow`, `3p` lookahead selector, Agent connection indicator), `PdfDocumentService`, `PdfReadingContext`, `ReadingProgressTracker`, `PdfReaderEnvironment`, `ReadPdfPagesTool`, `WebSocketEnvironmentClient`, and `pdfreader_state.json`. **Zero Core/Agent/Spotify references.** |
| **`CzytAI.Tests`** | `net10.0-windows` xUnit | `Contracts`, `Core`, `Music.Spotify`, `PdfReader` | Compile-time isolation checks, core domain/agent/prompt tests, PDF reader context/state tests, and end-to-end localhost WebSocket JSON-RPC 2.0 IPC tests. |

---

## 3. Core Abstractions & Ports (`CzytAI.Contracts`)

### 3.1 Input Environment Port (`Contracts/Environment/EnvironmentContracts.cs`)

`ISoundtrackEnvironment` decouples the coordinator, prompt provider, and UI from any specific input source:

- **State & metadata:** `IsConnected`, `EnvironmentId`, `DisplayName`, `PromptInstructions`, `PromptEmptyHint`, `HasActiveContext`, `DeclaredTools`, `RemoteTools`.
- **Events:**
  - `StateChanged` — raised on connect, disconnect, or handshake update (updates UI connection badge).
  - `ContextChanged(EnvironmentSignal)` — lightweight push notification emitted immediately on navigation/context change, before debouncing.
  - `ContextReset` — raised on document close/switch or disconnect (immediately cancels active scoring runs and clears the session queue).
- **Lazy extraction:** `PrepareUpdateAsync(bool forceFreshStart, string? explicitReason, CancellationToken)` — called **only after debounce expires** (or on manual "Score Now") to extract readable content and classify the update as `None`, `FreshStart`, or `Incremental`.

### 3.2 Music Ports (`Contracts/Music/MusicContracts.cs`)

#### Domain Models
- **`MusicTrack(ProviderId, NativeId, Name, Artist, ExternalUrl?)`**:
  - `QualifiedId` (`"{ProviderId}:{NativeId}"`) for provider-scoped lookups.
  - `CanonicalKey` (`"{normalizedName}|{normalizedPrimaryArtist}"`) for cross-provider deduplication in history and taste feedback.
- **`TrackRequest(Query?, Title?, Artist?, NativeIdHint?, ProviderHint?)`**:
  - Allows fast zero-search playback when `ProviderHint` matches the active `IMusicCatalog.ProviderId` (e.g., Spotify IDs from `spotify_catalog.db`), while transparently falling back to `Title + Artist` search on any other provider.

#### Required Ports (every music provider implements these)
| Interface | Responsibility |
|---|---|
| `IMusicProvider` | Provider identity (`ProviderId`, `DisplayName`), optional `PromptAddendum`, and startup `InitializeAsync(ct)` (auth/token checks). |
| `IMusicPlayer` | `PlayAsync`, `PlayQueueAsync`, `QueueAsync`, `ClearQueueAsync`. |
| `IMusicCatalog` | `ResolveAsync(TrackRequest)`, `SearchTracksAsync(query, limit)`, `SearchRawJsonAsync(query)`. |

#### Optional Capability Ports (nullable in DI — graceful degradation)
| Interface | Consumed By | Behavior When Absent (e.g., `SpotifyLink` or minimal player) |
|---|---|---|
| `IPlaybackStateReader` | `PlaybackFeedbackMonitor` | Implicit early-skip / positive-listen polling is skipped cleanly. |
| `IUserListeningHistorySource` | `UserTasteProfileService` | History sync is disabled; in-session preferences and `InstrumentalOnly` still work. |
| `IPlaylistSource` | `AiMusicCatalogService` | Curated AI artist search still works; custom playlist URLs are gracefully skipped. |

### 3.3 Agent Ports (`Contracts/Agents/`)
- `IAgentTool` (`Name`, `Description`, `ParametersSchema`, `ExecuteAsync`)
- `IChatModelClient` (`ProviderName`, `CompleteAsync`)
- `ISystemPromptProvider` (`GetSystemPrompt`)
- `ITextSummarizer` (`SummarizeAsync`) — decouples taste profile distillation in `UserTasteProfileService` from concrete agent/model classes.

---

## 4. Runtime Information Flow & Localhost WebSocket IPC

### 4.1 Transport Design

- **Endpoint:** `ws://127.0.0.1:{port}/env` (default port `17420`, configurable via `AGENT_IPC_PORT`).
- **Direction:** `CzytAI.AgentApp` hosts `RemoteEnvironmentHost` (IPC server); external environments (`CzytAI.PdfReader` or future apps) connect as clients.
- **Implementation:** Uses .NET 10's built-in `TcpListener` + RFC 6455 handshake + `WebSocket.CreateFromStream` on the server and `ClientWebSocket` on the client.
  - **Why not `HttpListener`?** Binding `127.0.0.1` with `HttpListener` on Windows requires elevated URLACL registration.
  - **Why not ASP.NET Core Kestrel?** Avoids requiring the ASP.NET Core shared runtime on desktop end-user machines.
  - **Why WebSocket over Named Pipes?** Single full-duplex channel that works natively from future browser extensions (`new WebSocket(...)`), Electron, Python, and C# apps.
- **Connection lifecycle:**
  - **Independent launch:** Start `CzytAI.AgentApp` and `CzytAI.PdfReader` in any order. `WebSocketEnvironmentClient` reconnects automatically with capped backoff (`1s` → `2s` → `5s`) and replays `env.hello` + current document state on connect.
  - **Latest-wins replacement:** If a second external environment connects while one is active, the previous socket is closed cleanly (`ContextReset`) and the new environment becomes active.
  - **Resilient disconnect:** Closing or crashing an external environment triggers `ContextReset` (cancelling in-flight scoring runs and clearing the queue) while leaving `CzytAI.AgentApp` open and usable for manual chat.

### 4.2 JSON-RPC 2.0 Protocol (`Contracts/Ipc/EnvironmentIpcContracts.cs`)

| Direction | Kind | Method | Purpose |
|---|---|---|---|
| Env → Agent | Notification | `env.hello` | Registers `envId`, `displayName`, `promptInstructions`, `promptEmptyHint`, `hasActiveContext`, and `tools[]` JSON schemas. |
| Env → Agent | Notification | `env.context_changed` | Lightweight navigation signal (`sourceId`, `locationLabel`, `startsNewContext`, `isExplicitJump`, `debounceMs`, `freshStartReason`) — **no text payload**. |
| Env → Agent | Notification | `env.context_reset` | Signals source closed/switched (`reason`). |
| Agent → Env | RPC Request | `env.prepare_update` | Sent after debounce (or manual "Score Now") with `{ forceFreshStart, explicitReason }`; returns `EnvironmentUpdate` with extracted text. |
| Agent → Env | RPC Request | `env.invoke_tool` | Forwards LLM tool calls (`{ name, arguments }`, e.g., `read_pdf_pages`) to the external app; returns `{ output }`. |

Error codes follow JSON-RPC 2.0 (`-32700` ParseError, `-32600` InvalidRequest, `-32601` MethodNotFound, `-32602` InvalidParams, `-32603` InternalError) plus application codes (`-32000` EnvironmentUnavailable, `-32001` ToolExecutionError).

### 4.3 Sequence Diagram

```mermaid
sequenceDiagram
    participant PDF as CzytAI.PdfReader<br/>(External Process)
    participant Host as RemoteEnvironmentHost<br/>(WS Server / ISoundtrackEnvironment)
    participant Coord as SoundtrackCoordinator
    participant Agent as Agent & LLM
    participant Music as IMusicPlayer / Catalog<br/>(Spotify)

    Note over PDF,Host: 1. Handshake (any startup order, auto-reconnect)
    PDF->>Host: env.hello { envId, displayName, promptInstructions, tools: [read_pdf_pages] }
    Host-->>Host: Create RemoteAgentToolProxy; raise StateChanged

    Note over PDF,Music: 2. Automatic Scoring (lazy extraction after debounce)
    PDF->>Host: env.context_changed { sourceId, "p. 5", startsNewContext, debounceMs }
    Host->>Coord: ContextChanged(signal)
    Note right of Coord: If startsNewContext: cancel runs & clear queue immediately.<br/>Otherwise wait debounceMs (500ms jump / 1500ms turn).
    Coord->>Host: PrepareUpdateAsync(forceFreshStart: false)
    Host->>PDF: RPC env.prepare_update { forceFreshStart: false }
    PDF-->>Host: EnvironmentUpdate { kind: Incremental, windowLabel: "p. 5-7", contentText }
    Coord->>Agent: SendAsync(prompt)
    Agent->>Music: start_soundtrack_queue / queue_track
    Music-->>Agent: PlaybackResult

    Note over PDF,Music: 3. On-Demand Chat Tool Call
    Agent->>Host: RemoteAgentToolProxy("read_pdf_pages", { start_page: 20 })
    Host->>PDF: RPC env.invoke_tool { name: "read_pdf_pages", arguments }
    PDF-->>Host: { output: "extracted text for p. 20..." }
    Agent-->>Agent: Compose answer in AgentWindow

    Note over PDF,Coord: 4. Disconnect
    PDF--xHost: Socket closed
    Host->>Coord: ContextReset (cancel runs, clear queue; Agent remains open)
```

---

## 5. Agent Core, Prompting & Music Domain (`CzytAI.Core`)

### 5.1 Dynamic Tool Resolution
`Agent` resolves tools **per `SendAsync` call** by combining:
1. **Core universal music tools** registered in DI: `start_soundtrack_queue`, `play_track`, `queue_track`, `search_music`, `search_local_catalog`, `search_ai_catalog`.
2. **Remote environment tools** (`_environment.RemoteTools`): each tool declared in `env.hello` is wrapped in a `RemoteAgentToolProxy : IAgentTool`. When `CzytAI.PdfReader` connects, `read_pdf_pages` automatically appears in the model's tool list; when it disconnects, it disappears.

### 5.2 System Prompt Composition (`SystemPromptProvider`)
`SystemPrompt.md` is completely neutral (no PDF or Spotify references). On every prompt, `SystemPromptProvider.GetSystemPrompt()` assembles sections in order:
1. Base curator prompt (`SystemPrompt.md`)
2. Active environment addendum (`ISoundtrackEnvironment.PromptInstructions` / disconnected hint)
3. Active music provider addendum (`IMusicProvider.PromptAddendum`, e.g., Link-mode vs Connect-mode guidance)
4. Instrumental-only constraint (`UserTasteProfileService`)
5. AI-mode constraint (`AiMusicCatalogService`)
6. User music taste profile (`UserTasteProfileService`)
7. Current session queue (`SoundtrackQueue` using generic `SegmentLabel`)
8. Recently played tracks (`RecentTrackHistory`)

### 5.3 Cross-Provider Local RAG (`LocalTrackCatalog` + `TrackResolutionHelper`)
`Data/spotify_catalog.db` (~89k tracks with audio features `energy`, `valence`, `instrumentalness`, `acousticness`, `tempo`) acts as a provider-agnostic mood/audio-feature index:
- Search results carry `ProviderHint = "spotify"` and `NativeIdHint = track_id`.
- When playing/queueing a catalog hit, `TrackResolutionHelper` builds a `TrackRequest` with both `NativeIdHint` and `Title`/`Artist`.
- On **Spotify**, `SpotifyCatalogAdapter.ResolveAsync` plays directly by native ID with zero search calls.
- On **any future non-Spotify provider**, `IMusicCatalog.ResolveAsync` sees `ProviderHint != ProviderId` and resolves by `Title + Artist` on its own catalog.

---

## 6. Configuration, Persistence & Running

### 6.1 Configuration & `.env` Loading
`CzytAI.AgentApp/Configuration/SecretsLoader.cs` loads `.env` (without overriding already-set OS environment variables) by checking in order:
1. Executable directory (`AppContext.BaseDirectory`)
2. Current working directory
3. Parent directories up to the repository root (so either `<repo>/.env` or `src/CzytAI.AgentApp/.env` works automatically)

Key environment variables (see [`src/CzytAI.AgentApp/.env.example`](../src/CzytAI.AgentApp/.env.example)):

| Variable | App | Purpose |
|---|---|---|
| `GEMINI_API_KEY` | `AgentApp` | Required for `CloudAgent` (Gemini API). |
| `SPOTIFY_CLIENT_ID` | `AgentApp` | Required for Spotify Connect / Link. |
| `SPOTIFY_CLIENT_SECRET` | `AgentApp` | Required only for Spotify Link mode. |
| `SPOTIFY_REDIRECT_URI` / `SPOTIFY_DEVICE_ID` | `AgentApp` | Optional overrides for Spotify Connect PKCE OAuth / target device. |
| `AGENT_IPC_PORT` | Both | Loopback WebSocket IPC port (default: `17420`). |
| `PERSONALIZATION_STRENGTH` | `AgentApp` | `Off`, `Subtle`, `Balanced` (default), or `Strong`. |
| `INSTRUMENTAL_ONLY` | `AgentApp` | `true` / `false` (default `false`). |
| `AI_MODE` / `AI_MODE_STYLE` / `AI_MODE_PLAYLISTS` | `AgentApp` | Overdrive AI-music mode settings. |
| `PDF_PAGE_WINDOW_SIZE` | `PdfReader` | Initial lookahead window size (`1`–`10`, default `3`). |

### 6.2 Local Persistence (`%LocalAppData%\czytAI-i-sluchAI-ai\`)

| File | Owner | Contents |
|---|---|---|
| `agent_state.json` | `CzytAI.AgentApp` | Window bounds/pin, theme, auto-sync, personalization, instrumental, AI-mode preferences. |
| `pdfreader_state.json` | `CzytAI.PdfReader` | Window bounds, theme, night-paper mode, sidebar, recent files, page positions, `3p` lookahead size. |
| `history.db` | `CzytAI.Core` | Recently played tracks keyed by `CanonicalKey` + `QualifiedId` (cooldown & no-repeats). |
| `taste_profile.json` | `CzytAI.Core` | Distilled Sonic DNA, preferred genres/artists, early-skip demotions, positive listens. |
| `ai_catalog_cache.json` | `CzytAI.Core` | Cached verified AI track pool. |
| `spotify-token.json` | `CzytAI.Music.Spotify` | Cached OAuth PKCE access/refresh token. |

### 6.3 Build, Test & Run Commands

```powershell
# Build entire solution
dotnet build src/czytAI-i-sluchAI-ai.slnx

# Run all automated tests (architecture isolation, core domain, PDF context, WebSocket IPC)
dotnet test src/czytAI-i-sluchAI-ai.slnx

# Launch apps independently in any order
dotnet run --project src/CzytAI.AgentApp
dotnet run --project src/CzytAI.PdfReader
```

---

## 7. Extension Guides

### 7.1 Adding a New External Input Environment (e.g., Browser Extension or EPUB Reader)
No changes to `CzytAI.AgentApp` or `CzytAI.Core` are needed:
1. Connect a WebSocket client to `ws://127.0.0.1:17420/env` (or `AGENT_IPC_PORT`).
2. Send a JSON-RPC 2.0 `env.hello` notification with your `envId`, `displayName`, environment-specific `promptInstructions`, `promptEmptyHint`, `hasActiveContext`, and any optional on-demand `tools` (JSON schemas).
3. Emit `env.context_changed` notifications on navigation/context shifts (including desired `debounceMs` and `startsNewContext`), and `env.context_reset` when closing/switching sources.
4. Handle incoming JSON-RPC requests `env.prepare_update` (return an `EnvironmentUpdate` with the extracted text) and `env.invoke_tool` (execute any tool you declared in `env.hello` and return `{ "output": "..." }`).

### 7.2 Adding a New Music Streaming Provider (e.g., YouTube Music, Apple Music, Local Audio)
1. Create a new `net10.0` class library `src/CzytAI.Music.<Provider>/` referencing **only** `CzytAI.Contracts`.
2. Implement the three required ports: `IMusicProvider`, `IMusicPlayer`, and `IMusicCatalog` (resolve `TrackRequest` via `NativeIdHint` when `ProviderHint == ProviderId`, otherwise search by `Title`/`Artist`/`Query`).
3. Optionally implement `IPlaybackStateReader`, `IUserListeningHistorySource`, and/or `IPlaylistSource` if the platform supports them.
4. Expose an `Add<Provider>(this IServiceCollection ...)` extension method and swap the music provider registration block in `src/CzytAI.AgentApp/App.xaml.cs`.

### 7.3 Switching the LLM Backend
Swap the model registration block in `src/CzytAI.AgentApp/App.xaml.cs` between `CloudAgent` (`GeminiChatModelClient` or `MicrosoftAIChatModelClient`) and `LocalAgent` (Ollama).
