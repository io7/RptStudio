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
fs.writeFileSync(path.join(media, 'host.js'), ['canvas.js', 'print-ranges.js', 'print-view.js', 'webview.js'].map(name => fs.readFileSync(path.join(dir, name), 'utf8')).join('\n'));
fs.appendFileSync(path.join(media, 'studio.css'), '\n' + fs.readFileSync(path.join(dir, 'canvas.css'), 'utf8'));
for (const name of ['LICENSE', 'THIRD-PARTY-NOTICES.md']) fs.copyFileSync(path.join(root, name), path.join(dir, name));
execFileSync('dotnet', ['publish', path.join(root, 'src/RptStudio.EditorHost'), '-c', 'Release',
  '--self-contained', 'false', '-p:UseAppHost=false', '-p:DebugType=None', '-o', path.join(dir, 'engine')], {stdio: 'inherit'});
fs.copyFileSync(path.join(root, 'src/RptStudio.Formulas/THIRD-PARTY-LICENSES.txt'), path.join(dir, 'engine/THIRD-PARTY-LICENSES.txt'));
fs.copyFileSync(path.join(root, 'src/RptStudio.Printing/PRINTING-LICENSES.txt'), path.join(dir, 'engine/PRINTING-LICENSES.txt'));
