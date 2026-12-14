// Strips the juggler evaluation field that playwright-core 1.66 added but the Camoufox Firefox
// build's juggler does not describe in its protocol scheme.
//
// playwright-core 1.66 started sending `userGesture: true` on Runtime.evaluate and
// Runtime.callFunction, which is every script it runs in a page. Camoufox's juggler declares
// neither, and its Dispatcher validates params strictly, so every evaluation failed with:
//   Found property "<root>.userGesture" - true which is not described in this scheme
// Leaving the field out restores the exact 1.65 wire shape, which Camoufox accepts. Build
// Neither 158.0.1-beta.41 nor 159.0-beta.47 describes it; this guard goes when the pinned build does.
//
// 1.66 also sends `background` on Browser.newPage, which that build does not describe either. It
// is left alone: the field is absent unless a caller asks for a background page, and ours never do.
const fs = require('fs');

const file = process.env.PW_CORE_BUNDLE || '/app/node_modules/playwright-core/lib/coreBundle.js';

// The three juggler sends. Chromium's own `userGesture: true` ends its object, with no comma, and
// is left alone.
const sends = [
  {
    needle:
      '          expression: expression2,\n' +
      '          userGesture: true,\n' +
      '          returnByValue: true,\n' +
      '          executionContextId: this._executionContextId\n',
    replacement:
      '          expression: expression2,\n' +
      '          returnByValue: true,\n' +
      '          executionContextId: this._executionContextId\n',
  },
  {
    needle:
      '          expression: expression2,\n' +
      '          userGesture: true,\n' +
      '          returnByValue: false,\n' +
      '          executionContextId: this._executionContextId\n',
    replacement:
      '          expression: expression2,\n' +
      '          returnByValue: false,\n' +
      '          executionContextId: this._executionContextId\n',
  },
  {
    needle:
      '          functionDeclaration,\n' +
      '          userGesture: true,\n' +
      '          args: [\n',
    replacement:
      '          functionDeclaration,\n' +
      '          args: [\n',
  },
];

let src = fs.readFileSync(file, 'utf8');
for (const { needle, replacement } of sends) {
  if (src.split(needle).length !== 2) {
    console.error(
      'patch-usergesture: anchor not found exactly once for a juggler Runtime send — playwright-core ' +
      'internals changed. Re-verify whether it still sends userGesture, and whether Camoufox\'s ' +
      'juggler now describes it, and update or remove this guard.');
    process.exit(1);
  }
  src = src.replace(needle, replacement);
}
fs.writeFileSync(file, src);
console.log('patch-usergesture: stripped userGesture from juggler evaluations.');
