// Strips the juggler download field that playwright-core 1.65 added but the
// Camoufox Firefox build's juggler does not describe in its protocol scheme.
//
// playwright-core 1.65 started sending `legacyInterceptor` inside `downloadOptions` on
// Browser.setDownloadOptions, which every new context sends. Camoufox's juggler declares only
// `behavior` and `downloadsDir`, and its Dispatcher validates params strictly, so every context
// failed with:
//   Found property "<root>.downloadOptions.legacyInterceptor" - false which is not described in this scheme
// Leaving the field out restores the exact 1.64 wire shape, which Camoufox accepts. No build up to
// 159.0-beta.43 describes it (daijro/camoufox#1103).
const fs = require('fs');

const file = process.env.PW_CORE_BUNDLE || '/app/node_modules/playwright-core/lib/coreBundle.js';

const needle =
  '              downloadsDir: this._browser.options.downloadsPath,\n' +
  '              // TODO(time:12/2026): remove.\n' +
  '              legacyInterceptor: !!process.env.PLAYWRIGHT_FIREFOX_LEGACY_DOWNLOADS\n';
const replacement =
  '              downloadsDir: this._browser.options.downloadsPath\n';

const src = fs.readFileSync(file, 'utf8');
if (!src.includes(needle)) {
  console.error(
    'patch-downloads: anchor not found for Browser.setDownloadOptions — playwright-core internals ' +
    'changed. Re-verify whether it still sends legacyInterceptor, and whether Camoufox\'s juggler ' +
    'now describes it, and update or remove this guard.');
  process.exit(1);
}
fs.writeFileSync(file, src.split(needle).join(replacement));
console.log('patch-downloads: stripped legacyInterceptor from juggler download options.');
