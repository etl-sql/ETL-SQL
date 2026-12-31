---
trigger: $xml
label: CREATE CONNECTION … ON XML
description: XML file connection with the path to the element that contains the rows
---
CREATE CONNECTION «ConnName» AS XML(
  PATH      = '«path/to/file.xml»',
  ROOT_PATH = '«/Root/Items»',
  TRANSACTIONAL = «ON»
);
