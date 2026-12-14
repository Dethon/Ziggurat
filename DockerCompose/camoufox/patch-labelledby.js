// Stops playwright-core's injected script from reading `ariaLabelledByElements`, which crashes a
// page's process in the Camoufox Firefox build.
//
// playwright-core 1.65 started naming elements by the `ariaLabelledByElements` property and
// resolves the aria-labelledby ids itself only when that is empty. In Camoufox (158.0.1-beta.41, and still in 159.0-beta.47)
// two script worlds reading the property on one element kill the content process ("Page crashed").
// Playwright's own world, the one our scripts run in and the page's are all different worlds, so a
// role lookup from a second one, or after the page's own script had read the property, was enough.
// Always resolving the ids restores what 1.64 did. What is lost is a label a page sets through the
// property alone, with no aria-labelledby ids, which 1.64 never saw either.
const fs = require('fs');

const file = process.env.PW_CORE_BUNDLE || '/app/node_modules/playwright-core/lib/coreBundle.js';

const needle =
  'const refs = element.ariaLabelledByElements || getIdRefs(element, element.getAttribute("aria-labelledby"));';
const replacement =
  'const refs = getIdRefs(element, element.getAttribute("aria-labelledby"));';

const src = fs.readFileSync(file, 'utf8');
const patched = src.split(needle).join(replacement);
// The anchor being gone and a read of the property anywhere else are the same danger.
if (patched === src || patched.includes('ariaLabelledByElements')) {
  console.error(
    'patch-labelledby: playwright-core no longer reads ariaLabelledByElements exactly where this ' +
    'guard expects. Re-verify whether two worlds reading it still crash Camoufox\'s page ' +
    '(CamoufoxLabelledByCrashTests) and update or remove this guard.');
  process.exit(1);
}
fs.writeFileSync(file, patched);
console.log('patch-labelledby: accessible names resolve aria-labelledby ids, not the element property.');
