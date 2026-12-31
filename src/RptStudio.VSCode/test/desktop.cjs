const assert = require('node:assert/strict');
const fs = require('node:fs/promises'), path = require('node:path'), os = require('node:os'), net = require('node:net');
const {spawn} = require('node:child_process');
const {chromium} = require('playwright-core');
const {downloadAndUnzipVSCode,runVSCodeCommand} = require('@vscode/test-electron');
const {run} = require('../engine');
const {Report} = require('../document');
const root = path.resolve(__dirname, '../../..');
const version = '1.149.0';
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
async function until(action, description, timeout = 60000) {
  const end = Date.now() + timeout; let last;
  while (Date.now() < end) {
    try { const value = await action(); if (value) return value; } catch (err) { last = err; }
    await delay(180);
  }
  throw new Error(description + (last ? ' — ' + last.message : ''));
}
async function withWorkbench(input, check, fixtures = []) {
  const dir = await fs.mkdtemp(path.join(os.tmpdir(), 'rptstudio-workbench-'));
  let child, browser;
  try {
    const executable = await downloadAndUnzipVSCode({version});
    const profile = path.join(dir,'profile'), extensions = process.env.RPTSTUDIO_TEST_EXTENSIONS || path.join(dir,'extensions');
    const workspace = path.join(dir, 'workspace');
    await fs.mkdir(workspace);
    const report = path.join(workspace,path.basename(input));
    for (const source of [input, ...fixtures]) await fs.copyFile(source, path.join(workspace, path.basename(source)));
    await fs.mkdir(path.join(profile,'User'), {recursive:true});
    await fs.writeFile(path.join(profile,'User','settings.json'),JSON.stringify({
      'workbench.startupEditor':'none','workbench.tips.enabled':false,'telemetry.telemetryLevel':'off',
      'update.mode':'none','extensions.autoCheckUpdates':false,'extensions.autoUpdate':false,
      'chat.disableAIFeatures':true,'extensions.ignoreRecommendations':true,'workbench.enableExperiments':false,
      'workbench.editor.enablePreview':false,'window.dialogStyle':'custom','files.simpleDialog.enable':true
    }));
    const common = ['--user-data-dir='+profile,'--extensions-dir='+extensions];
    if (!process.env.RPTSTUDIO_TEST_EXTENSIONS) {
      await runVSCodeCommand([...common,'--install-extension',path.join(root,'artifacts/rptstudio-vscode.vsix'),'--force'],
        {version,reuseMachineInstall:true,spawn:{timeout:90000}});
      console.log('Installed the report designer in the disposable profile.');
    }
    const server = net.createServer(); await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve));
    const port = server.address().port; await new Promise(resolve=>server.close(resolve));
    child = spawn(executable,[...common,'--new-window','--disable-gpu','--proxy-server=http://127.0.0.1:9','--disable-workspace-trust','--force-disable-user-env','--skip-welcome','--skip-release-notes',
      '--disable-updates','--no-sandbox','--remote-debugging-address=127.0.0.1','--remote-debugging-port='+port,workspace,report],
      {stdio:'ignore',windowsHide:true, env:{...process.env,HTTPS_PROXY:'http://127.0.0.1:9',HTTP_PROXY:'http://127.0.0.1:9',NO_PROXY:'localhost,127.0.0.1'}});
    const endpoint = 'http://127.0.0.1:'+port;
    await until(async()=>{ if(child.exitCode!==null)throw new Error('Desktop exited with '+child.exitCode);return (await fetch(endpoint+'/json/version')).ok;},'VS Code did not open its test endpoint');
    browser = await chromium.connectOverCDP(endpoint, {timeout:20000});
    const page = await until(()=>browser.contexts()[0]?.pages().find(p=>p.url().includes('workbench')), 'VS Code workbench did not load');
    page.setDefaultTimeout(20000);
    let choosing = false;
    const editor = async name => until(async()=>{
      for(const frame of page.frames()) if(await frame.locator('#filename').textContent({timeout:120}).catch(()=>null)===name) return frame;
      // A freshly installed extension can register after VS Code has already opened a binary tab.
      const binary = page.getByText(/The file is not displayed in the text editor/);
      if (!choosing && await binary.isVisible()) {
        choosing = true;
        try {
          await palette('View: Reopen Editor With...');
          await page.locator('.quick-input-widget:visible').getByText('RptStudio Report Designer',{exact:true}).click({timeout:6000});
        } finally { choosing = false; }
      }
    },'Report designer did not display '+name).catch(async err=>{
      const views = await Promise.all(page.frames().map(async f=>[f.name(), f.url().split('?')[0].slice(0,110),
        await f.locator('#filename,#notice').allTextContents().catch(()=>[])]));
      const prompts = (await page.locator('body').innerText()).split('\n').filter(s=>/trust|binary|open with|extension|editor|welcome|error|publish|reload|report/i.test(s)).slice(-28);
      throw new Error(err.message+' '+JSON.stringify({views,prompts}));
    });
    const history = async command => {
      const modifier = process.platform === 'darwin' ? 'Meta' : 'Control';
      const shortcut = command === 'Undo' ? modifier+'+z' : process.platform === 'win32' ? 'Control+y' : modifier+'+Shift+z';
      await page.getByRole('tab', {selected:true}).last().press(shortcut);
    };
    const palette = async command => {
      await page.keyboard.press('F1');
      const input = page.locator('.quick-input-widget:visible input').first();
      await input.fill('>'+command);
      const choice = page.locator('.quick-input-widget:visible .monaco-list-row').filter({
        has: page.getByText(command, {exact:true})
      }).first();
      await choice.click({timeout:6000});
    };
    const openFile = async file => {
      const name = path.basename(file);
      console.log('Opening ' + name);
      const tab = page.getByRole('tab',{name,exact:true});
      if (await tab.count()) await tab.click();
      else {
        // Saving PDFs adds explorer rows asynchronously and can move a report between the two clicks.
        await page.keyboard.press((process.platform==='darwin'?'Meta':'Control')+'+o');
        const picker = page.locator('.quick-input-widget:visible');
        const input = picker.getByRole('textbox',{name:/Open File/i});
        // The workbench can finish loading its directory after the first fill.
        // Confirm the full path before accepting it. Long lists render only a few rows.
        await until(async () => {
          const value = await input.inputValue();
          if (value === file) return true;
          if (path.isAbsolute(value)) await input.fill(file);
          return false;
        }, 'The Open File dialog did not keep the path for ' + name);
        await input.press('Enter');
        await picker.waitFor({state:'hidden'});
      }
      await page.getByRole('tab',{name,exact:true,selected:true}).waitFor();
      return editor(name);
    };
    const saveFile = async file => {
      const tab = page.getByRole('tab', {name:path.basename(file), exact:true});
      const isDirty = () => tab.evaluate(node => node.classList.contains('dirty'));
      await page.locator('.quick-input-widget:visible').waitFor({state:'hidden'});
      await until(isDirty, 'The workbench did not mark '+path.basename(file)+' dirty');
      await tab.click();
      await page.keyboard.press((process.platform==='darwin'?'Meta':'Control')+'+s');
      try {
        await until(async () => !await isDirty(), 'Saving '+path.basename(file)+' did not finish');
      } catch (error) {
        const notices = await page.locator('.notifications-toasts').allTextContents();
        throw new Error(error.message+' '+notices.join(' '));
      }
    };
    const closeFile = async file => {
      const tab = page.getByRole('tab', {name:path.basename(file), exact:true});
      await tab.getByRole('button', {name:/^Close\b/}).click();
      await tab.waitFor({state:'detached'});
    };
    await page.locator('.monaco-workbench').waitFor();
    // A refused key leaves only a notice, which is gone long before a wait ends. Keep the last ones for a failure.
    await page.evaluate(() => {
      const notices = globalThis.testNotices = [];
      new MutationObserver(changes => {
        for (const toast of changes.flatMap(change => [...change.addedNodes]))
          if (toast.nodeType === 1 && toast.closest('.notifications-toasts') && toast.matches('.notification-toast-container'))
            setTimeout(() => { notices.push(toast.innerText.replace(/\s+/g,' ').trim()); notices.splice(0,notices.length-5); },100);
      }).observe(document.body,{childList:true,subtree:true});
    });
    // Open the first file with its folder. A cold Windows workbench can replace an Open File
    // query while it is still loading its initial directory.
    await page.getByRole('tab',{name:path.basename(report),exact:true}).waitFor({timeout:60000});
    await editor(path.basename(report));
    try { await check({page,editor,palette,history,report,dir,openFile,closeFile,saveFile}); }
    catch (error) {
      const state = await page.evaluate(() => ({lastNotices:globalThis.testNotices, windowFocused:document.hasFocus(),
        focus:document.activeElement?.tagName+' '+document.activeElement?.getAttribute('class')})).catch(() => undefined);
      console.log('Workbench after the failure: '+JSON.stringify(state));
      throw error;
    }
  } finally {
    if(child && child.exitCode === null) {
      child.kill(); await Promise.race([new Promise(r=>child.once('exit',r)),delay(4000)]);
      if (child.exitCode === null && child.signalCode === null) child.kill('SIGKILL');
    }
    if(browser) await browser.close().catch(()=>{});
    await fs.rm(dir,{force:true,recursive:true,maxRetries:8,retryDelay:250});
  }
}
async function smoke(afterSave, fixtures = []) {
  const sample = path.join(root,'samples','ReportCustomer.rpt');
  await withWorkbench(sample, async session => {
    const {page,editor,history,report,openFile,closeFile,saveFile} = session;
    let view = await editor(path.basename(report));
    const caption = view.getByLabel('Label text');
    assert.equal(await caption.inputValue(),'Customers List');
    // Simulate an inline editor returning to the saved value just before a command
    // interrupts it. A failed command must leave neither a dirty tab nor a file write.
    const before = await fs.stat(report);
    const original = await Report.open({fsPath:report});
    const id = original.layout.sections.flatMap(s=>s.objects).find(o=>o.name==='Text1').id;
    const tabDirty = () => page.getByRole('tab', {name:path.basename(report),exact:true})
      .evaluate(node => node.classList.contains('dirty'));
    await caption.evaluate((_,id) => globalThis.rptStudioHost.changed({labels:{[id]:'Temporary'}},'inline'), id);
    await until(tabDirty, 'Live caption did not mark the report dirty');
    const rejected = await caption.evaluate(async () => {
      const host = globalThis.rptStudioHost;
      host.changed({labels:{}},'inline');
      try { await host.deleteControl('missing-control',''); return false; } catch { return true; }
    });
    assert.equal(rejected,true);
    await until(async () => !await tabDirty(), 'Rejected command left an unchanged caption dirty', 10000);
    assert.equal((await fs.stat(report)).mtimeMs, before.mtimeMs);
    await caption.fill('Edited in VS Code');
    await view.locator('#filename').click();
    const mod = process.platform==='darwin'?'Meta':'Control';
    await saveFile(report);
    const readHeading = async file => (await run('inspect',await fs.readFile(file))).sections.flatMap(s=>s.objects).find(o=>o.name==='Text1').text;
    await until(async()=>await readHeading(report)==='Edited in VS Code','Ctrl+S did not save the binary template');
    await history('Undo');
    await until(async()=>await caption.inputValue()==='Customers List','Workbench undo did not restore the original caption');
    await history('Redo');
    await until(async()=>await caption.inputValue()==='Edited in VS Code','Workbench redo did not restore the edit');
    await closeFile(report);
    view=await openFile(report);
    assert.equal(await view.getByLabel('Label text').inputValue(),'Edited in VS Code');
    await view.getByLabel('Label text').fill('Separate VS Code copy');
    await view.locator('#filename').click();
    const uri = {fsPath:report};
    const other = await Report.open(uri);
    const heading = other.layout.sections.flatMap(s=>s.objects).find(o=>o.name==='Text1');
    // Simulate a newer Properties panel sending a setting the installed worker cannot write.
    await view.locator('#filename').evaluate((_,object) => {
      const {left,top,width,height} = object.bounds;
      globalThis.rptStudioHost.changed({bounds:{[object.id]:{left,top,width,height,rotation:90}}});
    }, heading);
    await page.keyboard.press(mod+'+s');
    await page.locator('.notifications-toasts').getByText(/rotation/i).first().waitFor();
    assert.equal(await readHeading(report), 'Edited in VS Code');
    assert.equal(await view.getByLabel('Label text').inputValue(), 'Separate VS Code copy');
    await view.locator('#filename').evaluate(() => globalThis.rptStudioHost.changed({bounds:{}}));
    console.log('The installed editor rejected an unsupported property and kept the pending heading.');
    other.change([{group:'labels', id:heading.id, value:'Saved by the other editor'}], other.epoch);
    await other.save(uri, true);
    const dirtyTab = page.getByRole('tab', {name:path.basename(report), exact:true});
    await until(() => dirtyTab.evaluate(el => el.classList.contains('dirty')), 'The conflicting report did not mark its tab dirty');
    await dirtyTab.click();
    await page.keyboard.press(mod+'+s');
    await page.locator('.notifications-toasts').getByText(/report changed on disk/i).first().waitFor();
    assert.equal(await readHeading(report), 'Saved by the other editor');
    await view.locator('#filename').click();
    await page.keyboard.press(mod+'+Shift+s');
    const destination = path.join(path.dirname(report), 'Edited copy.rpt');
    const saveAs = page.getByRole('textbox', {name:/Save As/i});
    // The dialog sets its suggested filename asynchronously after it first appears.
    await until(async () => path.basename(await saveAs.inputValue()) === path.basename(report),
      'Save As did not finish selecting the source filename');
    await saveAs.fill(destination);
    await saveAs.press('Enter');
    await saveAs.waitFor({state:'hidden'});
    await until(async()=>await readHeading(destination)==='Separate VS Code copy','Save As did not write the separate report');
    assert.equal(await readHeading(report),'Saved by the other editor');
    await closeFile(destination);
    console.log('Installed VSIX saved, reopened, reported a concurrent edit and recovered the unsaved edit with Save As.');
    if (afterSave) {
      // The two expected error toasts can cover controls in the next report on smaller Windows workbenches.
      if (await page.locator('.notifications-toasts.visible').count()) await session.palette('Notifications: Clear All Notifications');
      await afterSave(session);
    }
  }, fixtures);
}
module.exports = {withWorkbench,until,smoke,version};
if (require.main===module) smoke().catch(err=>{console.error(err);process.exitCode=1;});
