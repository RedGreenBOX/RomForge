# Xiaomi firmware discovery

In the Compatibility category, use "Поиск Xiaomi FW" to search XM Firmware Updater by base device codename, explicit region (MI/Global, EU/EEA, CN/China, IN/India, RU, ID, TR, TW, JP, KR), Android major and optional exact OS version. Results contain stable release detail-page URLs and a suggested matching candidate, not an approved flash package.

The provider reads the current device page and attempts the historical archive, accepts only stable links from the canonical HTTPS origin, limits response sizes and time, and reports missing archive coverage. Android major is inferred from the Xiaomi version suffix (P=9 through Z=19), not independently verified. Region changes, cross-Android fallback and ambiguous product-code ranking are prohibited. The candidate must still be checked against trusted ROM requirements, hardware SKU, anti-rollback and signatures.

Additional Compatibility operations infer the exact stock release from stock build.prop and attempt exact-version downloads to a reusable local cache. Only HTTPS redirects to xmfirmwareupdater.com and xmfwdl.com are accepted; HTML landing pages and unknown redirect hosts fail closed. Actual ZIP delivery has not been verified. Transfers are bounded, cancellable and staged; provider MD5 and optional independently trusted SHA-256 are checked, firmware-update ZIP entries are required, and cached files are rehashed. No partial-download resume, extraction or flash approval. MD5 does not prove authenticity.

Tests: dotnet run --project tests/RomForge.Smoke -c Release -- xiaomi-firmware

Live network and GUI behavior still require validation.

The project wizard offers opt-in automatic exact firmware preparation, persisted in project JSON. It uses the stock source property evidence already collected by PortPlanner (external build.prop or supported system.img), checks it against the device profile and rechecks against fresh stock evidence before staging. The output transaction includes an isolated firmware/ directory with flat regular firmware-update entries, CRC32 and SHA-256 checks and a port-manifest.json firmware inventory. The optional independently trusted archive SHA-256 is persisted in the project; no automatic flashing, protected-partition selection or rollback approval. The firmware counts against the same project size budget. Resume and live network validation remain pending.
