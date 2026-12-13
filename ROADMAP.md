# Roadmap
The independent Core and developer smoke runner are implemented. The former SuperCompare CLI was removed after the GUI migration passed CI at 2cf10ba. After transfer to RedGreenBOX, Linux and Windows smoke groups (17/17 each), CLI dev publication and both WinUI architectures succeeded at commit c2f6425. Unified CLI/GUI publication succeeded at cd13ac2. User-facing distribution is now GUI-only; all supported operations are invoked directly through native GUI forms. Device validation remains pending.

## Verification status
- [x] Static audit and hardening passes across format readers, archive import, workspace/pipeline, native writers and GUI cancellation.
- [x] Named smoke groups with aggregate failures and synthetic native filesystem roundtrip fixtures.
- [x] Confirm successful CI on Windows/Linux and GUI x64/ARM64 (c2f6425).
- [x] Confirm unified CLI/GUI dev release publication (cd13ac2).
- [x] Confirm GUI-only EXE installer publication and x64 install/uninstall payload verification (b9c5f58).
- [ ] Verify ARM64 installation and interactive GUI launch.
- [x] Map all 55 named legacy commands to native GUI operations and verify migration build (2cf10ba).
- [x] Remove the obsolete console project and its CI build.
- [ ] Verify the new recipe editor and structured reports interactively.
- [ ] Verify integrated single-window shell, navigation guards, persisted theme and Super capacity visualizations on Windows.
  - Main operation selector expanded to 32 operations in six views (all, images, workspaces, boot, compatibility, builds); added Fstab, build.prop, kernel, VINTF, ELF, SELinux contexts, workspace materialization, metadata export, Boot extraction and Ramdisk editing. Compilation and release passed at 1a6de5b. Added 24 further operation forms (56 total), including Super compare/extract, raw/sparse inspection, native and external build entry points, AVB, Boot, compatibility and link restoration. Windows link restoration is restricted to host-compatible paths and may require symlink privileges. Migration CI passed at 2cf10ba; legacy CLI and its CI build removed; Added a schema-driven native recipe editor covering all 17 recipe-based operations; supports optional fields, nested lists, numeric precision, example templates and new-file save. Structural validation is not a substitute for the operation's hash and compatibility checks. New editor CI and interactive testing pending.
- [ ] Verify actual release artifacts and real onyx firmware roundtrips.
- [ ] Independent device/region/rollback/AVB and hardware validation; experimental outputs are not flash-approved.

- [x] 1. Define test target and stable stack.
- [x] 2. Static audit of supplied MIK distribution, capability mapping.
- [ ] 3. Import previous prototype, implement WinUI 3 UI and validate build on Windows x64/ARM64.
  - Initial unpackaged native WinUI 3 project, direct Core integration for ten operations, file/folder pickers, cancellation and JSON preview. Separate x64/ARM64 GUI artifact workflow; added project JSON persistence and a three-step WinUI wizard for source selection, explicit OS partition selection, recipe generation and review-workspace staging. Added native IMG browser, explicit Android text editor preview/recipe export and graphical Super size/allocation preview. Added tool registry and multi-partition pipeline recipe editor, explicit workspace text patch preview/export/application, and direct experimental Super pipeline launch. Full image adaptation wizard, build/launch validation and packaging remain open.
- [ ] 4. Native format probing and fixture tests, verified tool registry, safe process runner.
  - User-supplied SHA-256 tool registry with explicit digest verification, no download or automatic execution on load. ToolRunner rechecks hashes at invocation; provenance and isolation remain open.
- [ ] 5. ZIP/TAR/payload/Sparse/Super extraction with resumable cache.
  - The GUI can inspect and compare RAW/Sparse Super images and extract selected partitions without external tools.
  - Full OTA subset extraction and bounded ZIP/TAR/TGZ image import are implemented; import checks passed CI. Nested archives, resumable cache and broader payload operations remain open.
- [ ] 6. EROFS/EXT4 workspace and metadata-preserving roundtrip.
  - Initial raw EROFS/EXT superblock inspection and EROFS flat inode/directory reader; compressed data and metadata roundtrip remain open. Initial EXT direct-block and leaf-extent reader added; bounded deeper extent trees and legacy single/double/triple indirect block reads now implemented; Added restricted linear enumeration of HTree directories with root/index bounds checks; complete index topology and checksum validation remain open. Unified virtual image reader, symlink data, EXT inline xattr inspection and bounded tree comparison added. EXT external xattr blocks and a bounded raw LZ4 block decoder added; restricted full-index, aligned, single-block LZ4 cluster mapping and EROFS inline/shared xattrs added; added restricted compact 2B/4B indexes for aligned single-block LZ4 heads; unaligned heads, big pclusters, partial references, other layouts and complete metadata coverage remain open. Added numbered-blob workspace export, raw xattr ledger and restricted tree materialization; experimental Android-compatible mkfs.erofs and mke2fs/e2fsdroid build backends require externally supplied digest-pinned tools and metadata files. Added Android fs_config/file_contexts generation for representable metadata, revision-2 capability conversion and observed workspace roundtrip comparison. Added opt-in Linux content/link materialization for unique ordinary files, observed regular hardlinks and internal relative symlinks; Android metadata application and builder integration remain open. Added shared dry-run metadata representability assessment used by pipeline recipe generation before external tools run. Added experimental native 4KiB FLAT_PLAIN EROFS writer directly from complete EROFS ledgers with inline xattrs, regular inode aliases and symlink bytes, observed readback checks. Added optional native LZ4 full-index compression of aligned 16KiB runs into one block, plain fallback, explicit native backend for partition rebuild/Pipeline/WinUI. No AVB on write; timestamps explicitly supplied because ledger lacks them. Full-index LZ4 reader extended for bounded CBLKCNT physical extents and unaligned heads. Added initial EXT4 group/inode-table layout planning without image serialization. Added restricted native 32-bit journal-free EXT4 serialization with block groups/bitmaps, inode tables, inline extent roots, directory entries, external xattr blocks, observed regular hardlinks and symlink targets; explicit native-ext4 backend in CLI/Pipeline/GUI. Added external extent tree serialization with bounded depth, metadata block accounting and inline xattrs when the whole set fits. Added CRC32C verification for primary superblock, referenced group descriptors and Linux inodes on metadata_csum input. Added optional metadata_csum serialization for native 32-bit EXT4 (superblocks, group descriptors, bitmaps, inode records, external extent nodes, linear directory tails and xattr blocks); reader verifies corresponding observed structures except HTree index nodes and backup superblocks. Added opt-in 64-byte group descriptors with full bitmap CRC32C (current 32-bit physical block and group limits retained), inferred zero-block sparse placement with digest-pinned planning/writeback, and native compact 2B/4B LZ4 index emission for aligned single-block physical clusters. Added restricted compact big-pcluster reading for aligned HEAD1 and bounded CBLKCNT, and optional FLAT_INLINE tail packing of regular files and symlinks (native writer/Pipeline/GUI). Added whole-file fragment extraction from a flat packed inode with range checks; partial/compressed packed fragments and fragment writing remain open. Compressed inline tails, fragment packing, compact big-pcluster writing, journal, full 64-bit addressing, independent fsck, full filesystem integrity verification, general EROFS compression/fragment coverage and complete roundtrip validation remain open.
- [ ] 7. Boot/DTBO, device and ROM profiles, stock firmware inventory.
  - Read-only GKI v3/v4 boot/vendor_boot and DT table v0 inspection added; Added bounded newc/crc CPIO reader/writer, raw/gzip ramdisk inventory and explicit text edits, section extraction and restricted unsigned GKI v3/v4 boot/init_boot/vendor_boot repack including named vendor v4 fragment replacement. Added legacy LZ4 ramdisk decode and greedy match re-encoding with literal-only fallback. Signed/AVB images, modern LZ4 frames, multiple CPIO archives, legacy formats, integration and real firmware validation remain open.
- [ ] 8. HAL/VINTF, ABI and SELinux compatibility diagnostics.
  - Initial Android Fstab reader and explicit mount-point/filesystem comparison; no automatic edits. Added VINTF manifest inventory, ELF dynamic dependencies and text file_contexts inventory; added explicit VINTF name/version/instance observations and same-class/machine ELF dependency candidates from workspaces. Added unified hash-pinned firmware compatibility recipe and CLI: role-separated VINTF matrix observations in both directions, explicit VNDK version/property inventory and ELF candidate scan, SELinux CIL literal type/label and mapping-version observations, ARM64 kernel module ELF .modinfo/vermagic inventory and pinned config checks. Added static init.rc service/import/reference inventory, executable path/mode and duplicate declaration diagnostics, Oplus-name candidates, and opt-in ELF dynamic symbol name observations against direct DT_NEEDED candidates. Full libvintf semantics, compiled SELinux policy, kernel symbol CRC/signature verification, linker namespaces, symbol ABI and runtime compatibility remain open. Added plain kernel configuration and build.prop inventories.
- [ ] 9. Declarative Oplus/AOSPA adapters and reviewable patches.
  - Initial three-source dry-run with build.prop and partition SHA-256 inventories, role-based candidates and permanent export/flash blockers. Automatic build.prop reading from supported raw system images added. Added isolated file-copy patch engine with mandatory source/result hashes; added data-only adapter policy narrowing built-in role selection, including an onyx AOSPA/Oplus/HyperOS example. Added explicit hash-pinned offline port recipe executor for selected OS images, and exact-precondition standalone build.prop/fstab text edits. Added transactional workspace blob patching with ledger hash updates, restricted partition rebuild orchestration and explicit Super recipe preparation. Added single-command experimental workspace-to-patched-partitions-to-Super pipeline. Added onyx-specific preparation workflow for explicit hash-pinned source/target mappings, native workspace export, donor identity text edits sourced from base system properties, conservative base fstab type proposals with unchanged security flags, pinned pipeline recipe and unresolved compatibility report. Added optional onyx compatibility scan over temporary patched workspace copies before publishing the preparation report. Actual HAL/kernel/SELinux adaptation, first-stage ramdisk mapping, and full metadata roundtrip remain open. No new manual validation.
- [ ] 10. Rebuild, AVB and dynamic partition validation, installer export.
  - AVB header/footer and descriptor inspection, untrusted embedded digest check, single-slot logical partition capacity assessment and conservative rebuild preflight. Added experimental fixed-layout RAW Super rebuild with exact-size partition replacements, strict cross-slot metadata/extent checks, source/replacement/read-back SHA-256 and staged publication. Added experimental contiguous reallocation, liblp metadata serialization and data-only JSON resize recipes for healthy single-device images with identical slots. Added offline AVB RSA verification using explicit serialized public-key SHA-256 pin, named hash/hashtree descriptor verification and bounded standalone dm-verity v1 hash-tree generation. Added experimental single-partition signed VBMeta generation and hash/hashtree footer output with caller-supplied RSA PEM and explicit serialized public-key pin, no FEC or verification-disable flags, mandatory offline readback. Added experimental selected-partition firmware pipeline: verified workspace rebuild, explicit logical hashtree footer before Super allocation, ramdisk edit and unsigned GKI repack, Boot hash footer, multi-descriptor aggregate signed VBMeta, SHA-256 manifest and explicit unchanged logical partition list. No new partition names, distinct slot layouts, full AVB chain/rollback trust, FEC or installer authorization. New code not yet validated.
- [ ] 11. Physical onyx testing: boot, radio, camera, fingerprint, power and recovery.
- [ ] 12. More Xiaomi device profiles, MediaTek and legacy formats, release packaging.
No universal boot guarantee. A checked item is not evidence of a bootable ROM.

## Xiaomi firmware discovery
- [x] Inspect XM Firmware Updater source and define strict release matching.
- [x] Add native C# read-only catalog search and region/Android/version filtering; add GUI operation and offline smoke cases (CI pending).
- [ ] Read device/ROM metadata automatically; validate live catalog, download delivery, resumable verified cache, compatibility and project wizard integration.

- [x] Add stock build.prop exact release inference, experimental bounded ZIP transfer, checksum verification and reusable cache, GUI operations and offline tests (CI pending).
- [ ] Verify actual delivery chain, add resumable transfers and integrate custom ROM requirements and project wizard; independently validate device/rollback/signatures.

- [x] Add opt-in exact stock firmware preparation in the native project wizard, persisted settings, isolated extraction and review manifest (CI and live network pending).
- [ ] Resume partial transfers, validate delivery and actual firmware compatibility on hardware.

- [x] Add HTTP Range resume and per-package locking with strict range validation and final full checksum checks (offline tests added, CI pending).
- [ ] Validate actual delivery, resume and device-specific FW/rollback/signature compatibility end-to-end.

- [x] Add deterministic end-to-end firmware HTTP simulations and confirmed regional stock codename handling (new CI pending); current onyx catalog and detail pages inspected.
- [ ] Obtain real ZIP delivery evidence and independent OEM provenance, hardware SKU and anti-rollback validation before any flash approval.

- [x] Add catalog-verified local ZIP fallback in the wizard and an opt-in real-network delivery/cache/extraction harness; CI and live execution pending.

- [x] Inventory optional OTA identity and declared Xiaomi anti-version, reject contradictory metadata, report missing device counter and OEM signature evidence; add offline tests and one path-scoped live CI trigger (execution pending).
- [ ] Independently verify the real download and hardware anti-rollback/OEM provenance. Keep flashing disabled.

- [x] Remove device-specific desktop defaults; add source-derived universal review profile, simplified project wizard and automatic eligible partition selection (CI and UI review pending).
- [ ] Direct archive-to-project preparation, broader partition-layout and vendor adapter coverage, real-device validation.

- [x] Add direct source archive / full payload import to the wizard using existing bounded native extractors and transactional workspace creation (CI pending).

- [x] Simplify advanced desktop pages: searchable operation catalog, automatic image opening, optional external tools, grouped Super options and clearer navigation (Windows UI verification pending).

- [x] Extend vendor-neutral identity resolution, Android version parsing, sparse system metadata and single-device raw/sparse Super source import. Reject ambiguous slots and conflicting identity evidence; add synthetic regression fixtures (CI pending).

- [x] Align automatic partition eligibility with executor format checks and register a full generic project analysis/save/prepare/hash verification regression test. Execution pending CI.

- [x] Connect the project wizard's review IMG stage to automatic metadata-aware EXT4/EROFS workspace export, SHA-256 verification, aggregate content budget and per-partition report. Synthetic regression cases added; new CI and interactive review pending.
- [ ] Connect prepared workspaces to reviewed native Super build recipes and end-to-end execution with explicit target layout; validate real images and adaptation separately.

- [x] Generate a reviewed native Super pipeline recipe directly from the project workspace set with explicit RAW target Super, strict identical slot checks, unique existing partition mapping, manifest pins and conservative capacity preflight; synthetic cases added, CI pending.
- [ ] Connect reviewed recipes to experimental execution in the project wizard, implement adaptation and validate actual firmware images.

- [x] Connect the reviewed project Super recipe to direct experimental execution, confirmation, per-stage progress, cancellation and result reporting; add end-to-end synthetic build regression cases. CI and interactive review pending.
- [ ] Integrate reviewed adaptation changes and comprehensive final validation/export before physical testing.

- [x] Add conservative generic build.prop/fstab proposal preview, explicit recipe inclusion, pinned text patches and growth budget to the project wizard; synthetic patch integration checks added, CI pending.
- [ ] Add broader role-aware compatibility evidence and reviewed adaptation rules for HAL/init/kernel/SELinux; verify on real device images.

- [x] Connect existing static compatibility analyzers to project wizard, including reviewed patched inputs, evidence budgets, grouped findings, cancellation and persistent JSON report; new CI pending.
- [ ] Validate final rebuilt images, full runtime compatibility and physical target behavior; integrate experimental export.

- [x] Add independently verified experimental ZIP review export with all logical partition readback, preserved partition digests, reference images, manifest and checksums; synthetic tests added, CI pending.
- [ ] Integrate final-image compatibility evidence and complete firmware composition; validate AVB, runtime and real devices. Review ZIP is not an installable ROM.

- [x] Add static compatibility evidence extracted directly from final rebuilt Super, bind report to image digests, include coverage and report in the review ZIP; synthetic regression added, CI pending.
- [ ] Extend evidence to untouched logical partitions and boot/runtime/AVB; retain explicit unknowns and device validation.

- [x] Extend final review with digest-verified unchanged standard OS partitions and reference boot/DTBO structure, section digests and omission reasons; synthetic coverage added, CI pending.
- [ ] Establish pinned kernel configuration/release and deeper first-stage mount evidence, complete hardware compatibility and physical testing.

- [x] Add bounded ramdisk, first-stage mount and raw ARM64 kernel banner/config observations to final diagnostics; compare filesystem types and module release evidence. Synthetic tests added; CI pending.
- [ ] Support additional kernel compression and ramdisk formats, confirm actual hardware ABI and validate device boot/runtime.

- [x] Support bounded gzip/legacy-LZ4 ARM64 kernel evidence and gzip module metadata; add grouped evidence-based adaptation recommendations to final report. CI pending.
- [ ] Extend supported compression and validate target kernel ABI, VINTF and runtime on actual firmware/device.

- [x] Add source component comparison to the wizard: pinned same-partition file evidence and ELF/VINTF/init structural differences. Synthetic regression added; CI pending.
- [ ] Add targeted selection of reviewed adaptation proposals and compare before/after diagnostic evidence. Runtime and physical-device validation remain pending.

- [x] Add individual text-proposal selection, before/after static diagnostics, transactional original/selected recipe history and pre-build restore in the wizard. Synthetic regressions added; CI pending.
- [ ] Broaden reviewed adaptation rules and validate on real firmware; full binary compatibility, AVB and physical-device behavior remain unresolved.

- [x] Add file-specific manual component review tasks to project, before/after and final-image diagnostics (ELF providers, init declarations, HAL requirements, kernel/policy evidence). Synthetic checks added; CI pending.
- [ ] Validate actual target component compatibility and introduce additional narrowly scoped reviewed adaptation rules only where evidence supports them.

- [x] Add an explicit local whole-project verification harness for hash-pinned extracted images and Super, with six pre-build or eight optional offline build/export stages and failing-stage reports; synthetic test added, CI pending.
- [ ] Execute on actual authorized AOSPA/OxygenOS/HyperOS Onyx input images. No real-image or device success claimed.

- [x] Record candidate Onyx Android 17 sources and update the firmware-only live check to OS4.0.2.0.XOLMIXM; live results pending.
- [ ] Acquire and independently pin complete source images and the correct RAW Super; execute local whole-project verification.
