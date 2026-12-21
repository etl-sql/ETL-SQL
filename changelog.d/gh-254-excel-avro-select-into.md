### Fixed

- **`SELECT … INTO` an `EXCEL` or `AVRO` file replaces it.** It used to fail with "TRUNCATE is not supported", and so did `GENERATE`, `GENERATE CALENDAR`, `COMPARE DATASETS … INTO`, `TRANSFORM` and `EXEC … INTO` to these destinations. The new file is published only after the last row, so a source that fails part way, or a cancelled run, leaves the previous file unchanged. An `EXCEL` destination replaces only its own worksheet unless `OVERWRITE_WORKBOOK = ON`. (#254)
