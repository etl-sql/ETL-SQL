# One type catalog for the engine, the spill and the connectors

**Status:** the Product Owner approved the direction on 23 December 2026. The engine owns the catalog, the spill carries
every type without loss, connectors answer from their own systems, and `CAST` is the author's choice. Issue #206.
Parts 1 and 1a are being built for v0.24.0 with #344, including the three changes to comparison and `CAST` in part 1a.

## Why

An ETL-SQL type has no single definition. Conversion, comparison, the spill, each file format and each connector decide for
themselves what a `FLOAT` is. A rough search finds about 40 source files that do so for `FLOAT`, `REAL` or `DOUBLE`.

What this causes today:

| Problem | Where |
| :--- | :--- |
| A spilled `FLOAT` 1e-40 becomes 0, and `BIT` 1 becomes a number | #344 |
| A spilled `GROUP BY` on a large `BIGINT` fails, because the spill records every whole number only as "Integer" | #344 |
| The spill stores times to the microsecond. The engine keeps 100 nanoseconds | #344 |
| `CAST(1 AS BIT) = 1` is false, but the documentation says that they are interchangeable | Comparison |
| `GROUP BY` on a `FLOAT` turns 1e-40 into 0, also without a spill | Comparison |
| `DATETIME2` is documented, but `CAST` has no rule for it and returns the value unchanged | Conversion |
| A date is written to Neo4j as text, although Neo4j has dates | A connector |
| The type mapping page says that whole numbers become decimals. That changed in #233 | Documentation |

Fixing each one where it appears adds another exception. The next connector or operator can get it wrong again.

## Goals

- Every type is defined once, in the engine.
- A value never changes silently: not in memory, not in the spill, not in a connector.
- A script author can look up what will happen, and can choose something else with `CAST`.
- The matrix that they look at comes from the code, so it can't be wrong.

**Not goals:** new data types, more digits than `DECIMAL` has today, or changing what a connector's system can store.

**It has failed if** a query's answer depends on free memory, a value is rounded without a message, or the matrix says
something that doesn't happen.

## Approaches

| | Approach | Result |
| :--- | :--- | :--- |
| A | Fix each place that is wrong | Quickest now. It is what caused the list above |
| **B** | **One catalog. The spill and the connectors are checked against it** | **Chosen.** One definition, moved into use step by step |
| C | Rewrite the engine so that every value carries its type | Cleanest, but touches every operator and slows each row |

## The three owners

| Owner | Rule |
| :--- | :--- |
| **The engine** | Owns the catalog: what each type is, its limits, how it compares and how it reads as text |
| **The spill** | Doesn't negotiate. It returns the same type and value, or the statement stops with an error |
| **A connector** | Knows its own system. It answers how it will store each type, and does the conversion |

The spill is not a connector. A connector translates for another system. The spill is the engine's own memory on disk.

## The catalog

One entry for each type. Other names, such as `INTEGER`, `DOUBLE` and `GUID`, point to the same entry.

| Type | Held in memory as | Limits | Equal when |
| :--- | :--- | :--- | :--- |
| `BIT` | `bool` | true, false | Same value. 1 and 0 count as true and false |
| `TINYINT`, `SMALLINT`, `INT`, `BIGINT` | `byte`, `short`, `int`, `long` | Their documented ranges | Same number, whatever the width |
| `DECIMAL`, `MONEY` | `decimal` | 28 to 29 digits | Same number. 1.10 equals 1.1, and each keeps its digits as text |
| `REAL`, `FLOAT` | `float`, `double` | About 7 and 15 to 17 digits | Same value |
| `DATE` | `DateOnly` | Years 1 to 9999 | Same day |
| `TIME` | `TimeSpan` | 100 nanoseconds | Same duration |
| `DATETIME`, `DATETIME2`, `TIMESTAMP` | `DateTime` | 100 nanoseconds | Same date and time |
| `DATETIMEOFFSET` | `DateTimeOffset` | 100 nanoseconds, with its offset | Same moment. The offset is kept |
| `UNIQUEIDENTIFIER` | `Guid` | | Same value |
| Text types, `JSON`, `XML` | `string` | | As today |
| `VARBINARY`, `BLOB` | `byte[]` | | Same bytes |
| Protected values | As today | Always encrypted in the spill | As today |

**Declared, not guessed.** A column's type comes from its table, its `CAST` or its source. Today several places look at
the first value that isn't NULL. Guessing stays only where a source has no types, such as a CSV file.

**Comparing `FLOAT` with other numbers** keeps today's rule for equal and unequal. Only the loss of very small and very
large values is corrected.

## The spill

- Every catalog type has a stored form that returns it exactly. This applies to the Arrow, Parquet and JSON formats and to
  the packed rows of joins and `DISTINCT`.
- The file records the catalog type of each column, not a group such as "Integer".
- A column with mixed types keeps the type of each value.
- A value without a stored form stops the statement with `SPILL_TYPE_NOT_SUPPORTED`. It is never turned into text.
- A saved session from an older version either loads correctly or is refused with a clear message.

## The negotiation

Before anything is written, the engine tells the connector the catalog type of each column, and the target column's type
if there is one. The connector gives one answer for each column:

| Answer | Meaning | What the author sees |
| :--- | :--- | :--- |
| **Exact** | The system has this type | Nothing |
| **Converted** | Stored in another form that holds every value | A notice, unless it is that system's normal format |
| **Checked** | It fits only some values, so each one is checked when it is written | A notice. The statement fails at a value that doesn't fit |
| **Refused** | There is no safe form | An error before anything changes, with a `CAST` that would work |

**The best fit is chosen in this order**, so that data loss is the last thing that can happen:

1. The same type.
2. A wider type of the same kind, such as `INT` in a 64-bit whole number.
3. The system's normal text form, if it converts back to the same value, such as a date in a CSV file.
4. Checking each value.
5. Refusing.

A connector never rounds, cuts or drops anything by itself. If the author accepts a loss, the script says so:

```sql
SELECT id, CAST(amount AS DECIMAL(10,2)) AS amount INTO crm.orders FROM #orders;
```

Examples:

| Engine type | CSV | SQL Server | Neo4j |
| :--- | :--- | :--- | :--- |
| `DATE` | Converted: `2026-12-23`, its normal format | Exact | Exact |
| `BIGINT` | Converted: digits, its normal format | Exact | Exact |
| `DECIMAL(28,6)` | Converted: digits, its normal format | Exact | Checked: it has no decimal type |
| `DATETIMEOFFSET` | Converted: text with the offset | Exact | Exact |
| `VARBINARY` | Converted: hexadecimal text | Exact | Exact |

These show the format. The real answers come from testing each connector.

**Reading** uses the same answers in the other direction. A system's type that the catalog can't hold, such as an Oracle
number with 38 digits, is checked value by value, and the message suggests a cast in the source query.

This is the check before a change (part 2a) and the rule for values (part 6) of
[the write contract](connector-write-contract.md). That contract says how a connector writes. This one says what it can
hold.

## The matrix

- It is generated from the connectors' answers: one page, with a row for each type and a column for each connector.
- A cell shows the answer, the form that is stored, and the `CAST` to use if the author wants something else.
- A test fails if the page differs from the code. Another test writes each type at its limits and reads it back, so that
  an answer must also be true.
- `HELP` and the editor show the same text.

It replaces the hand-written tables in [type mapping](../../reference/connectors/type-mapping.md).

## Delivery

| Part | Content | Scripts affected | Target |
| :--- | :--- | :--- | :--- |
| 1 | The catalog. The spill moves onto it, with one test of every type, operator and format, with and without a spill (#344) | Answers no longer change when a query spills | v0.24.0 |
| 1a | Comparison follows the catalog: `BIT` with 1 and 0, and very small and large `FLOAT` values as keys. `DATETIME2` gets a rule in `CAST` | Some comparisons give another answer. Listed as breaking | v0.24.0 |
| 2 | Columns carry their declared type through the engine | None expected | v0.25.0 |
| 3 | The negotiation and the matrix, one connector at a time, Neo4j first | Some loads are refused, or show a notice | v0.25.0 |
| 4 | Conversion, file formats and reports use the catalog. Their own type lists are removed | None expected | v0.25.0 or later |

**Part 2, as built (#634):** each batch has the declared type of its columns in `TableSchema`, next to the names. It says
what a column holds and never converts a value. It comes from the statement or the source, never from looking at values.
A column has none when nobody declared it (arithmetic, a literal, a CSV or SQLite column), when the two sides of a `UNION`
differ, or when `TRANSFORM` computes it. A table drops a type as soon as it stores a value that does not fit it, so a
connector can rely on a type that it receives. The SLT runner checks this for every result.

**Why not everything now:** about 40 files change. Doing that days before the freeze on 29 December could cause the same
silent errors that this removes. Until part 4, a test lists the files that still decide for themselves, and fails if one
is added.

## Trade-offs

- **Some loads that work today will be refused.** They lose data now, without a message.
- **`CAST(1 AS BIT) = 1` becomes true.** A script that relies on it being false changes its answer.
- **The spill may use more space**, because it stores exact types. Part 1 measures this and the speed.

## Left to the builder

Names of types and files, the stored form of each type in each spill format, and the wording of messages.
