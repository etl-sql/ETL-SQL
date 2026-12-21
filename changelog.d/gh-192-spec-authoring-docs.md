### Documentation

- **The spec drafting instructions now match the contract schema (#192).** This covers both the docs page and the copy bundled with the VS Code extension.
  - Required fields are marked: `destination.path`, `connector_type` and `format`; column `type_family` and `nullable`; dataset `name`. Each evidence object needs at least one of `text`, `section` or `original_field_name`.
  - `SQLITE` is listed as a connector, and destination `has_header` and `sheet_name` are listed.
  - The `expect_rules` example now quotes the `MATCHES` pattern and uses single quotes in `IN (...)`.
  - The Spec-Driven Development page links the drafting instructions in `docs/`. The old link pointed into `src/`.
