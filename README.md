# AI Memory Agent / AI 记忆馆

AI Memory Agent is a local-first Windows desktop application for importing,
organizing, and searching supported local conversation data.

This repository is a source-only development snapshot. It does not provide an
official installer, signed binary, update channel, or stable-release guarantee.

## Privacy model

- Imported source data remains read-only.
- Raw records are preserved as immutable evidence.
- Derived search indexes can be deleted and rebuilt.
- Local conversation data, databases, and application state are excluded from Git.
- The application does not require a cloud AI service for its current features.

## Build

Requirements: Windows x64 and the .NET SDK selected by `global.json`.

```powershell
dotnet build AIMemoryAgent.sln --configuration Release
```

## Verification

```powershell
dotnet run --project tests/AIMemoryAgent.PhaseETests --configuration Release
dotnet run --project tests/AIMemoryAgent.PhaseDTests --configuration Release
dotnet run --project tests/AIMemoryAgent.CanonicalTests --configuration Release
dotnet run --project tests/AIMemoryAgent.UnitTests --configuration Release
dotnet run --project tests/AIMemoryAgent.IntegrationTests --configuration Release
dotnet run --project tests/AIMemoryAgent.ArchitectureTests --configuration Release
dotnet run --project tests/AIMemoryAgent.WinUIParityTests --configuration Release
```

The user interface is primarily Simplified Chinese. Development and diagnostic
commands are intended for contributors, not normal use.

## Project status

The code is under active development. Public binary distribution and code signing
are intentionally outside this repository's current scope.

See [PRIVACY.md](PRIVACY.md), [SECURITY.md](SECURITY.md), and
[CONTRIBUTING.md](CONTRIBUTING.md) before using or contributing.
