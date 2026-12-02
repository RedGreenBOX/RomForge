# Xiaomi firmware discovery

In the Compatibility category, use "Поиск Xiaomi FW" to search XM Firmware Updater by base device codename, explicit region (MI/Global, EU/EEA, CN/China, IN/India, RU, ID, TR, TW, JP, KR), Android major and optional exact OS version. Results contain stable release detail-page URLs and a suggested matching candidate, not an approved flash package.

The provider reads the current device page and attempts the historical archive, accepts only stable links from the canonical HTTPS origin, limits response sizes and time, and reports missing archive coverage. Android major is inferred from the Xiaomi version suffix (P=9 through Z=19), not independently verified. Region changes, cross-Android fallback and ambiguous product-code ranking are prohibited. The candidate must still be checked against trusted ROM requirements, hardware SKU, anti-rollback and signatures.

The current stage deliberately does not automate the download landing service, extract or flash packages. The site uses an intermediate download redirect, whose final ZIP delivery was not verified. Do not treat the matching result or a provider checksum as a trust decision.

Tests: dotnet run --project tests/RomForge.Smoke -c Release -- xiaomi-firmware

Live network and GUI behavior still require validation.
