const test = require('node:test');
const assert = require('node:assert/strict');
const {EventEmitter} = require('node:events');
const childProcess = require('node:child_process');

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
  const {run} = require('../engine');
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
