const test = require('node:test');
const assert = require('node:assert/strict');
const {EventEmitter} = require('node:events');
const childProcess = require('node:child_process');

function loadEngine(t) {
  const resolved = require.resolve('../engine');
  delete require.cache[resolved];
  t.after(() => delete require.cache[resolved]);
  return require('../engine');
}

test('worker shutdown keeps the initial failure across pipe, cancellation and exit events', async t => {
  let child, cancel, kills;
  t.mock.method(childProcess,'spawn', () => {
    kills = 0;
    child = Object.assign(new EventEmitter(), {
      stdin:Object.assign(new EventEmitter(), {end(){}}),
      stdout:new EventEmitter(), stderr:new EventEmitter(), kill(){ kills++; }
    });
    return child;
  });
  const {run} = loadEngine(t);
  const start = () => run('inspect',Buffer.alloc(0),undefined,{
    onCancellationRequested(handler) { cancel = handler; return {dispose(){}}; }
  });
  const missing = start();
  child.emit('error',Object.assign(new Error('spawn failed'),{code:'ENOENT'}));
  child.stdin.emit('error',new Error('stream destroyed'));
  cancel();
  child.emit('close',-1);
  await assert.rejects(missing,/Install the .NET 10 runtime/);
  assert.equal(kills,0);

  const cancelled = start();
  cancel();
  child.stdin.emit('error',new Error('stream destroyed'));
  child.emit('error',new Error('process ended'));
  child.emit('close',null);
  await assert.rejects(cancelled,/Report operation cancelled/);
  assert.equal(kills,1);
});

test('worker enforces pre-spawn input limits and already-cancelled tokens without spawning', t => {
  let spawns = 0;
  t.mock.method(childProcess,'spawn', () => { spawns++; throw new Error('unexpected spawn'); });
  const {run, MAX_FILE, MAX_CLOCKS} = loadEngine(t);

  assert.throws(() => run('inspect', Buffer.alloc(MAX_FILE + 1)), /16 MiB/);
  assert.throws(() => run('print-page', Buffer.alloc(32 * 1024 * 1024 + 1)), /32 MiB/);
  assert.throws(() => run('inspect', Buffer.alloc(0), undefined, {isCancellationRequested: true}), /Report operation cancelled/);
  assert.throws(() => run('save-clocks', Buffer.alloc(0), Buffer.alloc(0), undefined, [{scope:'x', createdAt:'a'.repeat(MAX_CLOCKS)}]), /clock data/);
  assert.throws(() => run('inspect', Buffer.alloc(0), Buffer.alloc(8 * 1024 * 1024 + 1)), /8 MiB request limit/);
  assert.equal(spawns, 0);
});

test('cancelling a print job closes its input and waits for how the job ended', async t => {
  let child, cancel, kills = 0;
  const calls = [];
  t.mock.method(childProcess,'spawn', () => child = Object.assign(new EventEmitter(), {
    stdin:Object.assign(new EventEmitter(), {writableLength:0, write(){}, end(){ calls.push('end'); }, destroy(){ calls.push('destroy'); }}),
    stdout:new EventEmitter(), stderr:new EventEmitter(), kill(){ kills++; }
  }));
  const {run} = loadEngine(t);
  // The second time, a part of the pages is still in the editor. The engine must not get the rest.
  for (const unsent of [0,1000]) {
    const job = run('print-job',Buffer.from('%PDF'),{printer:'Office'},{onCancellationRequested(handler) { cancel = handler; return {dispose(){}}; }});
    child.stdin.writableLength = unsent;
    cancel();
    child.stdout.emit('data',Buffer.from('{"state":"cancelled","message":"Removed"}'));
    child.emit('close',0);
    assert.deepEqual(await job,{state:'cancelled',message:'Removed'});
  }
  assert.deepEqual(calls,['end','destroy']);
  assert.equal(kills,0);

  // The time limit cancels in the same way, but the user did not ask for it.
  t.mock.timers.enable({apis:['setTimeout']});
  const token = {onCancellationRequested(handler) { cancel = handler; return {dispose(){}}; }};
  const late = run('print-job',Buffer.from('%PDF'),{printer:'Office'},token);
  t.mock.timers.tick(15 * 60000);
  child.stdout.emit('data',Buffer.from('{"state":"cancelled","message":"Removed"}'));
  child.emit('close',0);
  assert.deepEqual(await late,{state:'problem',message:'The print job took longer than 15 minutes. Removed'});
  // A click on Cancel printing after the limit does not give an engine that hangs more time.
  const hanging = run('print-job',Buffer.from('%PDF'),{printer:'Office'},token);
  t.mock.timers.tick(15 * 60000);
  t.mock.timers.tick(80000);
  cancel();
  assert.equal(kills,0);
  t.mock.timers.tick(10000);
  assert.equal(kills,1);
  child.emit('close',null);
  await assert.rejects(hanging,/took too long and was stopped/);
  assert.deepEqual(calls,['end','destroy','end','end']);
});

test('worker stops on timeout and oversized binary or JSON output', async t => {
  let child, kills;
  t.mock.method(childProcess,'spawn', () => {
    kills = 0;
    child = Object.assign(new EventEmitter(), {
      stdin:Object.assign(new EventEmitter(), {write(){}, end(){}}),
      stdout:new EventEmitter(), stderr:new EventEmitter(), kill(){ kills++; }
    });
    return child;
  });
  const {run, MAX_FILE} = loadEngine(t);

  t.mock.timers.enable({apis:['setTimeout']});
  const timedOut = run('inspect', Buffer.alloc(0));
  t.mock.timers.tick(60000);
  child.emit('close', null);
  await assert.rejects(timedOut, /The report engine timed out/);
  assert.equal(kills, 1);
  t.mock.timers.reset();

  const largeBinary = run('save-design', Buffer.alloc(0), {edits:true});
  child.stdout.emit('data', Buffer.alloc(MAX_FILE + 1));
  child.emit('close', null);
  await assert.rejects(largeBinary, /Report output exceeds the supported size/);
  assert.equal(kills, 1);

  const largeJson = run('inspect', Buffer.alloc(0));
  const chunk = Buffer.alloc(16 * 1024 * 1024);
  for (let i = 0; i < 4; i++) child.stdout.emit('data', chunk);
  child.stdout.emit('data', Buffer.alloc(1));
  child.emit('close', null);
  await assert.rejects(largeJson, /Report output exceeds the supported size/);
  assert.equal(kills, 1);
});

test('worker caps stderr at 4096 characters, falls back on empty stderr and rejects invalid JSON', async t => {
  let child;
  t.mock.method(childProcess,'spawn', () => {
    child = Object.assign(new EventEmitter(), {
      stdin:Object.assign(new EventEmitter(), {write(){}, end(){}}),
      stdout:new EventEmitter(), stderr:new EventEmitter(), kill(){}
    });
    return child;
  });
  const {run} = loadEngine(t);

  const longErr = run('inspect', Buffer.alloc(0));
  child.stderr.emit('data', Buffer.from('x'.repeat(5000)));
  child.emit('close', 1);
  await assert.rejects(longErr, err => err.message.length === 4096 && err.message === 'x'.repeat(4096));

  const emptyErr = run('inspect', Buffer.alloc(0));
  child.emit('close', 1);
  await assert.rejects(emptyErr, /The report engine could not process this file/);

  const badJson = run('inspect', Buffer.alloc(0));
  child.stdout.emit('data', Buffer.from('{not-json'));
  child.emit('close', 0);
  await assert.rejects(badJson, SyntaxError);
});
