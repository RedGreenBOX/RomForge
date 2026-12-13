# Local real-image verification

Use the test harness, not a production GUI operation. It is intentionally local:
no firmware downloads, network access, image uploads, mount or flashing.
Use only firmware you are authorized to inspect. Supply independently known
SHA-256 values, not hashes copied from the tested output.

Example recipe (replace the path and both placeholder hashes):

```json
{
  "schemaVersion": 1,
  "source": "C:/firmware/payload.bin",
  "sha256": "REPLACE_WITH_64_HEX_CHARACTERS",
  "kind": "payload",
  "maxInputBytes": 34359738368,
  "maxLogicalBytes": 34359738368,
  "maxHashBytes": 8589934592,
  "slot": 0,
  "partition": "system",
  "partitionSha256": "REPLACE_WITH_INDEPENDENT_64_HEX_CHARACTERS"
}
```

From repository root, run:

```sh
dotnet run --project tests/RomForge.Smoke -c Release -- --real-image recipe.json report.json
```

The report must not exist; its parent directory must exist. Ctrl+C cancels.
Kinds: ext4, erofs (RAW or Sparse filesystem), sparse (full logical SHA-256),
super (RAW or Sparse), payload (full OTA extraction subset), avb (metadata
inspection only). Omit partition and partitionSha256 together for inventory.
A selected Super/Payload partition must fit maxHashBytes; payload extraction
uses a temporary file and requires enough free space. Filesystem inventory may
return partial-evidence if content exceeds the hash budget or is unsupported.
The input digest is checked before and after the operation. Reports omit local
paths and filenames, but contain digests and sizes. Keep reports private if
these identify confidential firmware. A matching input pin is not OEM signature
authentication, a complete compatibility test, or a flash authorization.

Performance reports: GitHub Actions Performance benchmarks runs on Windows
and Linux after relevant code changes and on demand. Reports contain medians
of five iterations after warmup, verified output, allocated bytes and the
process-wide peak working set. Filesystem reads are warm-cache workloads, not
cold-storage throughput. Hosted-runner results are informational, not reliable
regression thresholds. Real-device tests are separate and have not been run.

## Local whole-project test (not a production CLI)
Use actual authorized extracted base/donor/stock images and the target full RAW Super. Save a GUI project JSON with a new output directory, exact paths, explicit profile/adapter and `autoFirmware:false`. Create a separate local test recipe:

```json
{
  "schemaVersion": 1,
  "projectFile": "C:/firmware/onyx-project.json",
  "sourceSuper": "C:/firmware/base-super.img",
  "sourceSuperSha256": "REPLACE_WITH_INDEPENDENT_64_HEX_CHARACTERS",
  "profileSha256": "REPLACE_WITH_PROFILE_SHA256_OR_EMPTY_IF_AUTO",
  "adapterSha256": "REPLACE_WITH_ADAPTER_SHA256_OR_EMPTY_IF_NONE",
  "inputs": [
    {"role":"base","partition":"boot","sha256":"REPLACE_WITH_INDEPENDENT_64_HEX_CHARACTERS"},
    {"role":"base","partition":"vendor","sha256":"REPLACE_WITH_INDEPENDENT_64_HEX_CHARACTERS"},
    {"role":"donor","partition":"system","sha256":"REPLACE_WITH_INDEPENDENT_64_HEX_CHARACTERS"}
  ],
  "selected": ["boot","vendor","system"],
  "reserveBytes": 0,
  "buildReview": false
}
```

The input list above is illustrative and MUST include **every** image inventoried by the project analysis, including stock and identity images. Use independent source pins, not hashes copied from rebuilt output. The report path must be absolute, new, and outside input and output directories. Run from the repository root:

```sh
dotnet run --project tests/RomForge.Smoke -c Release -- --real-project /absolute/test.json /absolute/report.json
```

The default six stages stop after static compatibility. Set buildReview to true only for an explicitly intended offline experimental build and ZIP test (eight stages); ensure sufficient disk space for input copies, workspaces, built Super, and ZIP. No download, flashing, security policy edits, or automatic adaptation. Ctrl+C cancels. The report records completed stages, the failing/canceled stage, duration and error; existing successful stage outputs are retained for diagnosis. Reports are local and may contain paths. A completed offline review does not certify runtime compatibility. The smoke fixture is synthetic; actual Onyx images have not been supplied or tested.
