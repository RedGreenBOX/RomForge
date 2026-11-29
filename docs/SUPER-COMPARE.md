# Compare stock and rebuilt super images

## Windows dev build

Download `RomForge.SuperCompare-win-x64.exe` or `RomForge.SuperCompare-win-arm64.exe`
from the [dev prerelease](https://github.com/SawaMEN/RomForge/releases/tag/dev).
The executable includes its .NET runtime. Supply an
external folder containing AOSP `lpdump.exe` (or `lpdumps.exe`) and `lpunpack.exe`.

```powershell
.\RomForge.SuperCompare-win-x64.exe stock\super.img rebuilt\super.img C:\partition-tools report.json 0
```

## Inspect one image

```powershell
.\RomForge.SuperCompare-win-x64.exe inspect stock\super.img 0
```

`inspect` writes JSON to standard output and reads metadata directly from RAW or
Sparse images. The slot defaults to `0`. The report lists logical partitions,
their extents, block devices and group capacity. A group without a configured
limit reports `freeBytes: null`. The report indicates when the backup geometry
or backup metadata copy was used. Sparse images are expanded in the temporary
directory, so that volume must have room for the expanded image.

## Extract selected partitions

```powershell
.\RomForge.SuperCompare-win-x64.exe extract stock\super.img extracted --slot 0 system_a product_a
```

Use the exact names returned by `inspect`. The slot defaults to `0`. The parent
directory must exist and the requested output directory must be new. The command
writes one RAW `.img` per selected partition and publishes the output directory
after all selected images have been copied. RAW and Android Sparse inputs are
supported. Sparse input is expanded in the temporary directory. A partition
whose extents refer to another physical super device requires the matching
source image and is rejected by the single-image command.

## Build from source

Use the comparator for the initial onyx stock round trip. Pass the original
`super.img`, the rebuilt image and the directory with trusted AOSP
`lpdump` (or `lpdumps`) and `lpunpack` executables. The command requires
.NET 11 SDK. Use the native tools matching the host OS, or run all tools under
WSL.

```sh
dotnet run --project tools/RomForge.SuperCompare -- \
  stock/super.img rebuilt/super.img /path/to/partition-tools report.json 0
```

The last argument selects the metadata slot and defaults to `0`. To inspect another
valid slot, rerun with a distinct report path. Use a temporary filesystem with
room for one expanded sparse container and its extracted partition images.
On Linux set `TMPDIR` before running if the default temporary filesystem is too small.

The JSON report contains both `lpdump` outputs and the byte size and SHA-256
of each extracted partition. It lists any missing, added or changed partitions.
A change to the physical extents also counts as a metadata difference, even when
the partition contents match. Equal partition hashes imply identical partition
bytes, including filesystem metadata. For changed partitions the report gives
partition-level differences. It does not identify individual changed files.

Exit status `0` means the dumps and extracted partition bytes match for the
selected slot, `1` means there are differences, `2` means the comparison failed,
and `130` means it was cancelled. This check operates on local images and produces
a report. Device boot, AVB chain and OTA installation require separate validation.

