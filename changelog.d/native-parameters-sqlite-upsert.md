### Fixed

- Native SQLite execution binds sequential and one-based indexed `WITH`
  markers. PostgreSQL parameter translation preserves quoted SQL, comments,
  and native JSON question-mark operators.
- Repeating a structured SQLite connection declaration in an interactive
  session rebuilds the target from its database option. Option-only
  `CREATE OR ALTER` patches retain the existing SQLite target.
