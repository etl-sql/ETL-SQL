### Security

- **Deeply nested parentheses no longer crash the host.** A script that opened a few thousand `(`
  around a query (or just a few thousand `(`) recursed until the stack overflowed, which ends the
  process: such a script sent to Portal's script projection could take the whole Portal down. Query
  nesting is now capped at 100 levels, like expression nesting, and deeper input is a syntax error
  ("Query nesting exceeds the maximum supported depth of 100"). Found when the Portal test suite
  crashed on its hostile-input test (`ScriptDagProjectionServiceTests`); affected since v0.22.0,
  when WITH support in every query expression added the path (`Parser.ParseQueryTerm`,
  `IsParenthesizedQueryAt`, `CoreExpressionParserTests`).
