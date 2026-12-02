# Xiaomi firmware discovery

In the Compatibility category, use "Поиск Xiaomi FW" to search XM Firmware Updater by base device codename, explicit region (MI/Global, EU/EEA, CN/China, IN/India, RU, ID, TR, TW, JP, KR), Android major and optional exact OS version. Results contain stable release detail-page URLs and a suggested matching candidate, not an approved flash package.

The provider reads the current device page and attempts the historical archive, accepts only stable links from the canonical HTTPS origin, limits response sizes and time, and reports missing archive coverage. Android major is inferred from the Xiaomi version suffix (P=9 through Z=19), not independently verified. Region changes, cross-Android fallback and ambiguous product-code ranking are prohibited. The candidate must still be checked against trusted ROM requirements, hardware SKU, anti-rollback and signatures.

Additional Compatibility operations infer the exact stock release from stock build.prop and attempt exact-version downloads to a reusable local cache. Only HTTPS redirects to xmfirmwareupdater.com and xmfwdl.com are accepted; HTML landing pages and unknown redirect hosts fail closed. Actual ZIP delivery has not been verified. Transfers are bounded, cancellable and staged; provider MD5 and optional independently trusted SHA-256 are checked, firmware-update ZIP entries are required, and cached files are rehashed. No partial-download resume, extraction or flash approval. MD5 does not prove authenticity.

Tests: dotnet run --project tests/RomForge.Smoke -c Release -- xiaomi-firmware

Live network and GUI behavior still require validation.
