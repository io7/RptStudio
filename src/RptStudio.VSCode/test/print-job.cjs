const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');
const {exportPdf} = require('./printing.cjs');

// The distance in points from each edge of a page to its first mark, as the preview draws the page.
async function margins(page, pdf, number) {
  const {image,count} = await run('print-page',pdf,number);
  const found = await page.evaluate(async source => {
    const picture = new Image();
    picture.src = 'data:image/png;base64,'+source;
    await picture.decode();
    const canvas = new OffscreenCanvas(picture.width,picture.height), context = canvas.getContext('2d');
    context.drawImage(picture,0,0);
    const {data} = context.getImageData(0,0,picture.width,picture.height);
    let left = picture.width, top = picture.height, right = 0, bottom = 0;
    for (let i = 0; i < data.length; i += 4) {
      if (data[i] > 200 && data[i+1] > 200 && data[i+2] > 200) continue;
      const x = i/4%picture.width, y = Math.floor(i/4/picture.width);
      left = Math.min(left,x); right = Math.max(right,x+1); top = Math.min(top,y); bottom = Math.max(bottom,y+1);
    }
    return {wide:picture.width > picture.height, edges:[left,top,picture.width-right,picture.height-bottom].map(v => v/1.75)};
  }, image);
  return {...found,count};
}

// Prints from the installed editor: on Windows to a queue that writes to a file (tools/New-PrintQueues.ps1), on Linux to
// the stand-in print service. "service" is undefined where neither exists, and then nothing is printed.
async function testPrintJob({page,openFile,closeFile}, workspace, service) {
  const windows = process.platform === 'win32', queue = windows ? process.env.RPTSTUDIO_TEST_QUEUE : 'Office';
  // Elsewhere the name could belong to a real printer.
  const disposable = process.env.RUNNER_ENVIRONMENT === 'github-hosted';
  if (windows ? !queue || !disposable : !service) { console.log('Skipped print jobs: this computer has no test queue.'); return; }
  for (const orientation of ['Portrait','Landscape']) {
    const report = path.join(workspace,'PaperEdge'+orientation+'.rpt');
    const view = await openFile(report);
    await view.getByRole('button',{name:'Print preview',exact:true}).click();
    const preview = view.getByRole('dialog',{name:'Print preview'});
    await preview.getByText('Preview data',{exact:true}).click();
    await preview.getByLabel('JSON preview data').fill('[{"Number":1},{"Number":2},{"Number":3}]');
    await preview.getByRole('button',{name:'Apply data'}).click();
    await until(async () => await preview.locator('.print-position').textContent() === 'Page 1 of 4','The acceptance report did not print four pages');
    const exported = await exportPdf(preview,page.locator('.quick-input-widget:visible'),path.join(workspace,'PaperEdge'+orientation+'.pdf'));
    const message = preview.locator('.print-message'), start = preview.getByRole('button',{name:'Print…'});
    const settings = view.getByRole('dialog',{name:'Print',exact:true});
    const open = async () => {
      await start.click();
      await settings.waitFor().catch(async error => { throw new Error('The print settings did not open: '+await message.textContent(),{cause:error}); });
    };
    // Only the test queue may get a job.
    const send = async () => {
      assert.ok([queue,process.env.RPTSTUDIO_TEST_QUEUE_PAUSED].includes(await settings.getByRole('combobox',{name:'Printer'}).inputValue()));
      await settings.getByRole('button',{name:'Print'}).click();
    };
    const said = (pattern,problem) => until(async () => pattern.test(await message.textContent()),problem,90000)
      .catch(async error => { throw new Error(error.message+': '+await message.textContent()); });

    // Cancel in the dialog sends nothing. The pages behind it cannot change while it is open. A page that the report does not have is refused in the dialog.
    await open();
    assert.equal(await settings.getByRole('combobox',{name:'Printer'}).inputValue(),queue);
    assert.ok(await settings.getByRole('radio',{name:/^Actual size/}).isChecked());
    assert.ok(await preview.getByRole('button',{name:'Next page'}).isDisabled());
    await settings.getByLabel('Pages').fill('5');
    await send();
    assert.match(await settings.getByRole('alert').textContent(),/from 1 to 4/);
    await settings.getByRole('button',{name:'Cancel'}).click();
    await settings.waitFor({state:'detached'});
    await until(() => start.evaluate(el => !el.disabled && el === el.ownerDocument.activeElement),'Focus did not return to Print…');
    if (service) assert.equal(await service.jobs(),orientation === 'Portrait' ? 0 : 4);

    await open();
    await settings.getByLabel('Pages').fill('2-4');
    await settings.getByLabel('Copies').fill('2');
    await send();
    await said(new RegExp('^Printed on '+queue+': 3 pages, 2 copies, A4 '+orientation.toLowerCase()+' at actual size'),'The print job did not finish');
    if (windows) {
      const printed = await fs.readFile(process.env.RPTSTUDIO_TEST_QUEUE_FILE);
      for (let sheet = 1; sheet <= 6; sheet++) {
        const wanted = await margins(page,exported,2+(sheet-1)%3), found = await margins(page,printed,sheet);
        assert.deepEqual([found.count,found.wide],[6,orientation === 'Landscape']);
        const difference = Math.max(...found.edges.map((edge,i) => Math.abs(edge-wanted.edges[i])));
        assert.ok(difference < 1.5,'Sheet '+sheet+' is off by '+difference+' pt');
      }
    } else {
      const job = await service.jobs();
      assert.deepEqual(await service.input(job),exported);
      assert.deepEqual(await service.arguments(job),['-d',queue,'-t','PaperEdge'+orientation,'-n','2','-o','collate=true','-P','2-4',
        '-o','media=A4','-o','print-scaling=none']);
      await open();
      await settings.getByRole('radio',{name:/^Fit to page/}).check();
      await send();
      await said(/fitted to the printer's paper/,'The fitted job did not finish');
      assert.deepEqual((await service.arguments(job+1)).slice(-4),['-o','print-scaling=fit','-o','fit-to-page']);

      await service.set('states','job-printing|');
      await open(); await send();
      const stop = preview.getByRole('button',{name:'Cancel printing'});
      await service.waitForJob(job+2);
      assert.ok(await preview.getByRole('button',{name:'Return to design'}).isDisabled());
      await stop.click();
      await said(/cancelled\. The job was removed from the print queue/,'The print job was not cancelled');
      assert.match(await service.log(),new RegExp('^cancel '+queue+'-'+(job+2)+'$','m'));
      await stop.waitFor({state:'hidden'});

      await service.set('states','aborted-by-system|Filter failed');
      await open(); await send();
      await said(/gave up job .*Filter failed/,'An aborted job was not reported');
      await service.set('states','job-completed-successfully|');
      await service.remove('printers');
      await start.click();
      await said(/No printer is set up on this computer\. Nothing was printed\./,'A missing printer was not reported');
      await until(() => preview.getByRole('button',{name:'Save PDF…'}).evaluate(el => el === el.ownerDocument.activeElement),'Save PDF… was not the next step');
      await service.set('printers','Office\nLabels');
    }
    if (process.env.RPTSTUDIO_TEST_QUEUE_PAUSED && windows) {
      await open();
      await settings.getByRole('combobox',{name:'Printer'}).selectOption(process.env.RPTSTUDIO_TEST_QUEUE_PAUSED);
      await send();
      await said(/^Not printed: .* is paused/,'A paused queue was not reported');
    }
    await preview.getByRole('button',{name:'Return to design'}).click();
    await closeFile(report);
  }
  console.log('Installed VS Code sent both paper formats to '+(windows ? 'a Windows queue that writes to a file' : 'the stand-in print service')
    +' with the chosen pages, copies and size, and reported each failure.');
}

module.exports = {testPrintJob};
