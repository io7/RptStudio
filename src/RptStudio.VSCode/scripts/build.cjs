const fs = require('node:fs');
const path = require('node:path');
const {execFileSync} = require('node:child_process');
const dir = path.resolve(__dirname, '..');
const root = path.resolve(dir, '../..');
// With a folder as argument, the script writes only the files of the design page. tools/check-package.cjs compares them with a package.
const media = process.argv[2] ? path.resolve(process.argv[2]) : path.join(dir, 'media');
fs.mkdirSync(media, {recursive: true});
for (const name of ['index.html', 'studio.js', 'studio.css']) {
  fs.copyFileSync(path.join(root, 'src/RptStudio.Web/wwwroot', name), path.join(media, name));
}
// Bundle the shared web modules into the nonce-authorized webview module.
const bundle = path.join(media, 'studio.js');
const wwwroot = path.join(root, 'src/RptStudio.Web/wwwroot');
const componentImport = 'import {createFormulaComponents} from "./formula-components.js";';
const dialogImport = 'import {parameterNode, parameterButton, parameterLabel, parameterModal} from "./parameter-fields.js";';
const readWebModule = name => fs.readFileSync(path.join(wwwroot, name), 'utf8');
const bundledImports = [
  [componentImport, () => readWebModule('formula-components.js')],
  ['import {attachReportMenu, showPrintDateAndTime} from "./print-date-and-time.js";', () => readWebModule('print-date-and-time.js')],
  ['import {showSubreportLinks} from "./subreport-links.js";', () => readWebModule('subreport-links.js')],
  ['import {drawingRefusal} from "./drawing-rules.js";', () => readWebModule('drawing-rules.js')],
  ['import {groupDatabaseFields} from "./database-fields.js";', () => readWebModule('database-fields.js')],
  ['import {showParameterFields, showNewRunningTotal, showRunningTotalFields} from "./parameter-fields.js";', () => readWebModule('parameter-fields.js')],
  ['import {showGroupOrder, showGroupRank, groupRank, groupOrderText} from "./group-order.js";', () => readWebModule('group-order.js').replace(dialogImport, '')],
  ['import {showFormatEditor} from "./format-editor.js";', () => readWebModule('format-editor.js').replace(componentImport, '')],
  ['import {showTextObjectEditor} from "./text-object.js";', () => readWebModule('text-object.js')],
  ['import {createWebHistory} from "./studio-history.js";', () => readWebModule('studio-history.js')],
  ['import {createTextEditor} from "./studio-text-edit.js";', () => readWebModule('studio-text-edit.js')],
  ['import {createFormulaWorkshop} from "./studio-workshop.js";', () => readWebModule('studio-workshop.js')],
  ['import {createOutlineBuilders} from "./studio-outline.js";', () => readWebModule('studio-outline.js')],
  ['import {createReportRenderer} from "./studio-render.js";', () => readWebModule('studio-render.js')],
  ['import {createInspector} from "./studio-inspector.js";', () => readWebModule('studio-inspector.js')]
];
let studioSource = fs.readFileSync(bundle, 'utf8');
for (const [statement, load] of bundledImports) {
  if (!studioSource.includes(statement)) throw new Error('Expected studio.js import not found: ' + statement);
  studioSource = studioSource.replace(statement, load);
}
if (/^\s*import\s+/m.test(studioSource)) throw new Error('Unbundled import remains in media/studio.js.');
fs.writeFileSync(bundle, studioSource);
fs.writeFileSync(path.join(media, 'host.js'), ['canvas.js', 'print-ranges.js', 'print-settings.js', 'print-view.js', 'webview.js'].map(name => fs.readFileSync(path.join(dir, name), 'utf8')).join('\n'));
fs.appendFileSync(path.join(media, 'studio.css'), '\n' + fs.readFileSync(path.join(dir, 'canvas.css'), 'utf8'));
if (process.argv[2]) return;
fs.mkdirSync(path.join(root, 'artifacts'), {recursive: true});
for (const name of ['LICENSE', 'THIRD-PARTY-NOTICES.md']) fs.copyFileSync(path.join(root, name), path.join(dir, name));
const engine = path.join(dir, 'engine');
fs.rmSync(engine, {recursive: true, force: true});
execFileSync('dotnet', ['publish', path.join(root, 'src/RptStudio.EditorHost'), '-c', 'Release',
  '--self-contained', 'false', '-p:UseAppHost=false', '-p:DebugType=None', '-o', engine], {stdio: 'inherit'});
const supportedRids = new Set(['unix', 'linux', 'linux-x64', 'linux-arm64', 'osx', 'osx-x64', 'osx-arm64', 'win', 'win-x64', 'win-arm64']);
const runtimes = path.join(engine, 'runtimes');
if (fs.existsSync(runtimes)) {
  for (const entry of fs.readdirSync(runtimes)) {
    if (!supportedRids.has(entry)) fs.rmSync(path.join(runtimes, entry), {recursive: true, force: true});
  }
}
function stripSymbols(folder) {
  for (const entry of fs.readdirSync(folder, {withFileTypes: true})) {
    const full = path.join(folder, entry.name);
    if (entry.isDirectory()) stripSymbols(full);
    else if (entry.name.endsWith('.pdb')) fs.rmSync(full, {force: true});
  }
}
stripSymbols(engine);
fs.copyFileSync(path.join(root, 'src/RptStudio.Formulas/THIRD-PARTY-LICENSES.txt'), path.join(engine, 'THIRD-PARTY-LICENSES.txt'));
fs.copyFileSync(path.join(root, 'src/RptStudio.Printing/PRINTING-LICENSES.txt'), path.join(engine, 'PRINTING-LICENSES.txt'));
