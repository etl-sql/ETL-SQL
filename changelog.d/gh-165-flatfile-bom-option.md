### Added

- **FLATFILE `BOM` option (#165).** `BOM = 'OFF'` writes a `UTF8`, `UTF16` or `UTF32` file without
  a byte order mark. Readers that do not expect one, such as Python's `csv` module opened with
  `encoding='utf-8'`, no longer see the first header as `﻿id`. The default stays `ON`, so existing
  output is unchanged. Appending never adds a second mark, compressed and transactional writes
  follow the option, and reading still recognizes and skips a byte order mark.
