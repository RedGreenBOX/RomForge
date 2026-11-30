# Architecture decision
Use .NET 11 and C# 15 stable; target WinUI 3 with Windows App SDK 2.7.0 stable (2026-11-17), pending Windows integration tests. Core stays independent of Windows UI so developer tests can run cross-platform. The only end-user application is the native WinUI GUI; the former CLI project has been removed. Do not use preview SDKs.
- App: MVVM, Fluent UI, accessible Russian/English strings, x64/ARM64.
- Core: import/probe, structured manifests, immutable source hashes, transactional resumable stages, cancellation, bounded parallel I/O.
- Backends: verified native Windows tools first; isolated WSL2 Linux workspace on ext4 for metadata-sensitive tasks (UID/GID, modes, xattrs, symlinks, capabilities, SELinux labels, hardlinks). Never use NTFS extraction as authoritative build tree.
- Tool registry: upstream URL, exact version, license, platform, SHA-256, expected commands, capability tests. Execute explicit absolute paths with argument arrays, not shell strings; capture stderr and exit codes. Never run scripts from ROM archives.
- Compatibility: identify target codename, SoC, ABI, API, SPL, VNDK/FCM, VINTF HAL instances, init services, fstab, dynamic partition geometry, A/B slots, boot header, kernel module ABI, AVB chain and anti-rollback.
- Planner: source roles base/donor/stock; declarative rules with evidence, dry-run, diff, blocked/unknown/approved states. Preserve target hardware and firmware provenance. Do not assume same SoC equals compatibility.
- Output: build staging area, metadata roundtrip, partition size/group limits, AVB verification, installer generation only after gates. No automated flashing in initial releases.
- Firmware: stock HyperOS 4 is required for onyx case but modem/dsp/bluetooth etc. remain candidates until regional/build/rollback compatibility verified. Never take donor bootloader, persist, modemst, fsg, calibration or identity partitions.
- Security: reject traversal, symlink escape, case collisions and resource exhaustion; never silently disable SELinux or AVB; do not redistribute OEM ROMs or unlicensed binaries.
References: https://devblogs.microsoft.com/dotnet/announcing-dotnet-11/ ; https://learn.microsoft.com/windows/apps/windows-app-sdk/release-channels ; https://source.android.com/docs/core/architecture/kernel/erofs ; https://android.googlesource.com/platform/build/ .
