# Compare stock and rebuilt super images

## Windows dev build

Download `RomForge.SuperCompare-win-x64.exe` or `RomForge.SuperCompare-win-arm64.exe`
from the [dev prerelease](https://github.com/SawaMEN/RomForge/releases/tag/dev).
The executable includes its .NET runtime. Comparing images requires no external tools.

```powershell
.\RomForge.SuperCompare-win-x64.exe compare stock\super.img rebuilt\super.img report.json 0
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

Build and run the same command with the .NET 11 SDK.

```sh
dotnet run --project tools/RomForge.SuperCompare -- compare \
  stock/super.img rebuilt/super.img report.json 0
```

The slot defaults to `0`. The previous positional syntax with `TOOL_DIR` is still
accepted. That argument is ignored. Sparse inputs are expanded in the temporary
directory one at a time. RAW inputs are read directly. Set `TMPDIR` on Linux if
the default temporary filesystem is too small.

The version 2 JSON report contains structured metadata for each image and the
size and SHA-256 of each partition. Partition bytes are hashed while being read,
with no intermediate partition files. The report lists added, removed or changed
partitions. Changes to physical extent layout count as metadata differences.
Fallback to an identical backup metadata copy is recorded without changing the
match result. Partition data must reside in the supplied super image.

Exit status `0` means the metadata and partition bytes match for the selected
slot, `1` means there are differences, `2` means the comparison failed, and
`130` means it was cancelled.
