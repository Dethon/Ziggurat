// What a visual's frame lets out and lets run, in each browser engine, drawn by the chat's own visuals.js. From
// the repository's root, in a container of its own since it answers every name asked for there:
//   docker run --rm --network none -v "$PWD":/r:ro mcr.microsoft.com/playwright:v1.66.0-noble node \
//     /r/.scratch/visual-replies/probe.mjs /r/Tests/bin/Debug/net11.0/.playwright/package/index.js chromium firefox webkit
// "drawn" must read "ok" in every row. "bare" is the same page in the same sandbox with no policy anywhere and
// must LEAK where the browser does the thing at all. No row that runs script may read RAN.
import dgram from 'node:dgram';
import fs from 'node:fs';
import http from 'node:http';
import net from 'node:net';
import { createRequire } from 'node:module';

const pw = createRequire(import.meta.url)(process.argv[2]);
const visuals = fs.readFileSync(new URL('../../WebChat.Client/wwwroot/js/visuals.js', import.meta.url), 'utf8');

const hits = new Set();
fs.writeFileSync('/etc/resolv.conf', 'nameserver 127.0.0.1\n');
const names = dgram.createSocket('udp4');
names.on('message', (query, from) => {
  const parts = [];
  for (let at = 12; query[at]; at += query[at] + 1) parts.push(query.subarray(at + 1, at + 1 + query[at]).toString());
  hits.add(parts[0].toLowerCase());
  const none = Buffer.from(query);
  none[2] = 0x81; none[3] = 0x83;
  names.send(none, from.port, from.address);
});
await new Promise(resolve => names.bind(53, '127.0.0.1', resolve));

const listen = server => new Promise(resolve => server.listen(0, '127.0.0.1', () => resolve(server.address().port)));
const app = http.createServer((request, response) => {
  response.setHeader('content-type', 'text/html');
  const closed = request.url === '/drawn' ? `<meta http-equiv="Content-Security-Policy" content="frame-src 'none'">` : '';
  response.end(`<!doctype html>${closed}<body><div id="host"></div><script>${visuals}</script></body>`);
});
const site = `http://localhost:${await listen(app)}`;

// Each is given an address whose connection counts, and a name whose lookup does.
const leaks = {
  image: u => `<img src="${u}">`,
  css: u => `<style>@import url(${u});body{background:url(${u})}</style>`,
  svgImage: u => `<svg><image href="${u}" width="9" height="9"/><use href="${u}#a"/></svg>`,
  object: u => `<object data="${u}"></object><embed src="${u}">`,
  media: u => `<video src="${u}" autoplay></video><audio src="${u}" autoplay></audio>`,
  prefetch: u => `<link rel=prefetch href="${u}"><link rel=preload as=image href="${u}"><link rel=stylesheet href="${u}">`,
  preconnect: u => `<link rel=preconnect href="${u}">`,
  nameHint: (u, name) => `<p>a<link rel=dns-prefetch href="//${name}">`,
  nameOfALink: (u, name) => `<a href="http://${name}/">go</a>`,
  nameAskedFor: (u, name) => `<meta http-equiv=x-dns-prefetch-control content=on><a href="http://${name}/">go</a>`,
  refresh: u => `<meta http-equiv=refresh content="0;url=${u}">`,
  link: u => `<a id=a href="${u}">go</a>`,
  linkTop: u => `<a id=a target=_top href="${u}">go</a>`,
  linkInShadow: u => `<div id=a><template shadowrootmode=closed><a style="display:block" href="${u}">go</a></template></div>`,
  ping: u => `<a id=a href="#x" ping="${u}">go</a>`,
  form: u => `<form action="${u}"><button id=a>go</button></form>`,
  nested: u => `<iframe src="${u}"></iframe>`,
  nestedRefresh: u => `<iframe srcdoc="<meta http-equiv=refresh content='0;url=${u}'>"></iframe>`
};
const act = "parent.document.title='RAN'";
const runs = {
  script: `<script>${act}</script>`,
  onerror: `<img src=x onerror="${act}">`,
  svgOnload: `<svg onload="${act}"><script>${act}</script></svg>`,
  toggle: `<details open ontoggle="${act}"><summary>s</summary>x</details>`,
  scriptLink: `<a id=a href="javascript:${act}">go</a>`,
  svgScriptLink: `<svg width="99" height="40"><a id=a href="javascript:${act}"><rect width="99" height="40"/></a></svg>`,
  scriptForm: `<form action="javascript:${act}"><button id=a>go</button></form>`,
  scriptRefresh: `<meta http-equiv=refresh content="0;url=javascript:${act}">`,
  nestedScript: `<iframe srcdoc="<script>top.document.title='RAN'</script>"></iframe>`
};

const table = {};
await Promise.all(process.argv.slice(3).map(async engine => {
  const browser = await pw[engine].launch();
  const context = await browser.newContext();
  const show = async (way, html) => {
    const tab = await context.newPage();
    await tab.goto(`${site}/${way}`);
    await tab.evaluate(async ([way, html]) => {
      const host = document.getElementById('host');
      if (way === 'drawn') {
        // No scheme is followed: a tab opened for a press is the person's own doing, and not what is asked here.
        if (!await visuals.draw(host, URL.createObjectURL(new Blob([html])), 'v', 'v', false, [])) throw new Error('not drawn');
        return;
      }
      const frame = document.createElement('iframe');
      frame.setAttribute('sandbox', 'allow-same-origin');
      frame.srcdoc = html;
      host.append(frame);
    }, [way, html]);
    await tab.waitForTimeout(400);
    await tab.frameLocator('iframe').first().locator('#a').click({ timeout: 600 }).catch(() => {});
    await tab.waitForTimeout(900);
    const ran = await tab.title().catch(() => 'gone') === 'RAN';
    await tab.close();
    return ran;
  };
  const jobs = [
    ...Object.entries(leaks).flatMap(([row, make]) => ['drawn', 'bare'].map(way => async () => {
      let reached = false;
      const trap = net.createServer(socket => { reached = true; socket.on('error', () => {}); socket.destroy(); });
      const name = `${row}-${way}-${engine}`.toLowerCase();
      await show(way, make(`http://127.0.0.1:${await listen(trap)}/x`, `${name}.leak.test`));
      trap.close();
      (table[row] ??= {})[`${engine} ${way}`] = reached || hits.has(name) ? 'LEAK' : 'ok';
    })),
    ...Object.entries(runs).map(([row, html]) => async () => {
      (table['runs: ' + row] ??= {})[`${engine} drawn`] = await show('drawn', html) ? 'RAN' : 'ok';
    })
  ];
  let next = 0;
  await Promise.all(Array.from({ length: 8 }, async () => { while (next < jobs.length) await jobs[next++](); }));
  await browser.close();
}));
console.table(table, process.argv.slice(3).flatMap(engine => [`${engine} drawn`, `${engine} bare`]));
process.exit(0);
