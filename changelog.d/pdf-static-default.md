### Fixed

- **The ReportPlayer's PDF export no longer returns a blank page.** Its `/api/export/pdf` endpoints
  tried a headless browser on the player's own page first whenever Chrome, Edge or Chromium was
  installed. The browser printed the page before the report runtime drew it, so the PDF held only
  the page footer, and the player returned it without a warning. The player now renders PDFs with
  the static exporter, which draws the same native SVG charts from the manifest. The
  `ReportPlayer:PdfExport:BrowserPath` setting is no longer read.

### Deprecated

- `EXPORT REPORT ... WITH (PDF_MODE = AUTO | HOSTED | BROWSER)`, `HOST` and `BROWSER_PATH`. They
  still run and now log a deprecation warning; they will be removed, with the headless-browser
  exporter, in a future release. Use the default `PDF_MODE = STATIC`, which needs no browser.
