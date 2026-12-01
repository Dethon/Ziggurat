// What every script runs in: a process of its own with no permissions, spoken to over standard input and
// output alone, a JSON object a line.
//
// The script arrives on the first line, once this has said it is ready, and is evaluated as the body of an async function. **It is never
// a file and never a module**: Deno loads a module's static imports, and the dynamic ones written as
// literals, without asking its read permission, so a script run as a file reads any file here. A
// function body has no static imports, and what it imports while it runs asks for the permission.
//
// Nothing here is security. The script shares this process and can do or say anything this file can;
// what holds is the process's permissions, the launcher's reading of each line, and the container.

const encoder = new TextEncoder();
const say = (message) => {
  const line = encoder.encode(JSON.stringify(message) + "\n");
  for (let sent = 0; sent < line.length;) {
    sent += Deno.stdout.writeSync(line.subarray(sent));
  }
};

const lines = Deno.stdin.readable
  .pipeThrough(new TextDecoderStream())
  .pipeThrough(
    new TransformStream({
      start() {
        this.rest = "";
      },
      transform(text, out) {
        const parts = (this.rest + text).split("\n");
        this.rest = parts.pop();
        parts.forEach((line) => out.enqueue(line));
      },
    }),
  )
  .getReader();

// Said before anything of a script's is here: until it is, this process may fail and be started again.
say({ type: "ready" });
const { script } = JSON.parse((await lines.read()).value);

const waiting = new Map();
let last = 0;
const call = (name, args) =>
  new Promise((resolve, reject) => {
    const id = ++last;
    waiting.set(id, { name, resolve, reject });
    say({ type: "call", id, name, args });
  });

const answers = (async () => {
  for (let next = await lines.read(); !next.done; next = await lines.read()) {
    const { id, value, error } = JSON.parse(next.value);
    const { resolve, reject } = waiting.get(id) ?? {};
    waiting.delete(id);
    error === undefined ? resolve?.(value) : reject?.(Object.assign(new Error(error.message), error));
  }
})();

for (const level of ["debug", "log", "info", "warn", "error"]) {
  console[level] = (...values) =>
    say({
      type: "log",
      level,
      text: values.map((value) => typeof value === "string" ? value : Deno.inspect(value)).join(" "),
    });
}

// How the script ended is said once: what it threw, first of all, even once its body has returned, and
// otherwise as this process runs out of anything left to do.
let returned = false;
let told = false;
const tellOnce = (message) => {
  if (!told) {
    told = true;
    say(message);
  }
};
const threw = (error) =>
  tellOnce({
    type: "threw",
    error: error instanceof Error
      ? { name: String(error.name), message: String(error.message), stack: String(error.stack) }
      : { name: typeof error, message: String(error) },
  });
globalThis.addEventListener("error", (event) => threw(event.error));
globalThis.addEventListener("unhandledrejection", (event) => threw(event.reason));

// Once its body has returned, no call is answered any more: one still waiting never will be, nor whatever was
// to follow it, so a script that ends with one did not do what it set out to.
globalThis.addEventListener("unload", () => {
  if (!returned) {
    return;
  }
  const unanswered = [...new Set([...waiting.values()].map(({ name }) => String(name).slice(0, 60)))].slice(0, 5);
  tellOnce(unanswered.length === 0 ? { type: "done" } : {
    type: "threw",
    error: { name: "Error", message: `The script ended before these calls were answered: ${unanswered.join(", ")}. Await every call.` },
  });
});

try {
  const AsyncFunction = (async () => {}).constructor;
  await new AsyncFunction("call", script)(call);
  returned = true;
} catch (error) {
  threw(error);
}

// Standard input would hold the process open; anything else the script left running still does.
await lines.cancel();
await answers;
