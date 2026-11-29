# ROM archive import (first iteration)
Managed .NET ZIP, TAR and gzip reader, plus standalone payload.bin and IMG. Selects regular .img files and payload.bin, flattens safe ASCII basenames, rejects duplicate names (including case collisions), traversal, reserved Windows names, symlink/device candidates and empty images. Non-image entries/scripts are never executed or extracted. SHA-256, source entry name, size and signature hint recorded in import.json. Staging directory published only on successful completion, no overwrite. Limits: caller-specified total output bytes, TAR decompressed scan budget (output limit plus up to 64 MiB), 100000 archive entries, 4096 image files. ZIP entry table allocation and codec internals are not fully memory bounded; use trusted archives. No nested archive traversal, split super merging, verified OEM signature, incremental OTA, or resume cache yet.
Commands on existing dev CLI:
RomForge.SuperCompare import ROM.zip OUTPUT_DIR MAX_BYTES
RomForge.SuperCompare payload-extract OUTPUT_DIR/payload.bin system system.img MAX_BYTES
RomForge.SuperCompare inspect super.img
RomForge.SuperCompare extract super.img OUTPUT_DIR system_a
MAX_BYTES is an explicit byte limit; output directories must be new and parent directories must exist. Import copies payload without unpacking its partitions: selected payload extraction is a separate command. A valid signature hint is not full file validation. No automatic flash.
