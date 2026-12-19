const assert = require('node:assert/strict');

// Delay just one real worker reply without slowing down later requests.
async function delayReply(view, method) {
  await view.evaluate(method => {
    const host = globalThis.rptStudioHost;
    const original = host[method];
    host[method] = (...args) => {
      host[method] = original;
      let release;
      const gate = new Promise(resolve => { release = resolve; });
      const reply = original(...args).then(
        value => gate.then(() => value),
        error => gate.then(() => { throw error; }));
      host.releaseReply = async () => {
        delete host.releaseReply;
        release();
        await reply.catch(() => {}); // The inspector handles validation errors.
      };
      return reply;
    };
  }, method);
  return () => view.evaluate(() => globalThis.rptStudioHost.releaseReply());
}

async function testLateFormula(view, panel, method, formula) {
  const input = panel.locator('textarea');
  const apply = panel.getByRole('button', {name:/^Apply /});
  const reset = panel.getByRole('button', {name:/^Revert /});
  const original = await input.inputValue();
  const release = await delayReply(view, method);
  await input.fill(formula);
  await apply.click();
  await input.fill(original + ' ');
  await release();
  assert.equal(await input.inputValue(), original + ' ', 'Keep the newer draft');
  assert.equal(await reset.isDisabled(), true, 'The older rule must not enter undo history');
  assert.equal(await apply.isEnabled(), true);
  await input.fill(original);
}

module.exports = {delayReply, testLateFormula};
