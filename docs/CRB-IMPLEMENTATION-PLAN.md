# RomForge: CRB-inspired engineering decisions
This plan supplements, not replaces, ROADMAP.md and ARCHITECTURE.md. Use clean-room implementations and documented AOSP/upstream formats. Existing .NET 11/C# 15 and WinUI 3 decisions remain.

## Design constraints
A single application distribution with no mandatory WSL/Python/external CLI is the long-term goal. WSL and digest-pinned tooling remain temporary optional backends until equivalent native functionality is proven. Keep core UI-independent and C#-first; permissively licensed native libraries may be used behind managed interfaces for complex filesystems and codecs. Do not reimplement a mature filesystem writer merely to remove one dependency before roundtrip tests exist.
A Windows extracted directory alone is not an authoritative Android filesystem tree: record exact Linux names/case, ownership, file types, link graph, xattrs and file contexts in an independent metadata store. Case collisions and unsafe paths are not silently normalized. Use virtual read-only inspection and selective extraction.

## Deliverables with gates
1. [ ] Native sparse writer and validated raw roundtrip (RAW/FILL/DONT_CARE/CRC).
2. [ ] Payload v2 operation extraction with per-operation/output hashes; unsupported and missing-base delta operations fail closed.
3. [ ] Complete liblp reader, logical extent extraction, group and slot budgets.
4. [ ] Unified random-access read-only image filesystem and nested archive inspector; EROFS/EXT4 first, F2FS later.
5. [ ] Metadata ledger: UID/GID/modes, symlinks/hardlinks, xattrs, capabilities, SELinux rules; metadata coverage validator.
6. [ ] Boot image/DTBO and kernel capability inventory; fstab and compression preflight.
7. [ ] Three-source diff and transactional workspace with immutable provenance and reversible edits.
8. [ ] Filesystem build backends with dry-run sizing, verified re-open and tree/metadata equivalence.
9. [ ] Oplus/AOSPA adapter, device-specific rules, HyperOS 4 firmware review, HAL/ABI/VINTF/SELinux diagnostics.
10. [ ] Validated Super/AVB/OTA packaging and safe export; no automatic firmware flash.
11. [ ] Native WinUI workflow, logs, queue, bounded memory, cancellation, RU/EN locale parity.
12. [ ] Licensed benchmark comparison using generated fixtures; physical onyx boot/hardware tests, then more Xiaomi profiles.

Every module needs positive, truncated, corrupt, overflow and unsupported-format cases. Use public tools as independent verification oracles. Record actual bytes, time and peak memory rather than claiming performance based on language choice. Require new output hash and unchanged source hashes; fail closed on insufficient evidence. The list is a technical backlog, not a claim of implemented features.
