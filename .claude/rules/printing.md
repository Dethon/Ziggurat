---
paths:
  - "McpServerPrinter/**"
  - "Domain/Tools/Printing/**"
  - "Infrastructure/Printing/**"
  - "Infrastructure/Clients/Printer/**"
  - "Domain/Prompts/PrintingPrompt.cs"
  - "Domain/Prompts/Sections/printing_prompt.md"
  - "Domain/Contracts/IPrinter*.cs"
  - "Domain/Contracts/IPrintSpool.cs"
  - "Domain/DTOs/Printing/**"
---

# Printing

- **`SupportedFormats` is the one list**: what copy-in accepts and what `printing_prompt` and the resource description advertise both derive from it, so they cannot drift.
- Printer behaviour (IPP): submit as `application/octet-stream` (printers reject unknown content types); normalize text to CRLF (else staircase printing); Get-Jobs must request `job-state` and still drop non-active states, since some printers ignore `WhichJobs.NotCompleted`.
- **Absence is debounced**: a spooled job is pruned only after staying absent from the printer's active set past `ReconcileGraceMilliseconds`, so a just-submitted job or a transient empty Get-Jobs is not lost mid-print.
