# Compare stock and rebuilt super images

## Windows dev build

Download `RomForge.SuperCompare-win-x64.exe` or `RomForge.SuperCompare-win-arm64.exe`
from the [dev prerelease](https://github.com/SawaMEN/RomForge/releases/tag/dev).
The executable includes its .NET runtime. Supply an
external folder containing AOSP `lpdump.exe` (or `lpdumps.exe`) and `lpunpack.exe`.

```powershell
.\RomForge.SuperCompare-win-x64.exe stock\super.img rebuilt\super.img C:\partition-tools report.json 0
```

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
