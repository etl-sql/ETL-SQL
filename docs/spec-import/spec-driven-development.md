# Specification-driven development with AI assistance

*Let AI write the checks. You write the query.*

Write a structured JSON specification by hand or ask an AI agent to draft it from a source document. ETL-SQL validates the structured contract and generates schema checks, casts, tags, and data quality rules from it. Review the draft against the source, complete the extraction query, and test the workflow against representative data.

## The workflow

1. Prepare the JSON contract from the original requirements.
2. Review fields, types, keys, and rules against the original. With the editor shortcut, review these in the generated starter script. Use the manual path to review and retain the JSON itself before generation.
3. Complete the source query that populates `#staging` and verify the intended output.
4. Test accepted and rejected rows against expected results. The developer decides whether the workflow is ready.

## Path A — VS Code extension

### A.1 Have an approved VS Code chat provider

The command uses the VS Code Language Model API to send the file contents and bundled instructions to an installed chat provider. The provider controls sign-in, service routing, and data handling. Check your organization's permissions and the provider's policies before sending a specification. Use synthetic or redacted files for shared examples. Author the JSON locally when the source needs to stay private.

Use the `etlsql.ai.model` setting to choose an installed model family, or leave it blank to use the first available model. The editor command accepts CSV, TSV, JSON, XML, TXT, and Markdown. Use the manual path for PDF, Excel, or Word and choose an approved tool for the format.

### A.2 Select the specification

Right-click a supported file in Explorer and select **ETL-SQL: Generate Script from Spec**, or run the command from the Command Palette to choose a file.

### A.3 Compile the draft

The extension checks that the reply parses as a JSON object, then asks where to save the starter script. It invokes the same `gen-script` compiler as the manual route and removes the temporary JSON after the compiler closes, including after errors or cancellation.

Errors identify the failed stage. Editor notifications and extension logs omit file contents, provider replies, and compiler output. The generated script may contain data-derived metadata and source evidence by design. Review those details before committing or sharing it.

### A.4 Review the starter script

Compare its assumptions, inferred fields, and generated rules against the original specification. Then complete the extraction query in [Step 3](#step-3-complete-the-extraction-query).

## Path B — Manual CLI

### Step 0 · Trim large PDFs (optional)

Run `etl-sql extract-spec --input vendor.pdf --output trimmed.pdf` to keep likely data-dictionary pages. The output is a trimmed PDF. Page selection uses text heuristics and is best-effort, especially for scanned or unusual layouts. Inspect what was retained and check for sensitive content before sharing the PDF.

### Step 1 · Prepare and review JSON

1. Author the JSON using the [contract schema](spec_pipeline.schema.json), or give an approved AI assistant the [drafting instructions](data-spec-parser-instructions.md) and the source material it is permitted to receive.
2. Compare every field and rule with the source. Correct interpretations, document uncertainty, and confirm keys, formats, bounds, and failure behavior.
3. Save the reviewed contract as `my_spec.json` in a location appropriate to its sensitivity.

### Step 2 · Compile the reviewed contract

Run `etl-sql gen-script --schema my_spec.json --output load_feed.etlsql`.

`gen-script` checks structure and values with its typed validator and parses the generated templates before writing script files. Validation includes cross-field and platform constraints such as duplicate names, reserved module names, scale versus precision, and .NET regular expression syntax. A rejected contract exits with code 1 before creating or overwriting script files.

The output includes the extraction scaffold, schema gates, casts, metadata and source-evidence comments, and the specified validation and reject routing. Supply and review the source logic before running it.

#### Contract compatibility

Use the [JSON Schema](spec_pipeline.schema.json) from the same ETL-SQL release as the compiler. Keep reviewed contracts and record the CLI or extension version used to generate the output. Use canonical property names, enum spelling, and integer notation for interchange. The CLI also accepts case-insensitive property names and enum values, comments, and trailing commas. Omit absent optional values and set `nullable` explicitly for every column. Use root-level `destination` and `schema` for one dataset or a non-empty `datasets` array. See [Breaking Changes](../../BREAKING_CHANGES.md) for migration notes. Review the generated diff and rerun verification before adopting output from a new version.

#### How contract fields become script

- **`source.duplicate_policy`.** Without a policy, or with `reject`, key columns (`is_key`) get `EXPECT NOT NULL AND UNIQUE`, and duplicate rows fail under `reject_policy`. `allow` keeps every row. `first_wins` and `last_wins` keep one row per key with [`TRANSFORM … USING DEDUPLICATE`](../reference/transform/deduplicate.md) (`KEEP = 'FIRST'` or `'LAST'`, in arrival order). The key is `source.primary_keys`, or else the `is_key` columns. Add `ORDER_BY` if first or last should follow a column such as a timestamp. A dedup policy with no key column produces a warning comment and no deduplication.
- **`destination.path`.** Only `naming_pattern` decides what the path names; a file extension, or its absence, never does. With a `naming_pattern`, the path is the directory the named file is written to, even when the directory's name contains a dot (`out/data.v2`). Without one, the path is the output file itself, with or without an extension (`out/claims_staged.csv`, `out/claims`). A path that ends in `/` or `\` names a directory, so without a `naming_pattern` the spec is rejected rather than given an invented file name. The file-type allow-list still applies when the generated script runs, so writing a file whose extension is not on it needs `SET ALLOW_FILE_TYPE_ACCESS`.
- **`has_header`** becomes `HEADER = ON` or `HEADER = OFF` on the generated `FLATFILE` connections.
- **`format` and `delimiter`.** `CSV`, `TSV` and `PIPE` become `FORMAT = 'DELIMITED'` with a named `DELIMITER` (`COMMA`, `TAB` or `PIPE`). An explicit `delimiter` wins over the one the format implies.
- **Columns.** The output step selects the schema columns by name. The commented extract template reads each column by its `source_name`, or by `column_name` when no `source_name` is set.

## Step 3: Complete the Extraction Query

Open the compiled script (e.g. `./Scripts/load_feed.etlsql`). The script contains a placeholder area:

```sql
-- =========================================================================
-- EXTRACT PHASE (USER CONTRACT)
-- =========================================================================
-- [USER TODO]: Define your source connection and query into #staging below.
-- All columns in #staging must match the schema names defined in EXPECT SCHEMA.
```

Write your source connection and extraction logic inside the block. For example:

```sql
CREATE CONNECTION src_db AS POSTGRES(HOST='dw-host', DATABASE='sales', USER='...', PASSWORD='...');

SELECT 
    c.id       AS customer_id,
    c.name     AS customer_name,
    c.email    AS email,
    c.active   AS active_flag
INTO #staging
FROM src_db.public.customers c;
```

If the JSON includes `confidence` or `source_evidence`, the generated placeholder includes AI extraction review notes. Treat low-confidence fields and evidence comments as a review checklist before running the pipeline. If the JSON includes `source` metadata, the generated placeholder also includes the inferred source connection and comments for the vendor layout. Confirm header rows, skipped rows, null tokens, fixed-width positions, date formats, allowed values, and duplicate rules before running the pipeline.

For a complete worked example, see [Specification-Driven Vendor Feed Build](../cookbooks/etl/spec-driven-vendor-feed.md) and the runnable sample [realworld_12_spec_driven_customer_feed.etlsql](../../samples/07_Real_World/realworld_12_spec_driven_customer_feed.etlsql).

---

## Validation Gates

At runtime, the script executes safety assertions before uploading data:

1.  **Type & Alignment Gate:** The `EXPECT SCHEMA` check ensures the extraction query output `#staging` is structured exactly as the target spec expects, preventing unexpected upstream shifts from crashing database inserts.
2.  **Declarative Data Quality Gate:** Column-level `EXPECT` rules enforce value constraints (e.g. `NOT NULL`, `UNIQUE`, `MATCHES <regex>`, `IN (<allowed>)`, `> 0`), while the clause's `ON FAILURE` names the column action (`THROW`, `WARN`, `QUARANTINE`).
3.  **Statement-Level Reject Routing:** With `source.reject_policy = "quarantine"`, the projection uses `ON FAILURE QUARANTINE TO #rejected_data;` so clean records flow to `#cleaned_data` while non-compliant records route to `#rejected_data`. With `fail_batch`, `ON FAILURE THROW;` halts execution immediately. With `warn`, `ON FAILURE WARN;` records warnings without interrupting the pipeline.
4.  **Governance Tagging:** The derived columns automatically inherit classification properties like `@pii`, `@key`, or `@confidential` and push them downstream to trace data lineage.


