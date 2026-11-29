# RomForge

A native Windows Android ROM engineering and porting toolkit written in C#.

## Scope
First validation target: POCO F7 (onyx), AOSPA Calcite / Android 17 hardware base, OxygenOS 17 / Android 17 donor, HyperOS 4 target firmware. No flashable output is approved until device, region, rollback, kernel and firmware compatibility are verified.

Target stack: .NET 11 / C# 15, WinUI 3 / Windows App SDK 2.7 stable, independent C# core, Windows x64/ARM64, optional isolated Linux image-build backend. Pin and verify upstream tools. No Python dependency for orchestration.

See [roadmap](ROADMAP.md), [MIK static audit](docs/MIK-AUDIT.md) and [architecture](docs/ARCHITECTURE.md) when added.

The repository contains experimental extraction, filesystem workspace, patching, Super and boot rebuilding, compatibility diagnostics and a first native WinUI 3 GUI. See [GUI instructions](docs/WINDOWS-GUI.md), [CLI pipeline](docs/PORT-PIPELINE.md) and [roadmap](ROADMAP.md). GUI artifacts are produced by the separate Windows GUI build workflow; successful build/launch and physical device validation remain pending. Do not flash experimental output.
