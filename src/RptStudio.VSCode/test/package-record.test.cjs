const test = require('node:test');
const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const {execFileSync, spawnSync} = require('node:child_process');

// Small packages with the same structure as the real ones: a VS Code package with loose engine files, and a Visual
// Studio package whose engine is a .NET single-file program. The workflows run the same script on the real packages.
const script = path.resolve(__dirname, '../../../tools/check-package.cjs');
const {checkRun, checkRecord, checkVersions} = require('../../../tools/release-pair.cjs');
const parser = '1'.repeat(40);
const other = 'f'.repeat(40);
const formulas = Buffer.from('\0asm formulas'), savedRows = Buffer.from('\0asm saved rows');
const wide = text => Buffer.from(text, 'utf16le');
const assembly = (version, ...extra) => Buffer.concat([Buffer.from('MZ'), wide('ProductVersion\0\0' + version + '\0'), ...extra]);
const manifest = (version, id = 'io7.RptStudio', publisher = 'io7') => `<PackageManifest><Metadata><Identity Id="${id}" Version="${version}" Publisher="${publisher}" /></Metadata></PackageManifest>`;
// The design page holds a pattern and a web address that look like paths.
const page = {'index.html': '<main>', 'studio.js': String.raw`const time = /^\d\d:\d\d:\d\d$/, page = 'https://example.com/home/page';`, 'studio.css': 'main {}', 'host.js': 'host();'};
const notices = '# Notices\n\n| Editor | Version | NuGet packages |\n| --- | --- | --- |\n| Both | 1.2.3 | `Alpha`, `Alpha.Text` |\n| VS Code | 1.2.3 | `Alpha.Linux` |\n';
const sources = {
  'LICENSE': 'MIT\n', 'THIRD-PARTY-NOTICES.md': notices, 'global.json': '{"sdk":{"version":"10.0.301"}}', '.gitignore': 'artifacts/\n',
  'src/RptStudio.Formulas/engine.wasm': formulas, 'src/RptStudio.Formulas/THIRD-PARTY-LICENSES.txt': 'crates\n',
  'src/RptStudio.SavedRows/reader.wasm': savedRows, 'src/RptStudio.Printing/PRINTING-LICENSES.txt': 'printing\n',
  'src/RptStudio.VSCode/package.json': '{"name":"rptstudio","publisher":"io7","version":"0.3.9"}', 'src/RptStudio.VSCode/extension.js': 'run();\n',
  'src/RptStudio.VSCode/README.md': 'Read [the guide](https://example.com/guide).\n', 'src/RptStudio.VSCode/document.js': 'open();\n', 'src/RptStudio.VSCode/webview.js': 'host();', 'src/RptStudio.VSCode/.vscodeignore': '**\n!package.json\n!extension.js\n!document.js\n!media/**\n',
  // Like the real script: with a folder as argument it writes only the files of the design page.
  'src/RptStudio.VSCode/scripts/build.cjs': `for (const [name, content] of Object.entries(${JSON.stringify(page)})) require('node:fs').writeFileSync(require('node:path').join(process.argv[2], name), content);`,
  'src/RptStudio.VSCode/package-lock.json': '{"version":"0.3.9","packages":{"":{"version":"0.3.9"}}}',
  'src/RptStudio.VisualStudio/source.extension.vsixmanifest': manifest('0.3.9')
};
const git = (root, ...args) => execFileSync('git', ['-c', 'user.name=Test', '-c', 'user.email=test@example.com', '-c', 'core.autocrlf=false', ...args], {cwd: root, encoding: 'utf8'}).trim();

function checkout(t, change = {}) {
  // The real path: on Windows and macOS the temporary folder can be a short name or a link.
  const root = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), 'rptstudio-package-')));
  t.after(() => fs.rmSync(root, {recursive: true, force: true, maxRetries: 5}));
  for (const [name, content] of Object.entries({...sources, ...change})) {
    fs.mkdirSync(path.dirname(path.join(root, name)), {recursive: true});
    fs.writeFileSync(path.join(root, name), content);
  }
  for (const folder of ['vendor/majorsilence.crystal', 'artifacts']) fs.mkdirSync(path.join(root, folder), {recursive: true});
  git(root, 'init', '--quiet');
  git(root, 'add', '.');
  git(root, 'update-index', '--add', '--cacheinfo', `160000,${parser},vendor/majorsilence.crystal`);
  git(root, 'commit', '--quiet', '-m', 'Test');
  return {root, commit: git(root, 'rev-parse', 'HEAD')};
}

function dependencies(editor) {
  const target = {
    'RptStudio.EditorHost/1.0.0': {runtime: {'RptStudio.EditorHost.dll': {}}},
    'Alpha/1.2.3': {runtime: {'lib/net10.0/Alpha.dll': {}}, resources: {'lib/net10.0/es/Alpha.resources.dll': {locale: 'es'}}},
    'Alpha.Text/1.2.3': {dependencies: {Alpha: '1.2.3'}},
    'RptStudio.Core/1.0.0': {runtime: {'RptStudio.Core.dll': {}}},
    'RptStudio.Printing/1.0.0': {runtime: {'RptStudio.Printing.dll': {}}},
    'Majorsilence.Crystal.Parser/0.5.0': {runtime: {'Majorsilence.Crystal.Parser.dll': {}}}
  };
  if (editor === 'code') target['Alpha.Linux/1.2.3'] = {runtimeTargets: Object.fromEntries(
    // The list names platforms that the package leaves out, and debug files.
    ['linux-x64/native/libalpha.so', 'linux-riscv64/native/libalpha.so', 'win-x64/native/libalpha.pdb'].map(name => ['runtimes/' + name, {rid: name.split('/')[0], assetType: 'native'}]))};
  const libraries = Object.fromEntries(Object.keys(target).map(name => [name, {type: name.startsWith('Alpha') ? 'package' : 'project'}]));
  return {runtimeTarget: {name: 'net10'}, targets: {net10: target}, libraries};
}

function engineFiles(commit, editor) {
  const files = {
    'RptStudio.EditorHost.dll': assembly('1.0.0+' + commit),
    'RptStudio.EditorHost.runtimeconfig.json': '{"runtimeOptions":{"framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}',
    'RptStudio.EditorHost.deps.json': dependencies(editor),
    'RptStudio.Core.dll': assembly('1.0.0+' + commit, formulas),
    'RptStudio.Printing.dll': assembly('1.0.0+' + commit, savedRows),
    'Majorsilence.Crystal.Parser.dll': assembly('0.5.0+' + commit),
    // A library keeps the build path of its own author.
    'Alpha.dll': assembly('1.2.3+' + other, Buffer.from('/home/runner/work/Alpha/Alpha/obj/Alpha.pdb')),
    'es/Alpha.resources.dll': assembly('1.2.3')
  };
  if (editor === 'code') files['runtimes/linux-x64/native/libalpha.so'] = 'ELF';
  return files;
}
const bytes = value => Buffer.isBuffer(value) ? value : Buffer.from(typeof value === 'string' ? value : JSON.stringify(value));

// The layout of a .NET single-file program: the files, then a header that lists them. The marker in the host points to the header.
function singleFile(files) {
  const long = value => { const b = Buffer.alloc(8); b.writeBigInt64LE(BigInt(value)); return b; };
  const int = value => { const b = Buffer.alloc(4); b.writeUInt32LE(value); return b; };
  const text = value => Buffer.concat([Buffer.from([value.length]), Buffer.from(value)]);
  const marker = Buffer.from('8b1202b96a612038727b930214d7a03213f5b9e6efae3318ee3b2dce24b36aae', 'hex');
  const parts = [Buffer.from('MZ host '), long(0), marker];
  let offset = 8 + 8 + marker.length;
  const entries = [];
  for (const [name, value] of Object.entries(files)) {
    const data = bytes(value);
    entries.push(Buffer.concat([long(offset), long(data.length), long(0), Buffer.from([1]), text(name)]));
    parts.push(data);
    offset += data.length;
  }
  parts[1] = long(offset);
  return Buffer.concat([...parts, int(6), int(0), int(entries.length), text('bundle'), long(0), long(0), long(0), long(0), long(0), ...entries]);
}

function codePackage(commit, change = () => {}) {
  const engine = engineFiles(commit, 'code');
  const files = {
    '[Content_Types].xml': '<Types />', 'extension.vsixmanifest': manifest('0.3.9', 'rptstudio'),
    'extension/package.json': sources['src/RptStudio.VSCode/package.json'], 'extension/extension.js': 'run();\n', 'extension/document.js': 'open();\n', 'extension/readme.md': 'Read [the guide](https://example.com/guide).\n',
    'extension/LICENSE.txt': 'MIT\n', 'extension/THIRD-PARTY-NOTICES.md': notices,
    ...Object.fromEntries(Object.entries(page).map(([name, content]) => ['extension/media/' + name, content])),
    'extension/engine/THIRD-PARTY-LICENSES.txt': 'crates\n', 'extension/engine/PRINTING-LICENSES.txt': 'printing\n', 'extension/engine/ODBC-NOTICES.txt': 'odbc\n'
  };
  change(files, engine);
  for (const [name, value] of Object.entries(engine)) files['extension/engine/' + name] = value;
  return files;
}

function studioPackage(commit, change = () => {}) {
  const engine = engineFiles(commit, 'studio');
  const files = {
    '[Content_Types].xml': '<Types />', 'extension.vsixmanifest': manifest('0.3.9'), 'manifest.json': '{"version":"0.3.9"}',
    'catalog.json': '{"packages":[{"version":"0.3.9"},{"version":"0.3.9"}]}', 'RptStudio.VisualStudio.dll': assembly('1.0.0+' + commit),
    'RptStudio.VisualStudio.pkgdef': wide('package'), 'LICENSE.txt': 'MIT\r\n', 'THIRD-PARTY-NOTICES.md': notices.replaceAll('\n', '\r\n'),
    'Engine/THIRD-PARTY-LICENSES.txt': 'crates\n', 'Engine/PRINTING-LICENSES.txt': 'printing\n', 'Engine/ODBC-NOTICES.txt': 'odbc\n'
  };
  change(files, engine);
  files['Engine/RptStudio.EditorHost.exe'] = singleFile(engine);
  return files;
}

function zip(files) {
  const local = [], central = [];
  let offset = 0;
  for (const [name, value] of Object.entries(files)) {
    const data = bytes(value), title = Buffer.from(name), head = Buffer.alloc(30), entry = Buffer.alloc(46);
    head.writeUInt32LE(0x04034b50, 0); head.writeUInt32LE(data.length, 18); head.writeUInt32LE(data.length, 22); head.writeUInt16LE(title.length, 26);
    entry.writeUInt32LE(0x02014b50, 0); entry.writeUInt32LE(data.length, 20); entry.writeUInt32LE(data.length, 24); entry.writeUInt16LE(title.length, 28); entry.writeUInt32LE(offset, 42);
    local.push(head, title, data); central.push(entry, title);
    offset += 30 + title.length + data.length;
  }
  const directory = Buffer.concat(central), end = Buffer.alloc(22);
  end.writeUInt32LE(0x06054b50, 0); end.writeUInt16LE(Object.keys(files).length, 8); end.writeUInt16LE(Object.keys(files).length, 10);
  end.writeUInt32LE(directory.length, 12); end.writeUInt32LE(offset, 16);
  return Buffer.concat([...local, directory, end]);
}

const code = 'artifacts/rptstudio-vscode.vsix', studio = 'artifacts/RptStudio.vsix';
function check(root, packages, env = {}) {
  for (const [name, files] of Object.entries(packages)) fs.writeFileSync(path.join(root, name), zip(files));
  const clean = Object.fromEntries(Object.entries(process.env).filter(([name]) => !name.startsWith('GITHUB_')));
  const result = spawnSync(process.execPath, [script, '--source', root, ...Object.keys(packages).map(name => path.join(root, name))], {encoding: 'utf8', env: {...clean, ...env}});
  const record = name => { try { return JSON.parse(fs.readFileSync(path.join(root, name + '.record.json'), 'utf8')); } catch (error) { if (error.code === 'ENOENT') return undefined; throw error; } };
  return {exit: result.status, output: result.stdout + result.stderr, record};
}

test('records what both packages of a commit contain', t => {
  const {root, commit} = checkout(t);
  const result = check(root, {[code]: codePackage(commit), [studio]: studioPackage(commit)});
  assert.equal(result.exit, 0, result.output);
  for (const [name, editor, packages] of [[code, 'VS Code', ['Alpha', 'Alpha.Linux', 'Alpha.Text']], [studio, 'Visual Studio', ['Alpha', 'Alpha.Text']]]) {
    const record = result.record(name), file = fs.readFileSync(path.join(root, name));
    assert.equal(record.package, path.basename(name));
    assert.equal(record.editor, editor);
    assert.equal(record.version, '0.3.9');
    assert.equal(record.commit, commit);
    assert.equal(record.build, null);
    assert.equal(record.size, file.length);
    assert.equal(record.sha256, crypto.createHash('sha256').update(file).digest('hex'));
    assert.deepEqual(record.dependencies, packages.map(dependency => ({name: dependency, version: '1.2.3'})));
    assert.equal(record.engine.parser, parser);
    assert.equal(record.engine.runtime, 'Microsoft.NETCore.App 10.0.0');
    assert.equal(record.engine.sdk, '10.0.301');
    assert.equal(record.engine.formulas, crypto.createHash('sha256').update(formulas).digest('hex'));
    assert.deepEqual(Object.keys(record.engine.assemblies), ['Majorsilence.Crystal.Parser.dll', 'RptStudio.Core.dll', 'RptStudio.EditorHost.dll', 'RptStudio.Printing.dll']);
    assert.ok(result.output.includes(record.sha256));
  }
});

test('names the GitHub run and the pull request, and says where the other package is', t => {
  const {root, commit} = checkout(t);
  const event = path.join(root, 'artifacts/event.json'), summary = path.join(root, 'artifacts/summary.md');
  fs.writeFileSync(event, JSON.stringify({pull_request: {number: 7, head: {sha: other}}}));
  const env = {GITHUB_ACTIONS: 'true', GITHUB_SERVER_URL: 'https://github.com', GITHUB_REPOSITORY: 'io7/RptStudio', GITHUB_RUN_ID: '55', GITHUB_RUN_NUMBER: '9',
    GITHUB_RUN_ATTEMPT: '2', GITHUB_WORKFLOW: 'VS Code editor', GITHUB_EVENT_NAME: 'pull_request', GITHUB_EVENT_PATH: event, GITHUB_STEP_SUMMARY: summary};
  const first = check(root, {[code]: codePackage(commit)}, env);
  assert.equal(first.exit, 0, first.output);
  assert.deepEqual(first.record(code).build, {workflow: 'VS Code editor', run: 9, attempt: 2, url: 'https://github.com/io7/RptStudio/actions/runs/55',
    pullRequest: {number: 7, head: other}});
  const text = fs.readFileSync(summary, 'utf8');
  for (const part of ['0.3.9', commit, first.record(code).sha256, 'Visual Studio editor', 'https://github.com/io7/RptStudio/pull/7/checks']) assert.ok(text.includes(part), part);

  fs.writeFileSync(event, '{}');
  const pushed = check(root, {[studio]: studioPackage(commit)}, {...env, GITHUB_EVENT_NAME: 'push', GITHUB_WORKFLOW: 'Visual Studio editor'});
  assert.equal(pushed.record(studio).build.pullRequest, null);
  assert.ok(fs.readFileSync(summary, 'utf8').includes(`https://github.com/io7/RptStudio/commit/${commit}/checks`));
});

// Each case changes one thing in a package that passes. The check must fail, name it and leave no record.
function refuses(name, packageName, change, message) {
  test('refuses ' + name, t => {
    const {root, commit} = checkout(t);
    const build = packageName === code ? codePackage : studioPackage;
    assert.equal(check(root, {[packageName]: build(commit)}).exit, 0);
    const result = check(root, {[packageName]: build(commit, (files, engine) => change(files, engine, {root, commit}))});
    assert.equal(result.exit, 1, result.output);
    assert.match(result.output, message);
    assert.equal(result.record(packageName), undefined, 'the record of the earlier package is still there');
  });
}
for (const packageName of [code, studio]) {
  const editor = packageName === code ? 'VS Code' : 'Visual Studio';
  const license = packageName === code ? 'extension/LICENSE.txt' : 'LICENSE.txt';
  for (const name of ['RptStudio.Core.dll', 'RptStudio.Printing.dll', 'RptStudio.EditorHost.dll', 'Majorsilence.Crystal.Parser.dll'])
    refuses(`a ${name} from another commit in the ${editor} package`, packageName, (_, engine) => {
      engine[name] = Buffer.concat([assembly('1.0.0+' + other), formulas, savedRows]);
    }, new RegExp(name.replaceAll('.', '\\.') + '.*' + other));
  refuses(`an engine without a commit in the ${editor} package`, packageName, (_, engine) => { engine['RptStudio.Core.dll'] = assembly('1.0.0', formulas); }, /RptStudio\.Core\.dll.*no commit/);
  refuses(`an older formula interpreter in the ${editor} package`, packageName, (_, engine, {commit}) => { engine['RptStudio.Core.dll'] = assembly('1.0.0+' + commit, Buffer.from('old')); }, /RptStudio\.Core\.dll.*engine\.wasm/);
  refuses(`an older saved-row reader in the ${editor} package`, packageName, (_, engine, {commit}) => { engine['RptStudio.Printing.dll'] = assembly('1.0.0+' + commit); }, /RptStudio\.Printing\.dll.*reader\.wasm/);
  refuses(`a ${editor} package without the parser`, packageName, (_, engine) => { delete engine['Majorsilence.Crystal.Parser.dll']; }, /Majorsilence\.Crystal\.Parser\.dll.*missing/);
  refuses(`another version in the ${editor} package`, packageName, files => { files['extension.vsixmanifest'] = manifest('0.3.8'); }, /0\.3\.8.*0\.3\.9/);
  refuses(`another extension in the ${editor} package`, packageName, files => { files['extension.vsixmanifest'] = manifest('0.3.9', 'io7.Other'); }, /extension\.vsixmanifest.*io7\.Other/);
  refuses(`a ${editor} package without a library`, packageName, (_, engine) => { delete engine['Alpha.dll']; }, /Alpha\.dll is missing/);
  refuses(`a ${editor} package without a translation of a library`, packageName, (_, engine) => { delete engine['es/Alpha.resources.dll']; }, /es\/Alpha\.resources\.dll is missing/);
  refuses(`a build path in the engine settings of the ${editor} package`, packageName, (_, engine) => {
    engine['RptStudio.EditorHost.runtimeconfig.json'] = '{"runtimeOptions":{"framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"},"additionalProbingPaths":["/home/someone/.nuget/packages"]}}';
  }, /runtimeconfig\.json.*\/home\/someone/);
  refuses(`other ODBC notices in the ${editor} package`, packageName, (_, engine) => {
    engine['RptStudio.EditorHost.deps.json'].libraries['System.Data.Odbc/10.0.16'] = {type: 'package'};
  }, /ODBC-NOTICES\.txt.*System\.Data\.Odbc 10\.0\.16/);
  refuses(`a debug file in the ${editor} package`, packageName, (_, engine) => { engine['RptStudio.Core.pdb'] = 'BSJB'; }, /RptStudio\.Core\.pdb/);
  refuses(`a library that no dependency brings into the ${editor} package`, packageName, (_, engine) => { engine['Copied.dll'] = 'MZ'; }, /Copied\.dll/);
  refuses(`a dependency of the ${editor} package without a notice`, packageName, (_, engine) => {
    const deps = engine['RptStudio.EditorHost.deps.json'];
    deps.targets.net10['Beta/4.0.0'] = {runtime: {'lib/net10.0/Beta.dll': {}}};
    deps.libraries['Beta/4.0.0'] = {type: 'package'};
    engine['Beta.dll'] = 'MZ';
  }, /Beta 4\.0\.0.*THIRD-PARTY-NOTICES\.md/);
  refuses(`a notice for another version than the ${editor} package holds`, packageName, (_, engine) => {
    engine['RptStudio.EditorHost.deps.json'] = JSON.parse(JSON.stringify(engine['RptStudio.EditorHost.deps.json']).replaceAll('Alpha.Text/1.2.3', 'Alpha.Text/1.2.4'));
  }, /Alpha\.Text 1\.2\.3/);
  refuses(`a changed license in the ${editor} package`, packageName, files => { files[license] = 'Other\n'; }, /LICENSE/);
  refuses(`a ${editor} package without its license`, packageName, files => { delete files[license]; }, /LICENSE.*missing/);
  // In an assembly the byte before a string can be anything, also a letter: here the length of a string.
  for (const [encoding, encode] of [['8-bit', Buffer.from], ['UTF-16', wide]])
    refuses(`a build path in ${encoding} text in an assembly of the ${editor} package`, packageName, (_, engine, {commit}) => {
      engine['RptStudio.EditorHost.dll'] = Buffer.concat([assembly('1.0.0+' + commit), Buffer.from('A'), encode('C:\\Users\\someone\\RptStudio\\obj\\RptStudio.EditorHost.pdb\0')]);
    }, /RptStudio\.EditorHost\.dll.*C:\\Users\\someone/);
  refuses(`the path of the checkout in any file of the ${editor} package`, packageName, (_, engine, {root}) => { engine['Alpha.dll'] = Buffer.concat([engine['Alpha.dll'], wide(root + '/obj')]); }, /Alpha\.dll/);
}
refuses('an extension with the same full name from another publisher', studio, files => { files['extension.vsixmanifest'] = manifest('0.3.9', 'RptStudio', 'io7.io7'); }, /extension\.vsixmanifest installs/);
refuses('a debug file beside the Visual Studio engine', studio, files => { files['RptStudio.VisualStudio.pdb'] = 'BSJB'; }, /RptStudio\.VisualStudio\.pdb/);
refuses('a Visual Studio extension from another commit', studio, files => { files['RptStudio.VisualStudio.dll'] = assembly('1.0.0+' + other); }, new RegExp('RptStudio\\.VisualStudio\\.dll.*' + other));
refuses('a build path in the Visual Studio extension', studio, (files, _, {commit}) => {
  files['RptStudio.VisualStudio.dll'] = Buffer.concat([assembly('1.0.0+' + commit), Buffer.from('AD:\\a\\RptStudio\\RptStudio\\src\\RptStudio.VisualStudio.pdb\0')]);
}, /RptStudio\.VisualStudio\.dll.*D:\\a\\RptStudio/);
refuses('an extension script that differs from the source', code, files => { files['extension/extension.js'] = 'old();\n'; }, /extension\/extension\.js/);
refuses('a VS Code package without a script', code, files => { delete files['extension/document.js']; }, /extension\/document\.js is missing/);
refuses('a VS Code package without a library for one platform', code, (_, engine) => { delete engine['runtimes/linux-x64/native/libalpha.so']; }, /linux-x64\/native\/libalpha\.so is missing/);
refuses('the debug file of a library', code, (_, engine) => { engine['runtimes/win-x64/native/libalpha.pdb'] = 'BSJB'; }, /libalpha\.pdb/);
for (const name of Object.keys(page))
  refuses(`an older ${name} in the VS Code package`, code, files => { files['extension/media/' + name] = 'old'; }, new RegExp('extension/media/' + name.replace('.', '\\.') + ' differs'));
refuses('an older read-me in the VS Code package', code, files => { files['extension/readme.md'] = 'Read [the guide](https://example.com/old).\n'; }, /extension\/readme\.md differs/);
refuses('a test script in the VS Code package', code, files => { files['extension/test/desktop.cjs'] = ''; }, /extension\/test\/desktop\.cjs/);
for (const place of ['/home/someone/reports/a.rpt', String.raw`C:\\Users\\someone\\a.rpt`, 'C:/Users/someone/a.rpt'])
  refuses(`the private path ${place} in an extension script`, code, files => { files['extension/media/studio.js'] = `const report = '${place}';`; }, /studio\.js.*someone/);

test('refuses two editors with different versions in the source', t => {
  const {root, commit} = checkout(t, {'src/RptStudio.VisualStudio/source.extension.vsixmanifest': manifest('0.3.8')});
  const result = check(root, {[code]: codePackage(commit)});
  assert.equal(result.exit, 1, result.output);
  assert.match(result.output, /0\.3\.9.*0\.3\.8/);
});

test('refuses a checkout with changes that are not in the commit', t => {
  const {root, commit} = checkout(t);
  fs.writeFileSync(path.join(root, 'LICENSE'), 'MIT\n\n');
  const result = check(root, {[code]: codePackage(commit)});
  assert.equal(result.exit, 1, result.output);
  assert.match(result.output, /LICENSE/);
});

test('checks every package before it stops', t => {
  const {root, commit} = checkout(t);
  const result = check(root, {[code]: codePackage(other), [studio]: studioPackage(commit)});
  assert.equal(result.exit, 1, result.output);
  assert.equal(result.record(code), undefined);
  assert.equal(result.record(studio).commit, commit);
});

test('refuses a damaged package and a missing file', t => {
  const {root} = checkout(t);
  fs.writeFileSync(path.join(root, code), 'not a package');
  for (const name of [code, 'artifacts/none.vsix']) {
    const result = spawnSync(process.execPath, [script, '--source', root, path.join(root, name)], {encoding: 'utf8'});
    assert.equal(result.status, 1);
    assert.match(result.stderr, new RegExp(path.basename(name)));
  }
});

test('leaves no earlier record when the checkout cannot be read', t => {
  const {root, commit} = checkout(t);
  assert.equal(check(root, {[code]: codePackage(commit)}).exit, 0);
  fs.rmSync(path.join(root, 'src/RptStudio.VSCode/package-lock.json'));
  const result = check(root, {[code]: codePackage(commit)});
  assert.equal(result.exit, 1, result.output);
  assert.equal(result.record(code), undefined);
});

test('checks the next package when an earlier record cannot be removed', t => {
  const {root, commit} = checkout(t);
  assert.equal(check(root, {[studio]: studioPackage(commit)}).exit, 0);
  fs.mkdirSync(path.join(root, code + '.record.json'));
  const result = check(root, {[code]: codePackage(commit), [studio]: studioPackage(other)});
  assert.equal(result.exit, 1, result.output);
  assert.match(result.output, new RegExp('RptStudio\\.vsix: .*' + other));
  assert.equal(result.record(studio), undefined);
});

test('leaves no earlier record when a result cannot be written', t => {
  const {root, commit} = checkout(t);
  assert.equal(check(root, {[studio]: studioPackage(commit)}).exit, 0);
  const event = path.join(root, 'artifacts/event.json');
  fs.writeFileSync(event, '{}');
  // The summary is a folder, so the check stops after the first package.
  const result = check(root, {[code]: codePackage(commit), [studio]: studioPackage(other)}, {GITHUB_RUN_ID: '55', GITHUB_EVENT_PATH: event, GITHUB_STEP_SUMMARY: root});
  assert.equal(result.exit, 1, result.output);
  assert.equal(result.record(studio), undefined);
});

test('does not start the build of a commit from before this check', t => {
  // Such a build script ignores the folder and builds the whole package.
  const {root, commit} = checkout(t, {'src/RptStudio.VSCode/scripts/build.cjs': "require('node:fs').writeFileSync(require('node:path').join(__dirname, '../../../artifacts/built'), '');"});
  const result = check(root, {[code]: codePackage(commit)});
  assert.equal(result.exit, 1, result.output);
  assert.match(result.output, /build\.cjs/);
  assert.equal(fs.existsSync(path.join(root, 'artifacts/built')), false);
});

test('acceptance binds the package to its successful main push, workflow and SHA', t => {
  const {root, commit} = checkout(t);
  const {readSource, checkPackage} = require(script);
  const checked = checkPackage(path.basename(code), zip(codePackage(commit)), readSource(root));
  const url = 'https://github.com/io7/RptStudio/actions/runs/56', workflow = 'VS Code editor';
  const run = {url, workflowName:workflow, headSha:commit, databaseId:56, number:7, attempt:2,
    headBranch:'main', event:'push', conclusion:'success'};
  const build = {url, workflow, run:7, attempt:1, pullRequest:null};
  const record = {...checked.record, build};
  checkRun(run, commit, 'VS Code');
  checkRecord(record, checked, run);
  for (const change of [{event:'pull_request'}, {headBranch:'test'}, {conclusion:'failure'},
    {workflowName:'Visual Studio editor'}, {headSha:other}, {databaseId:57}])
    assert.throws(() => checkRun({...run, ...change}, commit, 'VS Code'));
  for (const change of [{commit:other}, {sha256:'changed'}, {version:'0.4.0'}, {editor:'Visual Studio'}])
    assert.throws(() => checkRecord({...record, ...change}, checked, run));
  for (const change of [{url:url + '1'}, {run:8}, {attempt:3}, {pullRequest:{number:123}}])
    assert.throws(() => checkRecord({...record, build:{...build, ...change}}, checked, run));
  assert.throws(() => checkRecord(record, {...checked, problems:['Wrong assembly']}, run));
});

test('a rollback requires an earlier version, including across digit and minor boundaries', () => {
  checkVersions('0.3.99', '0.3.100');
  checkVersions('0.3.300', '0.4.0');
  checkVersions('0.9.9', '1.0.0');
  for (const invalid of ['0.3.300','0.4.0','0.3.301','0.3','0.3.1-dev'])
    assert.throws(() => checkVersions(invalid, '0.3.300'));
});
