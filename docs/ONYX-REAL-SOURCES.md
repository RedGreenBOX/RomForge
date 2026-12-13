# Onyx real-image test candidates (2026-12-13)

Candidate source selection for offline testing only, not a compatible or flashable release.
No full package was downloaded or tested in this review. A published MD5 can help detect
transport corruption but does not establish trusted provenance or replace independent SHA-256 pins.

| Role | Candidate | Evidence |
| --- | --- | --- |
| Base | POCO F7 (onyx), unofficial AOSPA Calcite Android 17, 2026-10-25, by Alexjesus1308 | [Announcement](https://t.me/s/PocoF7_Global_Updates?before=499). The announcement points to a file host; archive availability and digest are not confirmed. |
| Donor | OnePlus Nord 6 (CPH2793, IN), 17.0.0.100(EX01), full Android 17 package | [Official update announcement](https://community.oneplus.com/thread/2261312757267693576?hl=en-IN), [package listing](https://fwatlas.com/oneplus/oneplus-nord-6/cph2793-17-0-0-100-ex01-cph2793-11-a-13-1130-202611111815-in): 7.73 GB, published MD5 c3b6cddb76c3fff5cf695c58d39fa752. |
| Stock (preferred) | POCO F7 Global Fastboot ROM, OS4.0.2.0.XOLMIXM, Android 17, 11.1 GB; `onyx_global_images_OS4.0.2.0.XOLMIXM_20261120.0000.00_17.0_global_09deaf87cc.tgz` | [FWAtlas package listing](https://fwatlas.com/xiaomi/redmi-turbo-4-pro/os4-0-2-0-xolmixm-fastboot). The listing says downloads go to manufacturer servers or a public mirror; a stable direct URL and independent SHA-256 are not confirmed. |
| Stock (alternative) | POCO F7 Global Recovery ROM, OS4.0.2.0.XOLMIXM, Android 17, 7.7 GB; `onyx_global-ota_full-OS4.0.2.0.XOLMIXM-user-17.0-64ff04aebd.zip` | [Official CDN-indexed download](https://hyperosupdate.com/firmware/onyx_global-Stable-OS4.0.2.0.XOLMIXM); published MD5 `64ff04aebdb31afdce7fbbd6a87d93dd`. Recovery package may require payload extraction before partition-level analysis. |
| Firmware-only (not a stock ROM) | POCO F7 Global firmware package, OS4.0.2.0.XOLMIXM, 174 MB; MD5 `9cc32882323e1216db86c2bb04355c51` | [Firmware package page](https://xmfirmwareupdater.com/firmware/onyx/stable/OS4.0.2.0.XOLMIXM/). This is not a full system image and cannot replace the stock ROM input for a complete port. |
| Target layout | Full RAW Super associated with the selected target/base layout | Not acquired; do not infer layout equivalence from another device or ROM. |

Nord 6 and POCO F7 share Snapdragon 8s Gen 4 ([OnePlus](https://www.oneplus.com/global/nord-6),
[Xiaomi](https://www.mi.com/global/product/poco-f7/specs/)). Nord 5 has Snapdragon 8s Gen 3,
so it is not the preferred donor for this comparison. Shared SoC does not establish HAL,
partition, kernel or runtime compatibility. The official OnePlus announcement calls the update
ColorOS 17; the package catalog calls it OxygenOS 17. Confirm exact identity from extracted images.

Global stock is a test candidate only; the physical device region has not been confirmed.
The base announcement references HyperOS 3 firmware; do not assume HyperOS 4 firmware compatibility.
Do not install or change device firmware based on this list.

## Verification state

- Previous whole-project harness CI: passed on synthetic inputs (06ffb98).
- The firmware-only live workflow defaults to the exact Global Android 17 release listed above.
  The catalog lists 174 MB and MD5 9cc32882323e1216db86c2bb04355c51.
  This workflow tests delivery/cache/extraction of a firmware-only archive, not a full ROM.
- Complete base/donor/stock images, independent SHA-256 pins and target RAW Super: missing.
- Local network DNS unavailable during this review; local disk had about 30 GB free.
- Real-image end-to-end testing and device boot/runtime testing: not performed.

Follow [local verification instructions](REAL-IMAGE-TESTS.md) after acquiring and verifying the
actual inputs. Preserve FlashEnabled=false and do not publish source archives in this repository.

## Live delivery validation follow-up
Run [49089109917](https://github.com/RedGreenBOX/RomForge/actions/runs/49089109917) failed before the archive transfer at ParseDelivery (ambiguous/missing link or MD5). The published page exposes a labelled MD5 and a Download firmware control. The parser now ignores script/style/comment content, prefers labelled firmware links, and accepts only one labelled MD5; ambiguities remain errors. The test models the visible fields, not captured raw HTML. Exact underlying HTML ambiguity has not been independently established. The live test is triggered on downloader changes; no full ROM or device compatibility is claimed.

Run [49091903648](https://github.com/RedGreenBOX/RomForge/actions/runs/49091903648) progressed past delivery parsing and stopped at a redirect to dl.xmfirmwareupdater.com. Dev build and performance checks passed. This exact HTTPS hostname is now included in the existing explicit redirect allowlist. No wildcard, non-default port, plaintext transport, arbitrary third-party redirect or checksum exception was added. Mock tests cover fresh/resumed delivery to that host and refusal of unrelated, lookalike and insecure redirect targets. The next live run must still verify transfer, archive hashes, extraction and cache reuse; actual firmware contents and provenance remain unverified.

Run [49103361745](https://github.com/RedGreenBOX/RomForge/actions/runs/49103361745) reached the allowed delivery host but received HTML instead of a ZIP. The downloader rejects this response and now preserves a pre-existing partial download, reports the exact public release page, and instructs the user to acquire the archive through the browser and select the existing Local ZIP FW field. Local import still checks the exact release catalog MD5, optional independent SHA-256 and archive structure. No attempt is made to bypass access checks or execute a landing page. Mock tests exercise fresh and resumed landing responses and subsequent local import. The actual archive has not yet been downloaded or verified.
## Live delivery fallback and current CI semantics
Run [49131978034](https://github.com/RedGreenBOX/RomForge/actions/runs/49131978034) confirms the server still returns HTML after resolving the exact release page and allowlisted redirect. The downloader rejects it; this is not an archive download. The live workflow now reports a distinct `MANUAL_ARCHIVE_REQUIRED` result and exits successfully only for this known landing-page condition. Other network, parser, checksum, extraction and cache errors remain failures. A green live job therefore means release metadata was resolved and the safe fallback was identified; it does **not** mean the ZIP was downloaded. Synthetic tests cover import, MD5/SHA-256 verification and archive staging. Network fixtures now use the exact Android 17 target version OS4.0.2.0.XOLMIXM.


A follow-up CI change initially exposed a missing shared exception type at compile time. The type and its transfer-path handling are now implemented in Core, and the GUI displays the exact local-import recovery instructions. A landing-page response is deliberately not treated as a successful download; pre-existing partial data is preserved. The next CI run must confirm compilation and the live fallback classification.


## Important correction: firmware-only is not the stock ROM
The 174 MB package is only a firmware bundle and is not sufficient as the complete stock input for a POCO F7 port. The preferred source is the 11.1 GB Fastboot archive listed above. The Recovery ZIP is a second option, but must be extracted through the payload path. Keep the 174 MB package as a separate optional component test only. Do not mark the stock-source stage complete until the full archive is acquired, its published digest is checked, and an independent SHA-256 is recorded.
