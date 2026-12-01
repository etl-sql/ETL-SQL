### Fixed

- **Renaming a pipeline task in Studio no longer re-indents its SQL (ST64).** Applying the task
  editor to an `EXECUTE … BEGIN … END` task, even to change only its label, pushed every line of
  the body four spaces further right, because the body the editor sent back already carried its
  own indentation. An unchanged body is now left exactly as written, and an edited one keeps the
  author's indentation.
- **Moving or deleting a pipeline task keeps the lines around it intact (ST64).** In a script with
  no blank line between tasks, Run first, a drag to reorder, or Delete joined the next line onto
  the previous task's `END;`. When the next task waited on another with an `-- @after:` line, that
  line ended up on the wrong line and no longer marked the dependency. A moved task also gained a
  blank line the author never wrote. Tasks now move and delete as whole lines, and a blank line
  goes with them only where the script already separates tasks that way.
