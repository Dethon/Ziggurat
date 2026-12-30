# A shown page is judged, marked and given its stylesheet

Status: ready-for-agent

## What

- `VfsFileShowTool`, for `text/html` alone, asks a judge whether the page can be drawn (spec, decision 2). The judge is a
  `Domain` contract with its adapter in `Infrastructure`, which already has AngleSharp: parsed, never matched by pattern.
- Drawn: the stylesheet goes into the stored copy ahead of the page's own styles, `FsShownFileResult` says so, and
  `SizeBytes` is the stored copy's.
- Not drawn: the bytes are stored untouched, and `Note` says why ("It has a script, so it was shown as a file to
  download, not drawn").
- `ToolImages.ForThePerson` puts the mark on the `AttachmentReference`, left off the wire when absent, as `Stills` is.

`Note` comes today only with `ShownToPerson` false. A page shown as a file is shown, and has a note.

## The stylesheet

Names, not values, are the contract: `--text`, `--text-soft`, `--surface`, `--line`, `--accent`, `--good`, `--warn`,
`--bad`, `--series-1` to `--series-8`. Values are WebChat's (`css/theme.css`) in both themes. The
dark series is the dashboard's `ChartTheme.Palette`, which passes on WebChat's dark surface too; the light one is new. The
page has the surface as its background, a small margin inside and the system font.

## Tests first

- Each reason of decision 2 is named in the note: a script, an event attribute, an outside picture, stylesheet and
  font, `@import`, over 5 MB, not UTF-8.
- A `data:` picture, an inline `<style>`, inline SVG and a link to a site are all drawn.
- The page's own styles win over the stylesheet's.
- A result written before the mark existed still reads, and one from a history carries it.
- The colours shared with `theme.css` are equal in both themes.
- A `.csv`, a picture and a PDF are shown exactly as before.
