# Roadmap
Status as of initial commit: only design/static audit and image probe source are present. Compilation and device validation pending.
- [x] 1. Define test target and stable stack.
- [x] 2. Static audit of supplied MIK distribution, capability mapping.
- [ ] 3. Import previous prototype, implement WinUI 3 UI and validate build on Windows x64/ARM64.
- [ ] 4. Native format probing and fixture tests, verified tool registry, safe process runner.
- [ ] 5. ZIP/TAR/payload/Sparse/Super extraction with resumable cache.
- [ ] 6. EROFS/EXT4 workspace and metadata-preserving roundtrip.
- [ ] 7. Boot/DTBO, device and ROM profiles, stock firmware inventory.
- [ ] 8. HAL/VINTF, ABI and SELinux compatibility diagnostics.
- [ ] 9. Declarative Oplus/AOSPA adapters and reviewable patches.
- [ ] 10. Rebuild, AVB and dynamic partition validation, installer export.
- [ ] 11. Physical onyx testing: boot, radio, camera, fingerprint, power and recovery.
- [ ] 12. More Xiaomi device profiles, MediaTek and legacy formats, release packaging.
No universal boot guarantee. A checked item is not evidence of a bootable ROM.
