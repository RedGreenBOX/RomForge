# RomForge

A native Windows Android ROM engineering and porting toolkit written in C#.

## Scope
First validation target: POCO F7 (onyx), AOSPA Calcite / Android 17 hardware base, OxygenOS 17 / Android 17 donor, HyperOS 4 target firmware. No flashable output is approved until device, region, rollback, kernel and firmware compatibility are verified.

Target stack: .NET 11 / C# 15, WinUI 3 / Windows App SDK 2.7 stable, independent C# core, Windows x64/ARM64, optional isolated Linux image-build backend. Pin and verify upstream tools. No Python dependency for orchestration.

See [roadmap](ROADMAP.md), [MIK static audit](docs/MIK-AUDIT.md) and [architecture](docs/ARCHITECTURE.md) when added.

The repository contains experimental extraction, filesystem workspace, patching, Super and boot rebuilding, compatibility diagnostics and a first native WinUI 3 GUI. See [GUI instructions](docs/WINDOWS-GUI.md), [CLI pipeline](docs/PORT-PIPELINE.md) and [roadmap](ROADMAP.md). CLI and WinUI x64/ARM64 builds passed CI on commit c2f6425. The automatic dev workflow now builds and publishes CLI executables and complete GUI ZIP archives together; launch and physical device validation remain pending. Do not flash experimental output.

## Build and test
Use the .NET 11 SDK. From the repository root:

```sh
dotnet build tools/RomForge.SuperCompare -c Release
dotnet run --project tests/RomForge.Smoke -c Release
dotnet run --project tests/RomForge.Smoke -c Release -- --list
dotnet run --project tests/RomForge.Smoke -c Release -- native-writers erofs
```

The smoke runner reports all selected groups and returns a nonzero exit code if any fail. Windows GUI builds target x64 and ARM64 separately. Main pushes run Linux and Windows smoke groups once each before publishing four packages together to the rolling [dev prerelease](../../releases/tag/dev), with SHA-256 inventories. Pull requests run Core checks; the standalone GUI workflow is manual-only. Extract the entire GUI ZIP before launching RomForge.exe. CI and device results must be verified before use; checksums are not signatures.
