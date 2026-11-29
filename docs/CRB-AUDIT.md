# CRB Android Kitchen 4.0.0 — static distribution audit
Date: 2026-11-29. Independent interoperability analysis. CRB is proprietary; no CRB code, assets, keys, executable files or translations are incorporated into RomForge. Neither supplied executable was executed. No license or integrity check was bypassed.

## Evidence
| Input | Bytes | SHA-256 |
|---|---:|---|
| crb-linux-x64.tar.gz | 10071718 | 7446ccb69261268dcd1fb50742f204134512c8fe26cd2ec3d5ab316146bc11c5 |
| crbplus-setup.exe | 9417188 | d5bf277e245ffcc1aed5830d26abd265165ea75bfa14c488ebe260994858a549 |

Linux archive: 38 entries (6 directories, 32 files), 23188565 expanded file bytes. Main executable 20518144 bytes; README identifies 4.0.0 x86_64. 26 JSON locales, each 1248 keys; every locale covers the English key set (translation accuracy not checked). Other files: launcher, demo script, third-party notice, detached 64-byte signature. Empty Projects directory. No separately shipped filesystem executables in this archive.
Main ELF: stripped x86-64 PIE, 32 sections, entry 0x7bfd00; GNU_RELRO, BIND_NOW, non-executable stack. Rust standard-library build paths, Tauri IPC/runtime Wry, Tokio identifiers and WebKit/GTK imports support a Rust/Tauri architecture. Exact Rust/Tauri versions and original source not recovered. strings -a -n 8 produced 32060 lines. Native application uses dynamic libraries including GTK3, WebKitGTK 4.1, GLib, libsoup 3, JavaScriptCore and libc. Launcher and README explicitly require GTK/WebKitGTK to be present. Thus "no dependencies" means no separate ROM-processing toolkit, not no OS libraries.
Windows installer: PE32 i386, 11 sections; Inno Setup Setup Data (7.0.0.3); version resource CRB Android Kitchen Setup 4.0.0. PE certificate/security directory is zero, so an embedded Authenticode signature is not present in this particular installer, despite the website describing signed installers. Detached/other signatures and authenticity were not validated. The Linux archive contains crb.sig but no signature verification was performed. The installer architecture is not proof of the installed application's architecture. Inner compressed payload was not extracted: innoextract/7z unavailable. No high-level native decompilation performed.

## Sources and confidence
A = actual package content, binary signatures/strings or locale keys; B = vendor's website, not independently tested; C = proposed RomForge design. Strings/labels demonstrate a feature surface, not completeness or correctness.
Vendor pages: https://www.crbplus.com/download and https://www.crbplus.com/ (consulted 2026-11-29). The site claims native in-process read/build, 30+ recognized formats, bounded streaming, ext4/f2fs/EROFS, no WSL, Windows x64/ARM64, Linux x64, macOS planned. Its APatch description conflicts with bundled THIRD-PARTY-NOTICES dated 2026-08-13, which says APatch is recognized but not applied; runtime capability unresolved. License server offline period and network behavior are vendor claims; no runtime/traffic audit performed.
Third-party notice identifies AOSP Apache-2.0 and erofs-utils dual-license with Apache-2.0 chosen by vendor. Reuse only independently obtained upstream code subject to its actual license, not CRB binaries.

## Functional mapping
| Area | Local evidence (A) | RomForge requirements (C) |
|---|---|---|
| Workspace | README, Projects, source/build state labels, ROM path strings | Immutable source manifests; separated stock/base/donor, trees, build products, metadata, journal, backups |
| Import | Extract.*, Archive.*; payload operation enum strings, Oplus my_* and FOTA pointers, archive nesting | Recursive bounded inspection, magic-based detection, full/delta distinction, selective extraction; never equate enum names with implemented operations |
| Filesystems | EROFS/F2FS/EXT4 strings, compression options, metadata coverage | Read-only virtual file tree first, staged read/write engines; support UID/GID, modes, links, xattrs, capabilities, contexts, hardlinks |
| Metadata | Files.Meta*, Coverage*, fs_config and file_contexts.bin strings | Path identity independent of Windows filesystem; exact ownership/labels; compiled context rules support; block unresolved paths rather than guess |
| Build | Build.AutoSize*, KernelNoFs, KernelNoAlgo, BuildCenter.* | Dry-run size, alignment, fixed/dynamic capacity and snapshot reserve; check kernel support and fstab before approval; re-open built image and compare |
| Dynamic partitions | BuildCenter.GroupSlot, ReservedUpdates, SuperContents | liblp geometry, headers, table checksums, extent bounds, groups, devices, slots; account for Virtual A/B |
| BootLab | Fstab.*, BootLabCenter.*, CONFIG_* strings, VNDRBOOT | Read boot/init_boot/vendor_boot/DTBO, ramdisk, kernel config, page size, compression; transactional changes, DTB lossless roundtrip where possible |
| Comparison | Files.CompareModeImages/Trees, CompareLegendMeta | Structured diff by path, file type, bytes, metadata; three-way base/donor/stock comparison plus output verification |
| App/framework | Apps.*, Afp.*, Deodex.*, BtPatch.* | Dependency map with uncertainty; reversible changes and dry-run; prioritize compatibility over disabling security |
| Packaging | Build.* package keys, OTA/sparse strings, Signing.* | Raw/sparse, update payload, installer export, AVB chain verification; no signing with vendor/test keys as production trust; no relock |
| Device | Device.* mode, slot, snapshot, logical, capacity, measured/assumed | Initially read-only ADB/fastboot facts; no auto-flash; enforce target/region/slot/rollback gates |
| Scripts | Demo script, script headers, CRB_PROJECT variables, imgextract builtin | Declarative allowlisted C# pipeline, typed steps, dry-run, scope-limited paths, cancellation and reproducible results; avoid arbitrary shell execution |
| UX | 1248 keys x 26 languages, themes, logs, cancellation | Russian and English first, resource parity tests, explicit state, granular progress and structured operation logs |

## Priority for POCO F7
- Keep AOSPA Android 17 (CLO/CAF) hardware and matching kernel/modules as base; Oplus Android 17 system donor; device/region-verified HyperOS 4 firmware as candidate set.
- Prioritize Oplus regional partition handling and metadata, Android OTA, dynamic partitions, EROFS, EXT4, boot/vendor_boot, FCM/VINTF, ELF dependencies, SELinux and kernel compression compatibility. F2FS and other vendor formats follow after core needs.
- Require stock/base/donor/output diff and deterministic recipe; never claim a port works from a static inventory. No cross-device bootloader, identity or calibration partition copying.

## Acceptance and remaining analysis
Completed: archive manifest and locale inventory; native architecture and dependencies; installer header/version/marker inspection; feature mapping from resources and binary strings; official documentation comparison; engineering requirements.
Pending: extract Windows installer using a compatible offline parser, compare installed PE with Linux ELF; native call graph/high-level decompilation and embedded UI resource analysis; licensed runtime tests with public synthetic image fixtures; actual Android 17 roundtrip testing and onyx validation. No malware verdict, no source reconstruction, no proven runtime performance or confirmed support for every advertised feature.
