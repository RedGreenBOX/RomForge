# MIK 4.3b reverse engineering (static)
Source: supplied MIK4.3b.zip SHA-256 aaffee6283bc4e7a00db93d647eea7d50b5f4fb7c7de91c033a1a056ced58762. This is an independent behavioral specification, not recovered or redistributed source code. No executables or extracted scripts were executed.

## Native GUI
Both MIK.exe and MIK64.exe are native PE32+ x86-64, no CLR header, 614912 bytes each, version 4.3.0.3128. SHA-256: MIK.exe 8b878ecb3221e9c1fe8c61cd41b4024654468668579e20556793bb2d92b9039b; MIK64.exe 69385fbf5fe65951da986e6c19ff7cf67931200ea312f103e22c3f7d18033287. The executable code sections are byte-identical; 1184 bytes differ across the full files. GNU objdump generated 132402 lines per executable including headers, padding and continuation lines (not instruction count). Exception directory contains 847 runtime-function records, not necessarily all functions. PE lacks relocation and security directories; DllCharacteristics=0. Do not infer a compiler or language solely from these headers.

Selected UTF-16 string cross-references in MIK.exe, preferred virtual addresses:
| Code address | Referenced tool/string |
|---|---|
| 0x140010ace | payload_dumper.exe |
| 0x1400290b7 | erofs/extract.erofs.exe |
| 0x1400090cc | erofs/mkfs.erofs.exe |
| 0x140008c0e, 0x140030052 | fspatch.exe |
| 0x140030581, 0x140030867 | make_ext4fs.exe |
| 0x14003b002 | makesuper/lpmake.exe |
| 0x1400293b2, 0x140029815, 0x14002fe85 | _fs_config.txt |
| 0x140026f51 | Apktool decode command |
| 0x140046d93, 0x140046dea, 0x140046e2f | CreatePipe |
| 0x140046f9c | CreateProcessW |
| 0x140046ff3 | WaitForSingleObject |
| 0x1400472ed | GetExitCodeProcess |

Process wrapper constructs startup info, creates optional pipes, starts process, closes inherited handles, optionally waits and retrieves exit code. Import table also includes ReadFile, WriteFile, TerminateProcess. Strings indicate cmd.exe and shell redirection. RomForge uses typed argument arrays, verified explicit paths, concurrent output draining, cancellation and nonzero-exit handling rather than shell concatenation. Exact complete GUI call graph and all indirect branches have not been recovered.

## Five extracted PyInstaller entry modules
CArchive cookies and TOC decoded; entry scripts decompressed and Python 3.7/3.8 marshal code objects parsed without executing them. Function names, constants, imports and nested code objects inspected. Bytecode has not been translated into complete original source.
| Module | Python | Entry bytecode record bytes | Behavior supported by code-object metadata |
|---|---|---:|---|
| fspatch | 3.7 | 3665 | scanfs, scan_dir, islink, fs_patch, main; parse original fs_config, scan actual tree, handle Windows link representation, add missing entries and write sorted records. Defaults include UID/GID 0/2000, modes 0755/0750/0644, bin/xbin and .sh heuristics. |
| imgextractor | 3.8 | 9511 | Extractor.scan_dir reads inode mode, uid/gid, security.selinux, security.capability, symlink data; exports _fs_config.txt, _file_contexts.txt, _fs_options.txt; Windows system attribute and UTF-16 link representation; mount-point-based naming and Motorola structure/size handling. |
| payload_dumper | 3.7 | 3948 | Parse CrAU header and protobuf DeltaArchiveManifest; handle REPLACE, REPLACE_BZ, REPLACE_XZ, ZERO, SOURCE_COPY, SOURCE_BSDIFF; diff requires old images. CLI --out, --old, --diff. Not evidence of support for every modern update_engine operation or verified hashes. |
| sdat2img | 3.7 | 4056 | Parse transfer list/ranges, versions 1–4, copy new blocks into output offsets, skip other commands; old/delta semantics require review. |
| img2sdat | 3.7 | 2027 | SparseImage, BlockImageDiff.Compute; flags -o, -v, -p; legacy transfer lists, not modern OTA creation. |

Do not blindly reproduce fallback UID/GID or SELinux defaults. For a modified tree preserve metadata per original path, represent new paths as explicit review items, reject unresolved symlinks/capabilities/labels and use a Linux filesystem for authoritative repacking. Unknown OTA operations must fail closed rather than silently skip.

## Java components
PacExtractor.jar: all 5 classes inspected using javap -p -c (2270 lines). PacHeader and PartitionHeader parse fields, little-endian integer helpers, unsigned conversions and CRC16 validation. This is low priority for Xiaomi.
zipsigner.jar: 4018 classes total, 14 com.topjohnwu.utils classes inspected using javap (3978 lines): JarMap, ZipAdjust, SignAPK, SignBoot, CryptoUtils and ZipSigner. Supports JAR manifest digests, CMS signing, whole-file signing and legacy boot signatures. Not a replacement for modern AVB or APK v2/v3/v4. Do not use bundled test keys for production.
apktool.jar: 1526 classes inventoried; embedded version 2.5.0; full dependency decompilation pending. Use current upstream tool rather than bundled JAR.

## Recovered tool workflows (strings and cross-references)
- Super: lpdump, configuration and pack_super.sh, lpmake arguments metadata size/slots, device super size, group, partition, sparse, virtual_ab_device. Preserve target geometry, slots and flags; check all group budgets.
- EXT4: extraction exports configuration, then fspatch and make_ext4fs; strings include -S, -C, -l, -J, -T, resize2fs. Exact argument order and branch predicates remain unverified.
- EROFS: extract.erofs, dump.erofs, mkfs.erofs; configurable compression, config metadata, fspatch reference; use upstream-supported flags after version detection.
- APK: apktool decode/build and framework install, zipalign, zipsigner. Do not automatically resign privileged apps or replace system certificates.
- Compression/legacy: Brotli, LZ4, gzip, LZMA, dat/br, tar and 7z; backup suffixes .bak and .org; temporary archive file lists.
- Other formats: RK, Amlogic, Allwinner, PAC; deferred.
- CHM: ITSF header, 23279 bytes, directory entries show 11 HTML topics (apk, commandline, firmware, index, interface, logs, sections, settings, start, troubleshooting, workflow). Compressed pages not decoded in current environment.

## Limits and next steps
Full high-level native decompilation needs Ghidra/IDA or equivalent, absent here. No runtime behavioral tests, full CHM extraction, complete third-party binary decompilation or verified upstream source matching. This is a targeted reverse-engineering pass. Next: reconstruct native call graph, test actual image roundtrips, compare current upstream tools, build safe format handlers and metadata model. No automatic flash or unsafe partition selection.
