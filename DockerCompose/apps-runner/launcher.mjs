// The apps runner: one connection is one run. Whoever connects (the apps server, the only one on this
// network) sends the script, is asked each call it makes, answers them, and is told how the run ended.
//
// One script runs at a time, and the next is taken only once the last one's process has ended; a run sent
// meanwhile is refused as busy. So there is never another script to read under /proc, nor one for the
// kernel to end when the running one has taken all the memory. Its end is said only then, so whoever
// hears it may send the next at once.
//
// What a script's process says is read as a stranger's: each line must be one of the few messages
// below, and only what this file names of it is passed on.

const PORT = 8080;
const DENO = [
  "/bin/deno", "run", "--no-prompt", "--no-remote", "--no-npm", "--no-config", "--no-lock", "--no-code-cache",
  "--v8-flags=--max-old-space-size=64", "/runner/bootstrap.mjs",
];

// A process the kernel ended is gone before all it held is given back, and in between the container is
// full: a script started then failed at once, and so did the shell below, at whatever it did first (its
// own start, a read, a fork). So **a process is sent its script only once it says it is ready**, and one
// that failed before has run nothing of the script's and is started again, for as long as this.
const START_WITHIN = 5000;
const START_AGAIN_AFTER = 20;

// What a script's process does before it becomes Deno. Any of it failing is a start that failed.
//
// - **It waits for that memory**, so a script has its whole room from its first line. Files are not counted:
//   Deno's own (below) are no script's to give back, and the kernel gives the rest back as they are needed.
//   Counted, they left so little that this process's own memory, after a few answers nobody read, kept
//   any script from starting. Only the shell's own words here: it may be unable to start anything else.
// - **It makes itself the one the kernel ends.** The container's processes start exempt (compose's
//   `oom_score_adj: -1000`), this one among them, since a score only makes the launcher less likely: while
//   the script it had ended was still going, the kernel looked again and ended the launcher. Raising its
//   own score needs no privilege. One whose score could not be raised starts nothing.
const FREE_BELOW = 128 * 1024 * 1024;
const SCRIPT = `
  look() {
    read -r used < /sys/fs/cgroup/memory.current || return 1
    while read -r name bytes; do
      [ "$name" != file ] || used=$((used - bytes))
    done < /sys/fs/cgroup/memory.stat
  }
  tries=0
  look || exit 1
  while [ "$used" -gt ${FREE_BELOW} ]; do
    [ "$tries" -lt 200 ] || exit 1
    tries=$((tries + 1))
    sleep 0.01
    look || exit 1
  done
  echo 500 > /proc/self/oom_score_adj && exec "$@"`;

// How long a script may run once it is ready, whatever is asked for. One that ended its own work but left
// a worker or a timer going is still running.
const LONGEST = 30_000;

// What a script may say in one line, in all, and in how many lines; and what it may be answered, read or
// not, since what it has not read waits here. Past any of them its run ends: this process's memory is
// every run's. In characters, as decoded.
const MAX_LINE = 1024 * 1024;
const MAX_SAID = 8 * 1024 * 1024;
const MAX_LINES = 1000;
const MAX_ANSWERED = 16 * 1024 * 1024;
const MAX_NAME = 64;
const LEVELS = ["debug", "log", "info", "warn", "error"];

// The end of what a process wrote to standard error: V8 says there that it reached its heap limit.
const ERROR_KEPT = 4096;

const encoder = new TextEncoder();

// Deno's own files, kept in memory (compose's `memlock` allows them, and its memory limit counts them). Where
// this container was the first to read them, as the deployed one is, they are its to take back, and **a
// script out of memory was never ended**: the kernel always had some of Deno to drop, whatever needed it
// next read it off the disk again, this process included, and everything on the machine waited for that
// disk. Kept, there is nothing to drop. What cannot be kept starts nothing. No permission of this is a
// script's: each process is started with none (DENO).
//
// **They are kept again before each script**, since a lock does not hold a file's pages in memory for good: the
// kernel may take them out of a locked mapping, and then they are dropped like any others until something
// asks for them. The deployed one had lost a quarter of Deno's a minute after it started. Locking what is
// locked brings back what is missing, and costs next to nothing where nothing is.
const GLIBC = "/usr/local/lib/glibc";
const SEEK_END = 2;
const PROT_READ = 1;
const MAP_SHARED = 1;

const { symbols: libc } = Deno.dlopen(`${GLIBC}/libc.so.6`, {
  open: { parameters: ["buffer", "i32"], result: "i32" },
  lseek: { parameters: ["i32", "i64", "i32"], result: "i64" },
  mmap: { parameters: ["pointer", "usize", "i32", "i32", "i32", "i64"], result: "pointer" },
  mlock: { parameters: ["pointer", "usize"], result: "i32" },
  close: { parameters: ["i32"], result: "i32" },
});

// Mapped once, for as long as this process is. One that could not be opened or mapped cannot be locked either.
const kept = [
  "/bin/deno",
  ...[...Deno.readDirSync(GLIBC)].filter((entry) => entry.isFile).map((entry) => `${GLIBC}/${entry.name}`),
].map((file) => {
  const opened = libc.open(encoder.encode(`${file}\0`), 0);
  const size = libc.lseek(opened, 0n, SEEK_END);
  const at = libc.mmap(null, size, PROT_READ, MAP_SHARED, opened, 0n);
  libc.close(opened);
  return { file, at, size };
});

function keepInMemory() {
  for (const { file, at, size } of kept) {
    if (size <= 0n || libc.mlock(at, size) !== 0) {
      throw new Error(`${file} could not be kept in memory`);
    }
  }
}

class TooMuch extends Error {}

async function* linesOf(stream) {
  let rest = "";
  let said = 0;
  let count = 0;
  for await (const text of stream.pipeThrough(new TextDecoderStream())) {
    said += text.length;
    const parts = (rest + text).split("\n");
    rest = parts.pop();
    count += parts.length;
    if (said > MAX_SAID || count > MAX_LINES || [rest, ...parts].some((line) => line.length > MAX_LINE)) {
      throw new TooMuch();
    }
    yield* parts;
  }
}

// One line as the message it is, or null for anything else: each kind's own fields and no others, so
// nothing is passed on but what is named here.
function read(line) {
  let message;
  try {
    message = JSON.parse(line);
  } catch {
    return null;
  }
  const has = (value, ...fields) =>
    typeof value === "object" && value !== null && !Array.isArray(value) &&
    Object.keys(value).every((field) => fields.includes(field));
  const text = (value) => typeof value === "string";
  switch (message?.type) {
    case "call":
      return has(message, "type", "id", "name", "args") && Number.isSafeInteger(message.id) && message.id > 0 &&
          text(message.name) && message.name.length <= MAX_NAME
        ? message
        : null;
    case "log":
      return has(message, "type", "level", "text") && LEVELS.includes(message.level) && text(message.text) ? message : null;
    case "done":
      return has(message, "type") ? message : null;
    case "threw":
      return has(message, "type", "error") && has(message.error, "name", "message", "stack") &&
          text(message.error.name) && text(message.error.message) && ["string", "undefined"].includes(typeof message.error.stack)
        ? message
        : null;
    default:
      return null;
  }
}

async function lastOf(stream) {
  let kept = "";
  for await (const text of stream.pipeThrough(new TextDecoderStream())) {
    kept = (kept + text).slice(-ERROR_KEPT);
  }
  return kept;
}

// How a process that never said how its script ended, or said it ended well and then failed, came to its end.
const diedOf = (status, errors) =>
  status.signal === "SIGKILL" || /heap limit|out of memory/i.test(errors) ? "memory" : "died";

function tell(socket, message) {
  if (socket.readyState === WebSocket.OPEN) {
    socket.send(JSON.stringify(message));
  }
}

const pause = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

function end(child) {
  try {
    child.kill("SIGKILL");
  } catch {
    // It has ended already.
  }
}

// One try at a process ready for a script: null for one that failed first, which has then ended.
async function tryStart(within) {
  let child;
  try {
    child = new Deno.Command("/bin/sh", {
      args: ["-c", SCRIPT, "sh", ...DENO],
      clearEnv: true,
      stdin: "piped",
      stdout: "piped",
      stderr: "piped",
    }).spawn();
  } catch {
    return null;
  }
  const errors = lastOf(child.stderr).catch(() => "");
  const lines = linesOf(child.stdout);
  // One given up on may have said it is ready just before: ended all the same, it has not started.
  let gaveUp = false;
  const late = setTimeout(() => {
    gaveUp = true;
    end(child);
  }, within);
  try {
    const first = await lines.next();
    if (!gaveUp && !first.done && first.value === '{"type":"ready"}') {
      return { child, lines, errors };
    }
  } catch {
    // What it wrote could not be read: a start that failed.
  } finally {
    clearTimeout(late);
  }
  end(child);
  await child.status;
  return null;
}

async function start() {
  try {
    keepInMemory();
  } catch (error) {
    console.error(error.message);
    return null;
  }
  const until = performance.now() + START_WITHIN;
  for (let left = START_WITHIN; left > 0; left = until - performance.now()) {
    const started = await tryStart(left);
    if (started !== null) {
      return started;
    }
    await pause(START_AGAIN_AFTER);
  }
  return null;
}

async function run(socket, { script, deadlineMs }) {
  const started = await start();
  if (started === null) {
    return { type: "end", outcome: "unstarted" };
  }
  const { child, lines, errors } = started;

  // Why this run was ended, when it did not end by itself: the first reason stands.
  let ended = null;
  const stop = (outcome) => {
    ended ??= outcome;
    end(child);
  };
  const input = child.stdin.getWriter();
  // A process that has gone, or stopped reading, is found out by its end and not by this.
  const write = (message) => input.write(encoder.encode(JSON.stringify(message) + "\n")).catch(() => {});

  let answered = 0;
  socket.onmessage = ({ data }) => {
    answered += data.length;
    if (answered > MAX_ANSWERED) {
      stop("output");
      return;
    }
    const { id, value, error } = JSON.parse(data);
    write({ id, value, error });
  };
  // Nobody is left to answer it, or to hear how it ended.
  socket.onclose = () => stop("lost");
  if (socket.readyState !== WebSocket.OPEN) {
    stop("lost");
  }

  // From when it is sent: how long its process took to start is not the script's.
  const sent = performance.now();
  const late = setTimeout(
    () => stop("deadline"),
    Number.isSafeInteger(deadlineMs) && deadlineMs > 0 ? Math.min(deadlineMs, LONGEST) : LONGEST,
  );
  let result = null;
  try {
    write({ script });
    for await (const line of lines) {
      const message = ended === null ? read(line) : null;
      if (message === null) {
        stop("protocol");
        break;
      }
      if (message.type === "call" || message.type === "log") {
        tell(socket, message);
      } else if (result === null) {
        result = message;
      } else {
        stop("protocol");
        break;
      }
    }
  } catch (error) {
    stop(error instanceof TooMuch ? "output" : "protocol");
  }
  const status = await child.status;
  const ms = Math.round(performance.now() - sent);
  clearTimeout(late);
  socket.onclose = null;

  if (ended !== null) {
    return { type: "end", outcome: ended, ms };
  }
  // A process that failed did not end well, whatever was said in it.
  return result === null || (result.type === "done" && !status.success)
    ? { type: "end", outcome: diedOf(status, await errors), ms }
    : { type: "end", outcome: result.type, error: result.error, ms };
}

let running = false;

async function take(socket, message) {
  if (running) {
    return { type: "end", outcome: "busy" };
  }
  running = true;
  try {
    return await run(socket, message);
  } finally {
    running = false;
  }
}

keepInMemory();

Deno.serve({ hostname: "0.0.0.0", port: PORT }, (request) => {
  if (request.headers.get("upgrade") !== "websocket") {
    return new Response("ok");
  }
  const { socket, response } = Deno.upgradeWebSocket(request);
  socket.onmessage = ({ data }) =>
    take(socket, JSON.parse(data))
      .then((end) => tell(socket, end))
      // Whatever one run came to, it is that run's: nothing of it may reach this process's end.
      .catch((error) => console.error("a run failed:", error.name))
      .finally(() => socket.close());
  return response;
});
