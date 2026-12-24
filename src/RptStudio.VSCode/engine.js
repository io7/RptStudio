'use strict';
const {spawn} = require('node:child_process');
const path = require('node:path');
const MAX_FILE = 16 * 1024 * 1024;
const MAX_CLOCKS = 64 * 1024;
const PRINT_TIMEOUT = 'The print job took too long and was stopped. Look in the print queue before you print again.';
function run(command, file, request, token, newClocks) {
  const printed = command === 'print-page' || command === 'print-job';
  const maxInput = printed ? 32 * 1024 * 1024 : MAX_FILE;
  if (file.length > maxInput) throw new Error(printed ? 'The printed PDF exceeds 32 MiB.' : 'Choose a report of 16 MiB or less.');
  if (token?.isCancellationRequested) throw new Error('Report operation cancelled.');
  const clocks = command === 'save-clocks' || command === 'preview-clocks';
  const origins = newClocks?.length ? Buffer.from(JSON.stringify(newClocks)) : Buffer.alloc(0);
  if (origins.length > MAX_CLOCKS) throw new Error('Invalid new subreport clock data.');
  const binary = clocks || command === 'save-design' || command === 'insert-control' || command === 'edit-v1';
  const json = request === undefined ? undefined : Buffer.isBuffer(request) ? request : Buffer.from(JSON.stringify(request));
  const insert = command === 'edit-v1' ? request?.insert : command === 'insert-control' ? request : undefined;
  const attachment = insert?.kind === 'Subreport' && typeof insert.report === 'string' ? insert.report.length : 0;
  if (attachment > 4 * Math.ceil(MAX_FILE / 3)) throw new Error('Choose a report of 16 MiB or less.');
  const requestLimit = clocks ? MAX_FILE : command === 'print-sqlserver' ? 8 * 1024 * 1024 + 512 * 1024 : 8 * 1024 * 1024 + attachment + (['print-with-ranges','print-sqlite','print-saved','print-subreport'].includes(command) ? 256 * 1024 : 0);
  if (json && json.length > requestLimit) throw new Error(clocks ? 'Choose a report of 16 MiB or less.' : 'Report edits exceed the 8 MiB request limit.');
  return new Promise((resolve, reject) => {
    const child = spawn('dotnet', [path.join(__dirname, 'engine', 'RptStudio.EditorHost.dll'), command, '--web'],
      {cwd: __dirname, windowsHide: true, shell: false, stdio: ['pipe', 'pipe', 'pipe']});
    const chunks = [];
    let bytes = 0, error = '', failure;
    function stop(message) {
      if (failure) return;
      failure = new Error(message);
      child.kill();
    }
    // A print job can take minutes to draw. Its worker removes the job from the queue when its input closes,
    // and then says how the job ended. Only a worker that does not answer is stopped.
    const job = command === 'print-job';
    let ending = false, late = false;
    const cancelJob = () => {
      if (ending) return;
      ending = true;
      clearTimeout(timer);
      timer = setTimeout(() => stop(PRINT_TIMEOUT), 90000);
      // Pages that have not left the editor yet must not arrive after the user has cancelled.
      if (child.stdin.writableLength) child.stdin.destroy(); else child.stdin.end();
    };
    let timer = job ? setTimeout(() => { late = true; cancelJob(); }, 15 * 60000) : setTimeout(() => stop('The report engine timed out.'), 60000);
    const cancellation = token?.onCancellationRequested(job ? cancelJob : () => stop('Report operation cancelled.'));
    child.on('error', err => { failure ??= new Error(err.code === 'ENOENT' ? 'Install the .NET 10 runtime and make dotnet available on PATH.' : err.message); });
    child.stdin.on('error', err => { if (err.code !== 'EPIPE') stop(err.message); });
    child.stdout.on('data', chunk => {
      bytes += chunk.length;
      if (bytes > (binary ? MAX_FILE : 64 * 1024 * 1024)) stop('Report output exceeds the supported size.');
      else chunks.push(chunk);
    });
    child.stderr.on('data', chunk => { if (error.length < 4096) error += chunk.toString('utf8').slice(0, 4096 - error.length); });
    child.on('close', code => {
      clearTimeout(timer); cancellation?.dispose();
      if (failure || code !== 0) return reject(failure ?? new Error(error.trim() || 'The report engine could not process this file.'));
      try {
        const data = Buffer.concat(chunks);
        const result = binary ? data : JSON.parse(data.toString('utf8'));
        // The user did not ask for this cancel, so it must not pass as one.
        if (late && result.state === 'cancelled') resolve({state:'problem',message:'The print job took longer than 15 minutes. '+result.message});
        else resolve(result);
      } catch (err) { reject(err); }
    });
    if (json) {
      const length = Buffer.alloc(4); length.writeUInt32LE(json.length);
      child.stdin.write(length); child.stdin.write(json);
    }
    if (clocks) {
      const length = Buffer.alloc(4); length.writeUInt32LE(origins.length);
      child.stdin.write(length); if (origins.length) child.stdin.write(origins);
    }
    if (job) {
      const length = Buffer.alloc(4); length.writeUInt32LE(file.length);
      child.stdin.write(length); child.stdin.write(file);
    } else child.stdin.end(file);
  });
}
module.exports = {run, MAX_FILE, MAX_CLOCKS};
