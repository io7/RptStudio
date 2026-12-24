const assert = require('node:assert/strict');
const {until} = require('./desktop.cjs');

// ObjectLooks.rpt has a turned field and text, a field with indents at the bottom of its box and a
// framed picture, in the main report and in its subreport. The canvas shows them as the print does.
async function testObjectLooks({openFile, closeFile}, file) {
  const view = await openFile(file);
  const item = name => view.locator('#sheet .item[title^="' + name + '"]');
  const inside = name => item(name).evaluate(el => {
    // Measure the letters, not the block that places them.
    const text = document.createRange(), node = document.createTreeWalker(el, NodeFilter.SHOW_TEXT).nextNode();
    text.selectNodeContents(node);
    const scale = el.getBoundingClientRect().width / el.offsetWidth;
    const box = el.getBoundingClientRect(), words = text.getBoundingClientRect();
    return {left:(words.left - box.left) / scale, top:(words.top - box.top) / scale, right:(box.right - words.right) / scale,
      bottom:(box.bottom - words.bottom) / scale, width:words.width / scale, height:words.height / scale};
  });
  const letters = name => item(name).evaluate(el => {
    const node = document.createTreeWalker(el, NodeFilter.SHOW_TEXT).nextNode();
    const at = i => { const r = document.createRange(); r.setStart(node, i); r.setEnd(node, i + 1); return r.getBoundingClientRect().top; };
    return at(0) - at(node.length - 1);
  });
  const frame = () => item('LookPicture').evaluate(el => {
    const style = getComputedStyle(el.querySelector('.picture-frame'));
    return {color:style.borderTopColor, line:style.borderTopStyle, left:style.left, bottom:style.bottom, fill:style.backgroundColor, shadow:style.boxShadow !== 'none'};
  });
  const scopes = await view.locator('#scope option').evaluateAll(options => options.map(o => o.value));
  assert.equal(scopes.length, 2);
  for (const scope of scopes) {
    await view.locator('#scope').selectOption(scope);
    await item('LookPicture').waitFor();
    // A turned value is taller than it is wide. At 90 degrees its first letter is the lowest.
    const turned = await inside('LookTurned');
    assert.ok(turned.height > turned.width, 'The turned field is upright on the canvas');
    assert.ok(await letters('LookTurned') > 0, '90 degrees must read upwards');
    // Its left indent is at the start of the line, at the bottom of the object: 120 twips are 8 pixels.
    assert.ok(Math.abs(turned.bottom - 8) < 1 && turned.left >= 0 && turned.right >= 0, 'The turned indent is not along the line: ' + JSON.stringify(turned));
    assert.ok(await letters('LookText') < 0, '270 degrees must read downwards');
    // The field stands at the bottom of its object, and its first line has an indent of its own.
    const field = await item('LookField').locator('.placed').evaluate(el => { const s = getComputedStyle(el); return [s.paddingLeft, s.paddingRight, s.textIndent].map(v => Number(parseFloat(v).toFixed(1))); });
    assert.deepEqual(field, [4, 2.7, 8]);
    const lowered = await inside('LookField');
    assert.ok(lowered.bottom < 2 && lowered.top > 30, 'The field is not at the bottom: ' + JSON.stringify(lowered));
    assert.deepEqual(await frame(), {color:'rgb(0, 0, 0)', line:'solid', left:'-2.67px', bottom:'-2.67px', fill:'rgb(255, 255, 0)', shadow:true});

    for (const [name, color, part] of [['North', 'rgb(255, 0, 0)', .5], ['South', 'rgb(0, 0, 255)', 1]]) {
      await view.locator('#row-preview').click();
      await view.getByLabel('JSON row').fill(JSON.stringify({'CReport_Models_Customer.CustomerName':name}));
      await view.getByRole('button', {name:'Calculate row'}).click();
      await view.getByRole('dialog').waitFor({state:'detached'});
      await until(async () => (await frame()).color === color, 'The border colour of ' + name);
      // Downwards, the top of the text is at the right of its box.
      const text = await inside('LookText');
      assert.ok(Math.abs(text.right - part * (text.right + text.left)) < 1.5, name + ' has its text at ' + JSON.stringify(text));
    }
    await view.locator('#design').click();
  }
  await closeFile(file);
  console.log('VS Code showed turned text, vertical alignment, indents and picture borders, with formulas on two rows.');
}

module.exports = {testObjectLooks};
