const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {printService} = require('./print-service.cjs');
const {Report} = require('../document');
const {checkPages} = require('../print-settings');
const fixtures = path.resolve(__dirname,'../../../tests/fixtures');
const file = fsPath => ({scheme:'file',fsPath});

test('the print dialog accepts the page lists that the engine reads', () => {
  for (const [text,expected] of [['',''],['  ',''],['2','2'],[' 1 - 3, 4 ','1 - 3, 4']]) assert.equal(checkPages(text,4),expected);
  for (const text of ['0','5','3-2','1-2-3','1,,2','-2','all','1.5']) assert.throws(() => checkPages(text,4),/from 1 to 4/);
  assert.throws(() => checkPages('2',1),/one page/);
});

// The engine runs the commands of the stand-in service, which comes first on PATH.
test('a print job sends the displayed PDF and reports what the queue says', {skip:process.platform === 'win32'}, async t => {
  const service = await printService(t);
  const {printPreview} = require('../print-preview');
  const notices = [];
  const doc = await Report.open(file(path.join(fixtures,'PaperEdgeLandscape.rpt')));
  const vscode = {
    CancellationTokenSource:class {
      constructor() { this.token = {isCancellationRequested:false,onCancellationRequested:handler => { this.handler = handler; return {dispose() {}}; }}; }
      cancel() { this.token.isCancellationRequested = true; this.handler?.(); }
      dispose() {}
    },
    Uri:{file},
    window:{showSaveDialog:async () => file(path.join(service.folder,'exported.pdf')),
      showErrorMessage:text => { notices.push(['error',text]); },showInformationMessage:text => { notices.push(['information',text]); }}
  };
  const preview = printPreview(doc,vscode);
  const job = {printer:'Office',pages:'',copies:1,fitToPage:false};
  await assert.rejects(preview('print-job',job));
  assert.equal(await service.jobs(),0);
  await preview('render',JSON.stringify([{Number:1},{Number:2},{Number:3}]));

  assert.deepEqual(await preview('printers'),{names:['Office','Labels'],default:'Office'});
  const printed = await preview('print-job',{...job,copies:2});
  assert.equal(printed.state,'completed',printed.message);
  assert.match(printed.message,/4 pages, 2 copies, A4 landscape at actual size/);
  await preview('export');
  assert.deepEqual(await service.input(1),await fs.readFile(path.join(service.folder,'exported.pdf')));
  assert.deepEqual(await service.arguments(1),['-d','Office','-t','PaperEdgeLandscape','-n','2','-o','collate=true','-o','media=A4','-o','print-scaling=none']);
  await preview('print-job',{...job,pages:'2-3',fitToPage:true});
  assert.deepEqual((await service.arguments(2)).slice(-6),['-P','2-3','-o','print-scaling=fit','-o','fit-to-page']);

  await assert.rejects(preview('print-job',{...job,pages:'5'}),/from 1 to 4/);
  await service.set('refuse','lp: Error - The printer or class does not exist.');
  await assert.rejects(preview('print-job',job),/does not exist\. Nothing was printed\. .*Save PDF…/);
  await service.remove('refuse');
  assert.equal(await service.jobs(),2);

  await service.set('states','job-printing|');
  const cancelled = preview('print-job',job);
  await assert.rejects(preview('print-job',job),/Wait for the job/);
  await service.waitForJob(3);
  await preview('cancel-print');
  assert.equal((await cancelled).state,'cancelled');
  assert.match(await service.log(),/^cancel Office-3$/m);

  // The user returns to the design while the job is in the queue.
  await service.set('states','job-printing|\naborted-by-system|Filter failed');
  const left = preview('print-job',job);
  await service.waitForJob(4);
  await preview('close');
  assert.equal(await left,undefined);
  assert.deepEqual(notices.map(n => n[0]),['error']);
  assert.match(notices[0][1],/gave up job Office-4.*Filter failed/);
});
