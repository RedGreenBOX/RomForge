# Native format engine — first iteration
Sources: AOSP libsparse/sparse_format.h, update_engine/update_metadata.proto and liblp/metadata_format.h.
- SparseConverter: streams RAW/FILL/DONT_CARE/CRC chunks to an empty RAW output; size limit, checksum, cancellation, no overwrite; file output uses temporary staging. DONT_CARE becomes zero. One image per invocation, no split-sparse merge or RAW-to-sparse yet.
- PayloadReader: v2 header and selected protobuf manifest fields, partition names, minor version, block size, partial flag, data offset. Inventory only, no signature/operation verification or actual payload extraction yet.
- SuperGeometryReader: SHA-256 checks of primary and backup geometry in full raw Super, mismatch rejection. No logical partition tables, super_empty or sparse input support yet.
- FsConfig: canonical nonempty relative paths, decimal UID/GID, octal mode, optional hexadecimal capabilities; compares path inventory without inventing permissions. Does not recover xattrs, symlinks, SELinux labels, root entries or escape syntax yet.
All readers are read-only with respect to inputs. Synthetic fixtures do not establish real ROM compatibility.
References:
https://android.googlesource.com/platform/system/core/+/HEAD/libsparse/sparse_format.h
https://android.googlesource.com/platform/system/update_engine/+/HEAD/update_metadata.proto
https://android.googlesource.com/platform/system/core/+/HEAD/fs_mgr/liblp/include/liblp/metadata_format.h
