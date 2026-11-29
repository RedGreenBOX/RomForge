# Roadmap
The core smoke tests and standalone SuperCompare CLI are available. Windows dev builds are published by GitHub Actions. Device validation is pending.
- [x] 1. Define test target and stable stack.
- [x] 2. Static audit of supplied MIK distribution, capability mapping.
- [ ] 3. Import previous prototype, implement WinUI 3 UI and validate build on Windows x64/ARM64.
- [ ] 4. Native format probing and fixture tests, verified tool registry, safe process runner.
- [ ] 5. ZIP/TAR/payload/Sparse/Super extraction with resumable cache.
  - The dev CLI can inspect and compare RAW/Sparse Super images and extract selected partitions without external tools.
  - Full OTA subset extraction and bounded ZIP/TAR/TGZ image import are implemented; import checks passed CI. Nested archives, resumable cache and broader payload operations remain open.
- [ ] 6. EROFS/EXT4 workspace and metadata-preserving roundtrip.
  - Initial raw EROFS/EXT superblock inspection and EROFS flat inode/directory reader; compressed data and metadata roundtrip remain open. Initial EXT direct-block and leaf-extent reader added; bounded deeper extent trees now implemented; HTree remains open. Unified virtual image reader, symlink data, EXT inline xattr inspection and bounded tree comparison added. EXT external xattr blocks and a bounded raw LZ4 block decoder added; restricted full-index, aligned, single-block LZ4 cluster mapping and EROFS inline/shared xattrs added; compact indexes, partial references, other layouts and complete metadata coverage remain open. Added numbered-blob workspace export, raw xattr ledger and restricted tree materialization; experimental Android-compatible mkfs.erofs and mke2fs/e2fsdroid build backends require externally supplied digest-pinned tools and metadata files. Added Android fs_config/file_contexts generation for representable metadata, revision-2 capability conversion and observed workspace roundtrip comparison. Native writers, link restoration and complete roundtrip validation remain open.
- [ ] 7. Boot/DTBO, device and ROM profiles, stock firmware inventory.
  - Read-only GKI v3/v4 boot/vendor_boot and DT table v0 inspection added; editing, legacy formats, validation and firmware inventory remain open.
- [ ] 8. HAL/VINTF, ABI and SELinux compatibility diagnostics.
  - Initial Android Fstab reader and explicit mount-point/filesystem comparison; no automatic edits. Added VINTF manifest inventory, ELF dynamic dependencies and text file_contexts inventory; full compatibility evaluation remains open. Added plain kernel configuration and build.prop inventories.
- [ ] 9. Declarative Oplus/AOSPA adapters and reviewable patches.
  - Initial three-source dry-run with build.prop and partition SHA-256 inventories, role-based candidates and permanent export/flash blockers. Automatic build.prop reading from supported raw system images added. Added isolated file-copy patch engine with mandatory source/result hashes; added data-only adapter policy narrowing built-in role selection, including an onyx AOSPA/Oplus/HyperOS example. Added explicit hash-pinned offline port recipe executor for selected OS images, and exact-precondition standalone build.prop/fstab text edits. Full image modification pipeline and actual ROM adaptation remain open. No new manual validation.
- [ ] 10. Rebuild, AVB and dynamic partition validation, installer export.
  - AVB header/footer and descriptor inspection, untrusted embedded digest check, single-slot logical partition capacity assessment and conservative rebuild preflight. Added experimental fixed-layout RAW Super rebuild with exact-size partition replacements, strict cross-slot metadata/extent checks, source/replacement/read-back SHA-256 and staged publication. Added experimental contiguous reallocation, liblp metadata serialization and data-only JSON resize recipes for healthy single-device images with identical slots. No new partition names, distinct slot layouts, signing or installer authorization. New code not yet validated.
- [ ] 11. Physical onyx testing: boot, radio, camera, fingerprint, power and recovery.
- [ ] 12. More Xiaomi device profiles, MediaTek and legacy formats, release packaging.
No universal boot guarantee. A checked item is not evidence of a bootable ROM.
