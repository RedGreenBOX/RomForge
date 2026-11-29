# MIK 4.3b static audit (2026-11-29)
Source: user-provided MIK4.3b.zip, SHA-256 aaffee6283bc4e7a00db93d647eea7d50b5f4fb7c7de91c033a1a056ced58762.
82 files, 69,163,775 bytes compressed archive, 113,371,372 bytes expanded. CRC check passed. 41 EXE, 22 DLL, 9 LNG, 3 JAR, and 7 other files. Both MIK.exe and MIK64.exe have x86-64 PE headers. No source code or top-level redistribution license supplied. Executables were not run; CHM content and internal algorithms were not recovered. No malware or runtime compatibility assurance.

| Evidence | Capability to implement | Priority |
|---|---|---|
| payload_dumper.exe | Full OTA, reject unsupported delta payload | P0 |
| makesuper/lpunpack, lpdump, lpmake, lpadd, lpflash | LP metadata, unpack and offline repack | P0; no direct flash |
| erofs/extract.erofs, dump.erofs, mkfs.erofs | EROFS inspection and roundtrip | P0 |
| ImgExtractor, imgextractor_, make_ext4fs, resize2fs | EXT4 extraction and resize/rebuild | P0 |
| simg2img, img2simg | Sparse/RAW conversion | P0 |
| fspatch; _fs_config.txt, _file_contexts.txt strings | Metadata-preserving workspace; verify fspatch semantics separately | P0 |
| AndImgTool, imgpack, dtbSplit, dtbTool, dtc | Boot image / DTB inspection and repack | P1 |
| gzip, lz4, lzma, brotli, tar, 7z | Compression and archives | P0 |
| sdat2img, img2sdat, .new.dat.br and transfer.list strings | Legacy OTA | P1 |
| apktool.jar, zipalign, zipsigner.jar | APK resources/framework, align/sign | P1 |
| imgRePacker, imgRePackerRK106/107, AmlImagePack, PacExtractor.jar, sunpack | Other vendor containers | P2 |
| language/1033.lng | Drag/drop, batch actions, queue, progress/log, backups, checksums, size constraints, compression settings, error highlighting, recent files | P0/P1 |

Apktool embedded properties report 2.5.0. PacExtractor manifest identifies com.sprd.pacextractor.PacExtractor; zipsigner identifies com.topjohnwu.utils.ZipSigner. Test signing material is present; do not reuse it or ship it. Cygwin DLLs and legacy MSVC runtime are bundled. Prefer maintained upstream packages with version and digest locks. Archive names and embedded strings are evidence of intended operations, not proof that all operations work on Android 17.
