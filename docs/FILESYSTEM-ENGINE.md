# Filesystem engine, first iteration
C# read-only raw EROFS and EXT2/3/4 superblock inspection, geometry/feature masks, UUID bytes and volume label; EROFS compact/extended inode metadata, single-device legacy flat directory traversal by NID and plain/inline regular file streaming. No filesystem checksums are verified yet. No compressed or chunk-mapped file data, 48-bit/metabox traversal, xattr decoding, SELinux/capability extraction, EXT directory traversal, writes or image rebuilding. EROFS directory names must be valid UTF-8, no implicit Windows path mapping. Raw images only; expand Sparse first. Reader assumes stable input and is not thread-safe. Limits apply to directory size and number of entries and file output. Caller must discard failed streamed output. Synthetic fixtures only until CI and real-image comparison. Use trusted images; not a general-purpose fsck.
CLI:
RomForge.SuperCompare fs-inspect system.img
RomForge.SuperCompare erofs-list system.img
RomForge.SuperCompare erofs-list system.img 123
Format references: https://docs.kernel.org/filesystems/ext4/super.html and https://codebrowser.dev/linux/linux/fs/erofs/erofs_fs.h.html
