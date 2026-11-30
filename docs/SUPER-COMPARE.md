# Super image comparison and extraction

Use RomForge's **Импорт и образы** category. Select **Сравнение двух Super** to choose the stock and rebuilt RAW or Sparse images, slot and byte limit. The result shows metadata equality and partition SHA-256 differences; save the full report from the result panel. Select **Извлечение разделов Super** to enter the selected partition names, output directory, slot and limit. The destination must not exist. **Анализ Super (RAW / Sparse)** reads metadata without changing input images.

Sparse files are expanded in a temporary directory within the configured limit and available disk space. Input partition extents are validated by Core. Extraction stages output before publication; canceling or invalid input does not publish an incomplete directory. Equality is not evidence of bootability or a trusted firmware chain.

The former SuperCompare console project is no longer built or shipped. See [Windows GUI](WINDOWS-GUI.md) and [roadmap](../ROADMAP.md).
