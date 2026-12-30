// What a visual's frame lets out and lets run, in each browser engine:
//   node probe.mjs <path of a playwright package's index.js> chromium firefox webkit
// The frame is sandbox="allow-same-origin" with no allow-scripts, in a page whose own <meta> policy is
// frame-src 'none'. Every row must read "ok"; the "control" column drops the page's policy and must LEAK.
import http from 'node:http';
import { createRequire } from 'node:module';

const pw = createRequire(import.meta.url)(process.argv[2]);
const listen = server => new Promise(resolve => server.listen(0, '127.0.0.1', () => resolve(server.address().port)));

const hits = new Set();
const outside = http.createServer((request, response) => { hits.add(request.url.slice(1)); response.end('outside'); });
outside.on('upgrade', (request, socket) => { hits.add(request.url.slice(1)); socket.destroy(); });
const out = `http://127.0.0.1:${await listen(outside)}`;

const page = policy => `<!doctype html>${policy ? `<meta http-equiv="Content-Security-Policy" content="frame-src 'none'">` : ''}<body></body>`;
const app = http.createServer((request, response) => {
  response.setHeader('content-type', 'text/html');
  response.end(page(request.url === '/closed'));
});
const site = `http://localhost:${await listen(app)}`;

const visual = body => `<!doctype html><meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; img-src data:; font-src data:; base-uri 'none'; form-action 'none'"><!doctype html><html><head><title>v</title></head><body>${body}</body></html>`;

const leaks = {
  image: u => `<img src="${u}">`,
  css: u => `<style>@import url(${u});body{background:url(${u})}</style>`,
  svgImage: u => `<svg><image href="${u}" width="9" height="9"/><use href="${u}#a"/></svg>`,
  object: u => `<object data="${u}"></object><embed src="${u}">`,
  media: u => `<video src="${u}" autoplay></video><audio src="${u}" autoplay></audio>`,
  prefetch: u => `<link rel=prefetch href="${u}"><link rel=preload as=image href="${u}"><link rel=stylesheet href="${u}">`,
  refresh: u => `<meta http-equiv=refresh content="0;url=${u}">`,
  link: u => `<a id=a href="${u}">go</a>`,
  linkElsewhere: u => `<a id=a target=_blank href="${u}">go</a>`,
  linkTop: u => `<a id=a target=_top href="${u}">go</a>`,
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
await Promise.all(process.argv.slice(3).map(async name => {
  const browser = await pw[name].launch();
  const context = await browser.newContext();
  const show = async (path, body) => {
    const tab = await context.newPage();
    await tab.goto(site + path);
    await tab.evaluate(html => {
      const frame = document.createElement('iframe');
      frame.id = 'v'; frame.setAttribute('sandbox', 'allow-same-origin'); frame.srcdoc = html;
      document.body.append(frame);
    }, visual(body));
    await tab.waitForTimeout(250);
    await tab.frameLocator('#v').locator('#a').click({ timeout: 600 }).catch(() => {});
    await tab.waitForTimeout(700);
    const ran = await tab.title().catch(() => 'gone') === 'RAN';
    await tab.close();
    return ran;
  };
  const jobs = [
    ...Object.entries(leaks).flatMap(([row, make]) => ['/closed', '/control'].map(path => async () => {
      const mark = `${name}${path}/${row}`;
      await show(path, make(`${out}/${mark}`));
      (table[row] ??= {})[name + path] = hits.has(mark) ? 'LEAK' : 'ok';
    })),
    ...Object.entries(runs).map(([row, body]) => async () => {
      (table['runs: ' + row] ??= {})[name + '/closed'] = await show('/closed', body) ? 'RAN' : 'ok';
    })
  ];
  let next = 0;
  await Promise.all(Array.from({ length: 8 }, async () => { while (next < jobs.length) await jobs[next++](); }));
  await browser.close();
}));
console.table(table);
process.exit(0);
