# Project AGENTS.md — BlankProject (Atlantis Standalone Project)

## Structure

- `atlantis.project.json` — project manifest locking `engineVersion`, `entryScene`, `assetsRoot`, and gameplay projects.
- `assets/` — hand-authored scene/mesh sources and `asset_catalog.txt`.
- `src/Launcher/` — thin managed platform entrypoint referencing `GameLogic`.
- `src/GameLogic/` — pure managed C# gameplay assembly (zero direct P/Invoke or `unsafe` pointers, preserving future iOS Mono AOT + Interpreter hot-update viability per ADR 0243).

## Verification Commands (Windows PowerShell)

1. Verify SDK and project prerequisites:
   `& "$env:ATLANTIS_SDK_ROOT\bin\atlantis_doctor.exe" --project . --json`
2. Build standalone C# gameplay projects (requires `ATLANTIS_SDK_ROOT`):
   `dotnet build src/Launcher/Launcher.csproj`
