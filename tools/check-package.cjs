// Checks installation packages against the commit that is checked out, and writes a record beside each package that passes.
// Usage: node tools/check-package.cjs [--source <checkout>] <package.vsix>...
const {createHash} = require('node:crypto');
const {execFileSync} = require('node:child_process');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const zlib = require('node:zlib');

const OWN = ['Majorsilence.Crystal.Parser.dll', 'RptStudio.Core.dll', 'RptStudio.EditorHost.dll', 'RptStudio.Printing.dll'];
const CODE = 'src/RptStudio.VSCode/', MANIFEST = 'src/RptStudio.VisualStudio/source.extension.vsixmanifest', NOTICES = 'THIRD-PARTY-NOTICES.md';
// WebAssembly modules that a build embeds in an assembly.
const EMBEDDED = {'RptStudio.Core.dll': 'src/RptStudio.Formulas/engine.wasm', 'RptStudio.Printing.dll': 'src/RptStudio.SavedRows/reader.wasm'};
const ENGINE_TEXTS = {'THIRD-PARTY-LICENSES.txt': 'src/RptStudio.Formulas/THIRD-PARTY-LICENSES.txt', 'PRINTING-LICENSES.txt': 'src/RptStudio.Printing/PRINTING-LICENSES.txt'};
// The notices of System.Data.Odbc come from its NuGet package. Calculate this value again when its version changes.
const ODBC_NOTICES = {'10.0.16': '3f444ebe8821cd7f1ed6c574ac29fff8c5b13424da97f9b72894812b5c390d46'};
// The platforms that src/RptStudio.VSCode/scripts/build.cjs keeps in the VS Code package.
const PLATFORMS = ['unix', 'linux', 'linux-x64', 'linux-arm64', 'osx', 'osx-x64', 'osx-arm64', 'win', 'win-x64', 'win-arm64'];
const EDITORS = {
  'VS Code': {
    engine: 'extension/engine/', workflow: 'VS Code editor', artifact: 'RptStudio-VSCode',
    copies: {'extension/package.json': CODE + 'package.json', 'extension/readme.md': CODE + 'README.md', 'extension/LICENSE.txt': 'LICENSE', ['extension/' + NOTICES]: NOTICES},
    generated: ['[Content_Types].xml', 'extension.vsixmanifest']
  },
  'Visual Studio': {
    engine: 'Engine/', workflow: 'Visual Studio editor', artifact: 'RptStudio-VisualStudio-x64',
    copies: {'LICENSE.txt': 'LICENSE', [NOTICES]: NOTICES},
    generated: ['[Content_Types].xml', 'extension.vsixmanifest', 'manifest.json', 'catalog.json', 'RptStudio.VisualStudio.dll', 'RptStudio.VisualStudio.pkgdef']
  }
};
const hash = data => createHash('sha256').update(data).digest('hex');
const json = data => JSON.parse(data.toString('utf8').replace(/^\uFEFF/, ''));
const text = data => data.toString('utf8').replaceAll('\r\n', '\n');
const byName = (a, b) => a < b ? -1 : a > b ? 1 : 0;

function readZip(data) {
  const end = data.lastIndexOf(Buffer.from('PK\x05\x06', 'latin1'));
  if (end < 0) throw new Error('This is not a VSIX package.');
  const files = new Map();
  let at = data.readUInt32LE(end + 16);
  for (let left = data.readUInt16LE(end + 10); left > 0; left--) {
    if (data.readUInt32LE(at) !== 0x02014b50) throw new Error('The package has a damaged file list.');
    const method = data.readUInt16LE(at + 10), size = data.readUInt32LE(at + 20), nameLength = data.readUInt16LE(at + 28), local = data.readUInt32LE(at + 42);
    const name = data.toString('utf8', at + 46, at + 46 + nameLength).replaceAll('\\', '/');
    const start = local + 30 + data.readUInt16LE(local + 26) + data.readUInt16LE(local + 28);
    const content = data.subarray(start, start + size);
    if (method !== 0 && method !== 8) throw new Error(`${name} uses an unknown compression method.`);
    if (files.has(name)) throw new Error(`${name} is in the package twice.`);
    files.set(name, method ? zlib.inflateRawSync(content) : content);
    at += 46 + nameLength + data.readUInt16LE(at + 30) + data.readUInt16LE(at + 32);
  }
  return files;
}

// The Visual Studio package holds the engine as one .NET program. The host has a marker, and the eight bytes before the
// marker give the position of the file list. https://github.com/dotnet/designs/blob/main/accepted/2020/single-file/bundler.md
function readSingleFile(program) {
  const marker = program.indexOf(Buffer.from('8b1202b96a612038727b930214d7a03213f5b9e6efae3318ee3b2dce24b36aae', 'hex'));
  if (marker < 0) throw new Error('The report engine is not a .NET single-file program.');
  let at = Number(program.readBigInt64LE(marker - 8));
  const int32 = () => { at += 4; return program.readUInt32LE(at - 4); };
  const int64 = () => { at += 8; return Number(program.readBigInt64LE(at - 8)); };
  const string = () => {
    let length = 0, shift = 0, next;
    do { next = program[at++]; length |= (next & 127) << shift; shift += 7; } while (next & 128);
    at += length;
    return program.toString('utf8', at - length, at);
  };
  const major = int32();
  int32();
  const count = int32();
  if (major !== 6) throw new Error(`The report engine uses single-file format ${major}, this check reads format 6.`);
  string();
  at += 5 * 8; // Positions and sizes of the two JSON files, and flags. The file list has both files too.
  const files = new Map();
  for (let left = count; left > 0; left--) {
    const offset = int64(), size = int64(), packed = int64();
    at++; // File type.
    const name = string().replaceAll('\\', '/');
    if (packed) throw new Error(`${name} is compressed inside the report engine.`);
    files.set(name, program.subarray(offset, offset + size));
  }
  return files;
}

const identity = (data, name) => data.toString('utf8').match(/<Identity\b[^>]*>/)?.[0].match(new RegExp(`\\b${name}="([^"]+)"`))?.[1];
// Windows file information in an assembly: the key, padding and the value, all in UTF-16.
const productVersion = data => data.toString('latin1').match(/P\0r\0o\0d\0u\0c\0t\0V\0e\0r\0s\0i\0o\0n\0(?:\0\0)+((?:[\x20-\x7e]\0)+)/)?.[1].replaceAll('\0', '');
// A build path tells where someone built the file: a drive with folders, or a folder below a home or temporary folder.
// A pattern such as \d:\d\d and a web address are no build paths. Assemblies hold 8-bit and UTF-16 text.
const PATH = /(?<!\\)[A-Za-z]:(?:\\\\?|\/)(?:[\w .~-]+(?:\\\\?|\/))+[\w.-]*|(?<!:\/\/[\w./-]*)\/(?:home|Users|root|nas|tmp|private|var\/tmp)\/[\w.-]+(?:\/[\w.-]+)*/;
function buildPath(data) {
  const narrow = data.toString('latin1');
  const wide = (narrow.match(/(?:[\x20-\x7e]\0){4,}/g) ?? []).map(run => run.replaceAll('\0', '')).join('\n');
  return (narrow.match(PATH) ?? wide.match(PATH))?.[0];
}

function readSource(root) {
  const git = (...args) => execFileSync('git', args, {cwd: root, encoding: 'utf8'}).trimEnd();
  const read = name => fs.readFileSync(path.join(root, name));
  const problems = [];
  const lock = json(read(CODE + 'package-lock.json')), extension = json(read(CODE + 'package.json')), manifest = read(MANIFEST);
  const versions = {'package.json': extension.version, 'package-lock.json': lock.version, 'package-lock.json packages': lock.packages[''].version,
    'source.extension.vsixmanifest': identity(manifest, 'Version')};
  const version = versions['package.json'];
  if (Object.values(versions).some(value => value !== version)) problems.push('The source has different versions: ' + Object.entries(versions).map(([name, value]) => name + ' ' + value).join(', ') + '.');
  const changed = git('status', '--porcelain', '--untracked-files=no', '--ignore-submodules=untracked');
  if (changed) problems.push('The checkout has changes that are not in the commit: ' + changed.split('\n').map(line => line.slice(3)).join(', ') + '.');
  return {root, read, version, problems, commit: git('rev-parse', 'HEAD'), parser: git('rev-parse', 'HEAD:vendor/majorsilence.crystal'),
    sdk: json(read('global.json')).sdk.version, notices: text(read(NOTICES)),
    ids: {'VS Code': `${extension.name} from ${extension.publisher}`, 'Visual Studio': `${identity(manifest, 'Id')} from ${identity(manifest, 'Publisher')}`}};
}

// The design page of the VS Code editor. The build puts it together from several files, so the same script writes it again.
function designPage(source) {
  const script = CODE + 'scripts/build.cjs';
  if (!source.read(script).includes('process.argv[2]')) throw new Error(`${script} of this commit cannot write the design page alone. The commit is older than this check.`);
  const folder = fs.mkdtempSync(path.join(os.tmpdir(), 'rptstudio-page-'));
  try {
    execFileSync(process.execPath, [path.join(source.root, script), folder], {stdio: ['ignore', 'ignore', 'inherit']});
    return fs.readdirSync(folder).map(name => ['extension/media/' + name, text(fs.readFileSync(path.join(folder, name)))]);
  } finally { fs.rmSync(folder, {recursive: true, force: true}); }
}

function noticedPackages(notices, editor) {
  const table = notices.split('| Editor | Version | NuGet packages |\n')[1]?.split('\n\n')[0] ?? '';
  return table.split('\n').map(line => line.split('|').map(cell => cell.trim())).filter(cells => cells[1] === 'Both' || cells[1] === editor)
    .flatMap(cells => [...cells[3].matchAll(/`([^`]+)`/g)].map(match => match[1] + ' ' + cells[2]));
}

// The files that the libraries in RptStudio.EditorHost.deps.json bring into the engine folder. The list also names debug files.
function dependencyFiles(deps) {
  const files = new Set();
  for (const library of Object.values(deps.targets[deps.runtimeTarget.name])) {
    for (const name of [...Object.keys(library.runtime ?? {}), ...Object.keys(library.native ?? {})]) files.add(path.posix.basename(name));
    for (const name of Object.keys(library.runtimeTargets ?? {})) files.add(name);
    for (const [name, {locale}] of Object.entries(library.resources ?? {})) files.add(locale + '/' + path.posix.basename(name));
  }
  return new Set([...files].filter(name => !name.endsWith('.pdb')));
}

function checkPackage(name, data, source) {
  const files = readZip(data);
  const editor = files.has('extension/package.json') ? 'VS Code' : files.has('Engine/RptStudio.EditorHost.exe') ? 'Visual Studio' : undefined;
  if (!editor) throw new Error('This is not an RptStudio package.');
  const {engine: folder, copies, generated} = EDITORS[editor];
  const problems = [...source.problems];

  // The engine: loose files in the VS Code package, one program in the Visual Studio package.
  const known = new Set([...generated, folder + 'ODBC-NOTICES.txt']);
  let engine = new Map();
  if (editor === 'Visual Studio') {
    known.add(folder + 'RptStudio.EditorHost.exe');
    engine = readSingleFile(files.get(folder + 'RptStudio.EditorHost.exe'));
  } else for (const [file, content] of files) if (file.startsWith(folder) && !file.endsWith('.txt')) { engine.set(file.slice(folder.length), content); known.add(file); }

  // Texts and scripts that are copies of a file in the source.
  const same = {...copies};
  for (const [file, origin] of Object.entries(ENGINE_TEXTS)) same[folder + file] = origin;
  if (editor === 'VS Code') {
    for (const [, script] of source.read(CODE + '.vscodeignore').toString().matchAll(/^!([\w-]+\.js)\r?$/gm)) same['extension/' + script] = CODE + script;
    for (const [file, content] of designPage(source)) {
      known.add(file);
      if (files.has(file) && text(files.get(file)) !== content) problems.push(`${file} differs from the page that this commit builds.`);
    }
  }
  for (const [file, origin] of Object.entries(same)) {
    known.add(file);
    if (files.has(file) && text(files.get(file)) !== text(source.read(origin))) problems.push(`${file} differs from ${origin} in this commit.`);
  }
  for (const file of known) if (!files.has(file)) problems.push(`${file} is missing from the package.`);
  for (const file of files.keys()) if (!known.has(file)) problems.push(`${file} does not belong in the package.`);

  // Identity and version.
  const versions = {}, installed = files.get('extension.vsixmanifest');
  if (installed) {
    versions['extension.vsixmanifest'] = [identity(installed, 'Version')];
    const id = `${identity(installed, 'Id')} from ${identity(installed, 'Publisher')}`;
    if (id !== source.ids[editor]) problems.push(`extension.vsixmanifest installs ${id}, this commit has ${source.ids[editor]}.`);
  }
  if (files.has('manifest.json')) versions['manifest.json'] = [json(files.get('manifest.json')).version];
  if (files.has('catalog.json')) versions['catalog.json'] = json(files.get('catalog.json')).packages.map(entry => entry.version);
  for (const [file, found] of Object.entries(versions)) for (const value of new Set(found))
    if (value !== source.version) problems.push(`${file} has version ${value}, this commit has ${source.version}.`);

  // Our own assemblies carry the commit that they were built from. The .NET SDK writes it.
  const own = new Map(OWN.map(file => [file, engine.get(file)]));
  if (editor === 'Visual Studio') own.set('RptStudio.VisualStudio.dll', files.get('RptStudio.VisualStudio.dll'));
  for (const [file, content] of own) {
    if (!content) { problems.push(`${file} is missing.`); continue; }
    const commit = productVersion(content)?.split('+')[1];
    if (!commit) problems.push(`${file} names no commit that it was built from.`);
    else if (commit !== source.commit) problems.push(`${file} was built from ${commit}, this commit is ${source.commit}.`);
    if (EMBEDDED[file] && !content.includes(source.read(EMBEDDED[file]))) problems.push(`${file} does not hold ${EMBEDDED[file]} of this commit.`);
  }

  // Libraries: each file comes from a dependency, and each dependency has its notice.
  const depsFile = 'RptStudio.EditorHost.deps.json', runtimeFile = 'RptStudio.EditorHost.runtimeconfig.json';
  for (const file of [depsFile, runtimeFile]) if (!engine.has(file)) throw new Error(`${file} is missing from the report engine.`);
  const deps = json(engine.get(depsFile)), expected = dependencyFiles(deps).add(depsFile).add(runtimeFile);
  for (const file of engine.keys()) if (!expected.has(file)) problems.push(`${file} is in the report engine, but no dependency brings it.`);
  for (const file of expected) {
    const platform = file.match(/^runtimes\/([^/]+)\//)?.[1];
    if (!engine.has(file) && !own.has(file) && (!platform || PLATFORMS.includes(platform))) problems.push(`${file} is missing from the report engine.`);
  }
  const dependencies = Object.entries(deps.libraries).filter(([, library]) => library.type === 'package').map(([key]) => key.split('/')).sort(([a], [b]) => byName(a, b));
  const odbc = dependencies.find(([dependency]) => dependency === 'System.Data.Odbc')?.[1], odbcNotices = files.get(folder + 'ODBC-NOTICES.txt');
  if (odbc && odbcNotices && hash(text(odbcNotices)) !== ODBC_NOTICES[odbc]) problems.push(`${folder}ODBC-NOTICES.txt is not the file of System.Data.Odbc ${odbc}.`);
  const shipped = dependencies.map(parts => parts.join(' ')), noticed = noticedPackages(source.notices, editor);
  for (const item of shipped) if (!noticed.includes(item)) problems.push(`${item} is in the package, but not in the NuGet table of ${NOTICES}.`);
  for (const item of noticed) if (!shipped.includes(item)) problems.push(`${NOTICES} lists ${item} for ${editor}, but the package does not hold it.`);

  // Paths of the machine that built the package. Libraries keep the paths of their own authors.
  const roots = [source.root, source.root.replaceAll('\\', '/')].flatMap(root => [Buffer.from(root), Buffer.from(root, 'utf16le')]);
  const everything = new Map([...files, ...(editor === 'Visual Studio' ? engine : [])]);
  for (const [file, content] of everything) if (roots.some(root => content.includes(root))) problems.push(`${file} holds the path of this checkout, ${source.root}.`);
  const ours = [...own, ...[depsFile, runtimeFile].map(file => [file, engine.get(file)])].filter(([, content]) => content);
  for (const [file, content] of files) {
    const script = file.startsWith('extension/') && !file.startsWith(folder) && !file.endsWith('.md');
    if (script || /^[^/]+\.(?:json|pkgdef|vsixmanifest)$/.test(file)) ours.push([file, content]);
  }
  for (const [file, content] of ours) {
    const found = buildPath(content);
    if (found) problems.push(`${file} holds a build path, ${found}.`);
  }

  const {framework} = json(engine.get(runtimeFile)).runtimeOptions;
  return {problems, record: {
    package: name, editor, version: source.version, commit: source.commit, build: build(), size: data.length, sha256: hash(data),
    engine: {runtime: framework.name + ' ' + framework.version, sdk: source.sdk, parser: source.parser, formulas: hash(source.read(EMBEDDED['RptStudio.Core.dll'])),
      savedRows: hash(source.read(EMBEDDED['RptStudio.Printing.dll'])), assemblies: Object.fromEntries(OWN.filter(file => engine.has(file)).map(file => [file, hash(engine.get(file))]))},
    dependencies: dependencies.map(([dependency, version]) => ({name: dependency, version}))
  }};
}

function build() {
  const env = process.env;
  if (!env.GITHUB_RUN_ID) return null;
  const pull = json(fs.readFileSync(env.GITHUB_EVENT_PATH)).pull_request;
  return {workflow: env.GITHUB_WORKFLOW, run: Number(env.GITHUB_RUN_NUMBER), attempt: Number(env.GITHUB_RUN_ATTEMPT),
    url: `${env.GITHUB_SERVER_URL}/${env.GITHUB_REPOSITORY}/actions/runs/${env.GITHUB_RUN_ID}`, pullRequest: pull ? {number: pull.number, head: pull.head.sha} : null};
}

function summary(record) {
  const repository = `${process.env.GITHUB_SERVER_URL}/${process.env.GITHUB_REPOSITORY}`, pull = record.build.pullRequest;
  const [otherName, other] = Object.entries(EDITORS).find(([editor]) => editor !== record.editor);
  const checks = pull ? `${repository}/pull/${pull.number}/checks` : `${repository}/commit/${record.commit}/checks`;
  return [`### ${record.editor} package ${record.version}`, '', '| | |', '| --- | --- |', `| Artifact | ${EDITORS[record.editor].artifact} |`, `| File | ${record.package} |`,
    `| Commit | ${record.commit} |`, ...(pull ? [`| Pull request | #${pull.number}, ${pull.head} |`] : []), `| SHA-256 | \`${record.sha256}\` |`, '',
    `The ${otherName} package of the same commit is the artifact ${other.artifact} in the run **${other.workflow}**. See [all checks](${checks}).`, ''].join('\n') + '\n';
}

function main(args) {
  const at = args.indexOf('--source');
  const root = at < 0 ? path.resolve(__dirname, '..') : path.resolve(args.splice(at, 2)[1]);
  if (!args.length) throw new Error('Usage: node tools/check-package.cjs [--source <checkout>] <package.vsix>...');
  // Earlier records go first, so that none is left when the check stops.
  const locked = new Map();
  for (const file of args) try { fs.rmSync(file + '.record.json', {force: true}); } catch (error) { locked.set(file, error); }
  const source = readSource(root);
  let failed = false;
  for (const file of args) {
    const name = path.basename(file), target = file + '.record.json';
    let result;
    try {
      if (locked.has(file)) throw locked.get(file);
      result = checkPackage(name, fs.readFileSync(file), source);
    } catch (error) { result = {problems: [error.message]}; }
    if (result.problems.length) {
      failed = true;
      for (const problem of result.problems) console.error(`${process.env.GITHUB_ACTIONS ? '::error::' : ''}${name}: ${problem}`);
      continue;
    }
    fs.writeFileSync(target, JSON.stringify(result.record, null, 2) + '\n');
    console.log(`${name}: ${result.record.editor} package ${result.record.version} of commit ${source.commit}\nSHA-256 ${result.record.sha256}\nRecord: ${target}`);
    if (result.record.build && process.env.GITHUB_STEP_SUMMARY) fs.appendFileSync(process.env.GITHUB_STEP_SUMMARY, summary(result.record));
  }
  process.exitCode = failed ? 1 : 0;
}

module.exports = {readSource, checkPackage};
if (require.main === module) main(process.argv.slice(2));
