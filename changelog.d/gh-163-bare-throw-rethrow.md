### Fixed

- **Bare `THROW;` in `CATCH` re-raises the caught error (#163).** It raised `An explicit error was
  thrown.` with number 50000, losing the caught message, number and state. Every statement clears
  the last-error record used for `@@ERROR`, including the `THROW` itself, so the re-throw never saw
  the error. `THROW;` now re-raises the error the enclosing `CATCH` block is handling, the same one
  `ERROR_MESSAGE()` and `ERROR_NUMBER()` return, including from a nested `CATCH`. A `THROW;` outside
  `CATCH` is unchanged. The zero-failure quarantine part of #163 is not included.
