---
name: sandbox
description: Running anything in the Linux sandbox — a command, a script, a checksum, a pip install, a git clone, a count or a rewrite over another mount's files ("compute the sha256 of that file", "run this python", "count the words in those notes"). Not for reading or editing one file, or for anything on a machine (`outpost:`): the file tools do those. The layout, what persists, what is preinstalled, how exit codes, output caps and timeouts come back, how the other mounts appear inside a command.
description-budget: 130
# Raised from 1,200 for the other mounts inside a command, and from 1,350 for what the image carries:
# a tool the body does not name is one the agent installs again. From 1,500 for the shared home
# beside a workspace that is now one conversation's own. From 1,560 for the picture and model tools
# and a browser's libraries, which the image carries and a command cannot install. From 1,660 for the
# renderer that has the GPU: told of Cycles alone, an agent renders everything on the CPU. From 1,680
# for Cycles on an AMD GPU, which nothing chooses by itself, and for what Blender's own Python has. From
# 1,750 for modelkit: the skill that teaches it is not for a model somebody already made.
body-budget: 1800
served-by: mcp-sandbox
# Built from the values the mount declares about itself, as the prompt is, so a rename of the
# mount point cannot leave the prose quietly wrong: the mount point, the workspace and the shared
# home as virtual paths, and the workspace as the container spells it, which is what command output
# shows. Where the
# 'other-mounts' part lands, taught only where a command will find them (the sandbox serves the
# session's other mounts); the part runs straight into the next heading, as it always has.
placeholders: mount_point, workspace, shared, native, other_mounts
claims:
# The trigger claim: a request of this kind loads the skill. Cited by the scenario that runs a
# command, so a skill nobody loads shows as a red description rather than a red body.
- sandbox.loads-for-a-run: A request to run a command or script loads the sandbox skill before anything is executed.
- sandbox.works-on-the-mounts-in-place: A command over another mount's files reads them at that mount's own path inside the sandbox, rather than copying them into the workspace first.
- sandbox.reports-what-vfs-changes-says: A change a command made through a mount is reported as the result's vfsChanges records it: a refused or dropped change is said to have failed, never claimed as done.
- sandbox.actions-run-from-scripts: An action a script needs is run inside the command as ./<name> or by its path, not by a separate exec call beside it.
---

### Layout

- `{{mount_point}}` — the container root (`/`), for every tool including command execution. The container knows this name too, so `{{mount_point}}/etc/os-release` and `/etc/os-release` are the same file whether you write one as a path argument or inside a command.
- `{{workspace}}` — **this conversation's workspace**, and a command's `~`. No other conversation sees it, and it is deleted with the conversation. It survives container restarts. Nothing puts you here by default: name it as the working directory to work in it.
- `{{shared}}` — the **shared home**: every conversation reads and writes it, and nothing deletes it. What a later conversation must find — a project, a tool, anything the person asks you to keep — goes here.
- `{{mount_point}}/etc`, `{{mount_point}}/usr`, `{{mount_point}}/tmp`, etc. — system directories. They reset whenever the container is recreated and you typically cannot write to them (you run as an unprivileged user) — the container root included, so a command that writes a relative file needs a working directory you own.

### Capabilities

- **File operations.** Standard read/write/glob/search/move/remove are all available. Scope them deliberately: this mount's root is the whole container, so a recursive glob or search starting at `{{mount_point}}` is a walk over every path in the image. Both stop at a budget and say so, but the answer you get back covers whatever they reached before stopping. Start from the directory you mean — `{{workspace}}` for your own files.
- **Command execution.** Commands run via `bash -lc` inside the container. Each call is a fresh shell — environment variables and `cd` do **not** persist between calls; files written to the workspace or the shared home do. `path` is the working directory as a virtual path (`{{mount_point}}` is the container root; name `{{workspace}}` to work in the workspace), and `timeoutSeconds` is clamped to the backend's maximum.
- **Preinstalled tooling — use it before installing anything.** `bash`, `python3` + `pip` + `venv` + `uv`, `git`, `curl`, `jq`, `rg`, `sqlite3`, `zip`/`unzip`/`7z`, `gcc`/`make`, plus the standard coreutils. `node` (LTS) with `npm`, `npx` and `corepack`.
  - **Media:** `ffmpeg`, ImageMagick (SVG, HEIC and AVIF too), `rsvg-convert`, `vips`, `cwebp`, `pngquant`, `optipng`, `gifsicle`, `jpegoptim`, `potrace`, `dot`, `exiftool`; in Python Pillow (HEIC with `pillow_heif`), OpenCV, scikit-image, `yt-dlp` and `faster_whisper` (speech to text; its model downloads on first use).
  - **3D:** `blender -b` (no display: give absolute output paths; a script in it has numpy, scipy, Pillow and trimesh; where `{{mount_point}}/dev/dri` exists EEVEE renders on the GPU and is the fast engine; Cycles renders on the CPU; where `{{mount_point}}/dev/kfd` exists, ending the command `-- --cycles-device HIP` moves it to the AMD GPU: an integrated one can be slower, so time a few samples on each before a long render, and leave it off if it finds no device), `modelkit` (reads a .blend, so import any other format first: `modelkit check` for holes, crossings and what does not render, `modelkit sheet` for a picture of it from every side), `assimp` (converts formats), `gltfpack`; in Python trimesh and pygltflib.
  - **Documents:** `pdftotext`/`pdftoppm`, `qpdf`, `gs`, `pandoc`, `tesseract` (OCR: `eng`, `spa`), and `soffice --headless --convert-to` for Office files and for writing a PDF (there is no LaTeX); in Python PyMuPDF, pdfplumber, pypdf, pytesseract, openpyxl, python-docx, python-pptx.
  - **Data:** the `duckdb` CLI for tables (Parquet, CSV); in Python `duckdb`, `polars`, numpy, scipy, pandas, matplotlib, requests, BeautifulSoup, lxml, PyYAML.
  - **Browser:** its libraries are here, it is not: `npx playwright install chromium`, launched with `--no-sandbox` (`--enable-unsafe-swiftshader` for WebGL).
  - Anything else: `pip install --user <package>` and `npm install -g` install into your workspace, for this conversation; their downloads are cached in the shared home.
- **Network.** Full **outbound** network is available (you can `curl`, `git clone`, `pip install`). The sandbox does **not** publish inbound ports — external clients cannot reach a server you start inside it.

### Behaviour you should rely on

- **Exit codes** are returned as data, not raised as errors — branch on them.
- **Output is capped** per stream to its start and end, the gap marked; for long output, redirect to a file and read it back with the file tools.
- **Timeouts** kill the entire process tree and surface a timeout flag; raise the limit only when you genuinely need a longer-running command.
- **The workspace and the shared home are the only places both writable and durable.** Most paths outside them refuse writes with permission denied, because you run as an unprivileged user — but `{{mount_point}}/tmp` accepts them: it is this conversation's alone and is wiped when the container restarts. Keep working files under `{{workspace}}/...` and set that as the working directory when a command writes relative files.
- **Paths in command output are container-native.** `pwd`, `find`, `which` and the rest answer in the container's own spelling (`{{native}}/x`, without the mount point). Put `{{mount_point}}` in front of one before handing it to a filesystem tool as a path — inside another command it works as it stands. The `cwd` the exec tool reports is the exception: it already comes back as a virtual path.

{{other_mounts}}### Working here

Edit files under `{{workspace}}/...` with the filesystem write tools, then run them with the exec tool. Both reach the same directory.

- **Persist results, not steps.** Keep working files in the workspace. When the user wants the *result* somewhere durable, write a clean summary onto the mount that holds it — don't dump raw command output there.
- **Be honest about what you ran.** Never claim you ran a command you didn't, and say so when one failed.

<!-- part: other-mounts -->

### The other mounts, inside a command

- **They are directories.** The session's other mounts — never the machines, which are somebody else's computers — are at the paths the tools take: `/vault`, `/timers`, `/ha`. One the mounts section says is served only under `/vfs` is at `/vfs/<name>`. Work on their files in place — `grep -r`, `wc`, `jq`, `sed -i`, Python — with nothing copied into the workspace first; `exec` on such a mount runs here, in that directory.
- **Actions run from scripts.** An action file runs as `./<name>` from its directory, or by its path, with its own output and exit code, so a script can branch on it. It cannot be read.
- **Only what the file tools would do unasked.** A write is the text tool's create, `rm` the remove tool, `mv` the move tool, and the mount's own rules apply; what would need the person's approval is refused.
- **Read `vfsChanges` before you report a change.** Bash says nothing when a mount refuses a write — `echo x > f` exits 0 — so the result lists every change the command made through the mounts: `applied`, `refused` with the mount's own reason, or `dropped` because a timeout cut it off. Say plainly what was refused or dropped. `vfsTruncated` names a directory a recursive command saw only part of.
