# RomForge

A native Windows Android ROM engineering and porting toolkit written in C#.

## Scope
First validation target: POCO F7 (onyx), AOSPA Calcite / Android 17 hardware base, OxygenOS 17 / Android 17 donor, HyperOS 4 target firmware. No flashable output is approved until device, region, rollback, kernel and firmware compatibility are verified.

Target stack: .NET 11 / C# 15, WinUI 3 / Windows App SDK 2.7 stable, independent C# core, Windows x64/ARM64, optional isolated Linux image-build backend. Pin and verify upstream tools. No Python dependency for orchestration.

See [roadmap](ROADMAP.md), [MIK static audit](docs/MIK-AUDIT.md) and [architecture](docs/ARCHITECTURE.md) when added.

The repository contains experimental extraction, filesystem workspace, patching, Super and boot rebuilding, compatibility diagnostics and a first native WinUI 3 GUI. See [GUI instructions](docs/WINDOWS-GUI.md), [GUI pipeline](docs/PIPELINE-GUI.md) and [roadmap](ROADMAP.md). RomForge is distributed exclusively as a graphical WinUI application for Windows x64 and ARM64. Download the architecture-specific EXE installer from [dev releases](../../releases/tag/dev), install for the current user and launch RomForge from Start. No command-line interface is required for the distributed application. Interactive launch and physical device validation remain pending. Do not flash experimental output.

## Developer build and test
Use the .NET 11 SDK. From the repository root:

```sh
dotnet build src/RomForge.Core -c Release
dotnet run --project tests/RomForge.Smoke -c Release
dotnet run --project tests/RomForge.Smoke -c Release -- --list
dotnet run --project tests/RomForge.Smoke -c Release -- native-writers erofs
```

The smoke runner reports all selected groups and returns a nonzero exit code if any fail. Windows GUI builds target x64 and ARM64 separately. Main pushes run Linux and Windows smoke groups once each before publishing two GUI EXE installers to the rolling [dev prerelease](../../releases/tag/dev), with SHA-256 inventories. The obsolete console project was removed after its 55 named commands were mapped to native GUI operations and the migration passed CI at 2cf10ba. Automated smoke tests remain a developer-only test harness. The GUI has 59 operations and a form-based editor for 17 recipe types. Pull requests run Core checks; the standalone GUI workflow is manual-only. Installers include all published WinUI and .NET dependencies. The separate manual GUI workflow produces developer artifacts only. Dev installers are unsigned; do not bypass Windows security warnings for untrusted files. CI and device results must be verified before use; checksums are not signatures.

Xiaomi firmware discovery and experimental verified transfer: [usage and limitations](docs/XIAOMI-FIRMWARE.md).

The default desktop workspace is a universal port preparation wizard. Device and Android versions are inferred from the three source folders; custom JSON profiles/adapters are optional advanced constraints. The onyx/OxygenOS profile is a separate example, not the default. Preparation remains experimental and never approves flashing.

The wizard also accepts supported full OTA payloads, ZIP/TAR archives with partition images, or already extracted folders. Archive imports are staged into a new workspace next to the selected source. Incremental OTA, unsupported filesystems and unsupported partition layouts remain explicit limitations.

The advanced operation catalog now supports live search by operation name. The image browser opens selected IMG and Super files automatically; extraction can select an output folder. The Super builder organizes native jobs, optional external tools and filesystem options into collapsible sections. No tool was removed.

Automatic source analysis also recognizes partition-scoped Android build properties and sparse system images. Single-device raw/sparse super.img import extracts supported logical partitions without expanding the entire container. Conflicting populated A/B copies or metadata slots require explicit advanced selection. Hardware and OEM compatibility still require independent review.
