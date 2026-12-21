### Documentation

- **JSON write behavior is documented (#198).** `json.md` states that `INSERT INTO <conn>.FILE`
  appends to an existing file and `SELECT … INTO <conn>.FILE` replaces it, and that `TRANSACTIONAL=ON`
  changes how the result is published, not whether it appends. `flatfile.md` gains the same section, so both file pages state the same rules.
