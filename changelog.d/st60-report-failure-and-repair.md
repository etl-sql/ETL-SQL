### Fixed

- **A visual edit in split view no longer loses your place in the code (ST60).** Renaming a
  visual on the canvas rewrote the whole editor text, which moved the cursor to the end of the
  first changed line, dropped the selection and scrolled the code to the top. The change is now
  applied as an edit, so the selection and scroll position stay where you left them.
- **Renaming a visual no longer moves its closing parenthesis (ST60).** When the changed clause was
  the last in its statement, the line break before `)` was removed with it, so
  `TITLE = 'Price list'` followed by `);` on its own line became
  `TITLE = 'Product prices');`. Only the value changes now.
- **A syntax error in desktop Studio keeps the last valid canvas (ST60).** The parser recovers from
  a broken statement by skipping it, and the desktop host sent that partial design to the canvas
  without the error, so the visual being edited disappeared from it. Desktop now reports the error
  with its line and column, as the Portal does, and the canvas keeps its last valid design until
  the script parses again.
- **Canvas tables show their real column names (ST60).** A table without `MAPPINGS` showed its
  sample rows under the placeholder headings `Region`, `Quarter` and `Revenue`. It now labels them
  with the columns they were sampled with.
