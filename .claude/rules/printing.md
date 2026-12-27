---
paths:
  - "McpServerPrinter/**"
  - "Domain/Tools/Printing/**"
  - "Infrastructure/Printing/**"
  - "Infrastructure/Clients/Printer/**"
---

# Printing

- IPP quirks: submit as `application/octet-stream` (printers reject unknown content types); normalize text to CRLF (else staircase printing); Get-Jobs requests `job-state` and still drops non-active states, since some printers ignore `WhichJobs.NotCompleted`.
- **A document copied in is queued by its last part** (`ArrivingFiles`); the debounce is for text, which may be edited next, and for an older agent's copy, which never says where it ends.
- **Absence is debounced**: a spooled job is pruned only after staying absent past `ReconcileGraceMilliseconds`, so a transient empty Get-Jobs loses nothing mid-print.
