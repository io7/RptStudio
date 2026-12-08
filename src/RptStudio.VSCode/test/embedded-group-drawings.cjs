const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function embeddedInkRuns({encoded, childShift, narrowShift}) {
  const bytes = Uint8Array.from(atob(encoded), char => char.charCodeAt(0));
  const bitmap = await createImageBitmap(new Blob([bytes], {type: 'image/png'}));
  const ctx = new OffscreenCanvas(bitmap.width, bitmap.height).getContext('2d');
  ctx.drawImage(bitmap, 0, 0);
  bitmap.close();
  const {width, height} = ctx.canvas;
  const scale = height / 841;
  const data = ctx.getImageData(0, 0, width, height).data;
  function scan(xPoints, rgb) {
    const x = Math.round(xPoints * scale);
    const runs = [];
    for (let y = 0; y < height; y++) {
      let ink = false;
      for (let col = x - 2; col <= x + 2; col++) {
        const pixel = (y * width + col) * 4;
        if (rgb.every((value, channel) => Math.abs(data[pixel + channel] - value) < 60)) ink = true;
      }
      if (!ink) continue;
      const last = runs.at(-1);
      if (last && y === last[1] + 1) last[1] = y;
      else runs.push([y, y]);
    }
    return runs.map(([first, last]) => [first / scale, (last + 1) / scale]);
  }
  const magenta = [192, 0, 160];
  const blue = [24, 112, 184];
  function placement(baseLineX) {
    return {
      line: scan(baseLineX, magenta),
      left: scan(baseLineX + 18, blue),
      right: scan(baseLineX + 42, blue),
      caps: scan(baseLineX + 30, blue)
    };
  }
  return {
    wide: placement(72 + childShift / 20),
    narrow: placement(322 + (childShift + narrowShift) / 20)
  };
}

async function testEmbeddedGroupDrawings({page, openFile, saveFile, closeFile}, file, dataFile, initialChildShift = 0, initialNarrowShift = 0) {
  const directory = path.dirname(file);
  const childShift = initialChildShift + 60;
  const narrowShift = initialNarrowShift + 60;
  const shapes = [
    {kind: 'Line', name: 'GroupGuide', left: 720, width: 0},
    {kind: 'Box', name: 'GroupFrame', left: 1080, width: 480}
  ];
  let view = await openFile(file);
  async function select(kind, name) {
    const entry = view.locator('#tree').getByTitle(kind + ' · ' + name, {exact: true});
    if (await entry.isVisible()) await entry.click();
    else await view.locator('#object-picker').selectOption({label: await entry.getAttribute('aria-label')});
  }
  async function openPlacement(name) {
    await select('Subreport', name);
    await view.getByRole('button', {name: 'Open subreport'}).click();
  }
  async function selectShape(shape) {
    await select(shape.kind, shape.name);
    if (!await view.getByLabel('Left in twips').isVisible()) await view.getByText('Position and size', {exact: true}).click();
    assert.match(await view.locator('#properties').innerText(), /Ends in Group footer 0 \(section 5\), 180 twips/);
    for (const axis of ['Top', 'Height']) assert.ok(await view.getByLabel(axis + ' in twips').evaluate(input => input.readOnly));
  }

  await openPlacement('WideGroups');
  for (const shape of shapes) {
    await selectShape(shape);
    const left = view.getByLabel('Left in twips');
    assert.equal(Number(await left.inputValue()), shape.left + initialChildShift);
    await left.fill(String(shape.left + childShift));
    await view.getByRole('button', {name: 'Apply bounds (twips)'}).click();
  }
  await view.locator('#scope').selectOption({label: 'Main report'});
  await select('Subreport', 'NarrowGroups');
  const narrowLeft = view.getByLabel('Left in twips');
  if (!await narrowLeft.isVisible()) await view.getByText('Position and size', {exact: true}).click();
  assert.equal(Number(await narrowLeft.inputValue()), 5000 + initialNarrowShift);
  assert.equal(Number(await view.getByLabel('Width in twips').inputValue()), 3600);
  await narrowLeft.fill(String(5000 + narrowShift));
  await view.getByRole('button', {name: 'Apply bounds (twips)'}).click();
  await saveFile(file);
  await closeFile(file);

  view = await openFile(file);
  const layout = await run('inspect', await fs.readFile(file));
  assert.equal(layout.subreports.length, 1);
  const mainObjects = layout.sections.flatMap(section => section.objects);
  assert.equal(mainObjects.find(object => object.name === 'WideGroups').bounds.width, 4600);
  const savedNarrow = mainObjects.find(object => object.name === 'NarrowGroups');
  assert.deepEqual([savedNarrow.bounds.left, savedNarrow.bounds.width], [5000 + narrowShift, 3600]);
  await openPlacement('NarrowGroups');
  for (const shape of shapes) {
    await selectShape(shape);
    const left = shape.left + childShift;
    assert.equal(Number(await view.getByLabel('Left in twips').inputValue()), left);
    const saved = layout.subreports[0].layout.sections[2].objects.find(object => object.name === shape.name);
    assert.deepEqual([saved.bounds.left, saved.bounds.top, saved.bounds.width, saved.bounds.height], [left, 40, shape.width, 60]);
    assert.deepEqual([saved.endpoint.x, saved.endpoint.y, saved.stroke.endSection], [left + shape.width, 180, 4]);
  }
  await view.locator('#scope').selectOption({label: 'Main report'});

  await view.getByRole('button', {name: 'Print preview', exact: true}).click();
  const dialog = view.getByRole('dialog', {name: 'Print preview'});
  await dialog.getByText('Preview data', {exact: true}).click();
  await dialog.getByLabel('JSON preview data').fill(await fs.readFile(dataFile, 'utf8'));
  await dialog.getByRole('button', {name: 'Apply data'}).click();
  const text = dialog.locator('.print-text pre');
  await until(async () => {
    const content = await text.textContent();
    return content.includes('ParentOne') && content.includes('ParentTwo') && content.includes('ParentEmpty') && content.includes('Cedar');
  }, 'Missing parent and embedded child rows in print preview');
  assert.equal(await dialog.locator('.print-position').textContent(), 'Page 1 of 1');

  const pdf = path.join(directory, 'VerifiedEmbeddedGroupDrawings.pdf');
  await dialog.getByRole('button', {name: 'Save PDF…'}).click();
  const destination = page.locator('.quick-input-widget:visible input').first();
  await until(async () => /\.pdf$/i.test(await destination.inputValue()), 'Missing suggested PDF filename');
  await destination.fill(pdf);
  await destination.press('Enter');
  await until(async () => (await fs.stat(pdf)).size > 1000, 'Missing exported embedded group drawings PDF');
  const printed = await run('print-page', await fs.readFile(pdf), 1);
  assert.equal(printed.count, 1);
  assert.equal(printed.text, await text.textContent());
  const visibleImage = await dialog.getByRole('img', {name: 'Page 1 of 1'}).getAttribute('src');
  assert.ok(visibleImage === 'data:image/png;base64,' + printed.image, 'The saved page differs from the visible preview');

  const runs = await view.evaluate(embeddedInkRuns, {encoded: printed.image, childShift, narrowShift});
  // Each placement ends below its child's blank 30 pt report footer, as Crystal prints it (SAP case
  // ChildReportFooter), so the second and third parent rows start 30 pt and 60 pt lower.
  const expected = [[146.1, 180.1], [188.1, 234.1], [334.1, 368.1], [376.1, 422.1], [522.1, 525.1]];
  function near(value, target, label) {
    assert.ok(Math.abs(value - target) < 1.5, label + ' measured ' + value.toFixed(2) + ' pt, expected ' + target.toFixed(2) + ' pt');
  }
  for (const [placementName, result] of Object.entries(runs)) {
    for (const edge of ['line', 'left', 'right']) {
      assert.equal(result[edge].length, 5, placementName + ' ' + edge + ': ' + JSON.stringify(result[edge]));
      result[edge].forEach(([top, bottom], i) => {
        near(top, expected[i][0], placementName + ' ' + edge + ' top');
        near(bottom, expected[i][1], placementName + ' ' + edge + ' bottom');
        near(bottom - top, expected[i][1] - expected[i][0], placementName + ' ' + edge + ' height');
      });
    }
    // Four extended boxes yield 8 horizontal cap runs plus the compact 3pt empty-child box at the bottom.
    assert.ok(result.caps.length >= 9, placementName + ' caps: ' + JSON.stringify(result.caps));
    const extendedCaps = expected.slice(0, 4).flat();
    extendedCaps.forEach((target, i) => {
      const [top, bottom] = result.caps[i];
      near((top + bottom) / 2, target, placementName + ' cap');
      assert.ok(bottom - top < 2, placementName + ' box edge was unexpectedly thick');
    });
  }

  await dialog.getByRole('button', {name: 'Return to design'}).press('Enter');
  await closeFile(file);
  console.log('Installed VS Code saved and reopened the embedded group drawings and narrow placement. Both unequal placements printed 34 pt and 46 pt groups for both parent rows and kept the empty-child fallback.');
  return pdf;
}
module.exports = {testEmbeddedGroupDrawings};
