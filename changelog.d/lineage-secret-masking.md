### Security

- Lineage masks recognized secrets in formulas, descriptions and tags in job history, saved sessions, both exports, the `eng` tables, `GET_TAG_VALUE` and the Portal. A tag with a name such as `password` is masked as a whole. Lineage that earlier versions stored is masked when it is read; the old text stays in the database file.
