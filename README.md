# CryptoFlowIntelligence (CFI)

[![CI](https://github.com/superglue1/CryptoFlowIntelligence/actions/workflows/ci.yml/badge.svg)](https://github.com/superglue1/CryptoFlowIntelligence/actions/workflows/ci.yml)

Real-time backend that receives market signals over webhooks, keeps market state in PostgreSQL, builds a structured context for each signal and asks an LLM (Claude) for a decision. A separate worker then tracks the result.

This is my personal project. The public version contains the engineering part only: production prompts, scoring weights and trading rules are replaced with neutral demo values.

## How it works

```mermaid
flowchart LR
    TV[TradingView webhooks] --> API[CFI.Api]
    API --> DB[(PostgreSQL)]
    API --> CH[In-process channel]
    CH --> SR[SignalRouterService]
    SR --> CB[Context builder]
    DB --> CB
    CB --> AI[Claude API]
    AI --> DB
    BN[Binance REST] --> W[CFI.Workers]
    W --> DB
```

1. `POST /webhook/luxalgo` checks the shared secret, cleans up and validates the payload, and removes duplicates with a unique index.
2. The signal id goes into a channel, so the webhook answers immediately.
3. A background service builds the context: recent signals, price structures, candles and volume profile.
4. The model returns JSON, which is parsed and stored together with the prompt version and token usage.
5. `CFI.Workers` follows open recommendations using prices from Binance.

## Tech stack

C# / .NET 8, ASP.NET Core Minimal API, EF Core, PostgreSQL, Docker, Serilog, xUnit, Claude API, Binance REST and WebSocket

## Project structure

| Project | Responsibility |
|---|---|
| `CFI.Domain` | Entities and enums, no dependencies |
| `CFI.Application` | Detectors, parsers, scoring, prompt composition, AI client |
| `CFI.Infrastructure` | EF Core, PostgreSQL, Binance clients |
| `CFI.Api` | Webhooks, HTTP API, background signal processing |
| `CFI.Workers` | Position tracking, market data ingestion |

## Things worth looking at

- `RawMessageParser`: restores two prices that the source sends glued together without a separator, by generating candidates and checking them against a reference price.
- `PromptLoader`: composes prompts from embedded files and versions them, so every decision can be traced to its prompt.
- `StructureMaintenanceService`: keeps price structures in sync with the market when webhooks are lost.
- `SlidingVolumeWindow`: thread-safe sliding window over one-second buckets.

## Run locally

Requires Docker and the .NET 8 SDK or newer.

```bash
cp .env.example .env        # fill in the values
docker compose up -d postgres

dotnet tool install --global dotnet-ef --version 8.0.10
export ConnectionStrings__Postgres="Host=localhost;Database=cfi;Username=cfi;Password=<your password>"
dotnet ef database update --project src/CFI.Workers

docker compose up -d --build
```

The API listens on `http://localhost:5138`.

Raw trade ingestion and the flow detectors are switched off by default to keep the database small. They can be enabled in `src/CFI.Workers/Program.cs`.

## Tests

```bash
dotnet test
```

## Disclaimer

Portfolio project, not financial advice. Not affiliated with TradingView, LuxAlgo or Binance.
