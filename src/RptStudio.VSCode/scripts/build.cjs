const fs = require('node:fs');
const path = require('node:path');
const {execFileSync} = require('node:child_process');
const dir = path.resolve(__dirname, '..');
const root = path.resolve(dir, '../..');
const media = path.join(dir, 'media');
fs.mkdirSync(media, {recursive: true});
fs.mkdirSync(path.join(root, 'artifacts'), {recursive: true});
for (const name of ['index.html', 'studio.js', 'studio.css']) {
  fs.copyFileSync(path.join(root, 'src/RptStudio.Web/wwwroot', name), path.join(media, name));
}
// Bundle the shared dialog into the nonce-authorized webview module.
const bundle = path.join(media, 'studio.js');
const componentImport = 'import {createFormulaComponents} from "./formula-components.js";';
const components = fs.readFileSync(path.join(root, 'src/RptStudio.Web/wwwroot/formula-components.js'), 'utf8');
const printDateAndTime = fs.readFileSync(path.join(root, 'src/RptStudio.Web/wwwroot/print-date-and-time.js'), 'utf8');
const subreportLinks = fs.readFileSync(path.join(root, 'src/RptStudio.Web/wwwroot/subreport-links.js'), 'utf8');
const parameterFields = fs.readFileSync(path.join(root, 'src/RptStudio.Web/wwwroot/parameter-fields.js'), 'utf8');
const formatEditor = fs.readFileSync(path.join(root, 'src/RptStudio.Web/wwwroot/format-editor.js'), 'utf8');
const drawingRules = fs.readFileSync(path.join(root, 'src/RptStudio.Web/wwwroot/drawing-rules.js'), 'utf8');
const databaseFields = fs.readFileSync(path.join(root, 'src/RptStudio.Web/wwwroot/database-fields.js'), 'utf8');
fs.writeFileSync(bundle, fs.readFileSync(bundle, 'utf8').replace(componentImport, () => components)
  .replace('import {attachReportMenu, showPrintDateAndTime} from "./print-date-and-time.js";', () => printDateAndTime)
  .replace('import {showSubreportLinks} from "./subreport-links.js";', () => subreportLinks)
  .replace('import {drawingRefusal} from "./drawing-rules.js";', () => drawingRules)
  .replace('import {groupDatabaseFields} from "./database-fields.js";', () => databaseFields)
  .replace('import {showParameterFields, showNewRunningTotal} from "./parameter-fields.js";', () => parameterFields)
  .replace('import {showFormatEditor} from "./format-editor.js";', () => formatEditor.replace(componentImport, '')));
fs.writeFileSync(path.join(media, 'host.js'), ['canvas.js', 'print-ranges.js', 'print-view.js', 'webview.js'].map(name => fs.readFileSync(path.join(dir, name), 'utf8')).join('\n'));
fs.appendFileSync(path.join(media, 'studio.css'), '\n' + fs.readFileSync(path.join(dir, 'canvas.css'), 'utf8'));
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
