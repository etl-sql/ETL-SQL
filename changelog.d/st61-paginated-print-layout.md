### Fixed

- **A page break after the last part of a paginated report no longer adds a blank page (ST61).**
  Studio's "Start a new page after the detail table" sets a break after the detail table, which
  usually ends the report, and the exported PDF then ended on a page holding only the header and
  footer. A break now starts a new page only when something follows it.
- **Portal exports of an untitled report no longer open with a piece of the script (ST61).** A
  report with no title of its own is titled from its source's name. The Portal preview passed the
  script text as that name, so a Portal PDF export opened with whatever followed the script's last
  slash — in a paginated report, usually part of its `PRINT_LAYOUT` clause. It is now titled
  `preview`, as in desktop Studio.
