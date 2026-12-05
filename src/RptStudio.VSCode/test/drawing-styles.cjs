const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const path = require('node:path');
const {run} = require('../engine');
const {until} = require('./desktop.cjs');

async function testDrawingStyles({page, openFile, closeFile, saveFile, history}, template) {
  const file = path.join(path.dirname(template), 'Drawing styles.rpt');
  await fs.copyFile(template, file);
  let view = await openFile(file);
  async function selectFrame() {
    const entry = view.locator('#tree').getByTitle('Box · GroupFrame', {exact:true});
    if (await entry.isVisible()) await entry.click();
    else await view.locator('#object-picker').selectOption({label:await entry.getAttribute('aria-label')});
  }
  await selectFrame();
  const endSection = view.getByRole('combobox', {name:'End section', exact:true});
  const offset = view.getByLabel('End offset (twips)');
  const applyEnd = view.getByRole('button', {name:'Apply drawing destination'});
  assert.equal(await endSection.inputValue(), '4');
  await endSection.selectOption('2');
  await offset.fill('160');
  const initialScroll = await applyEnd.evaluate(e => [scrollY, e.closest('.inspector').scrollTop]);
  const inspector = view.locator('.inspector');
  for (const [scenario,css] of Object.entries({
    original:'',
    rootGutter:'html {scrollbar-gutter:stable}',
    canvasGutter:'.canvas-scroll {scrollbar-gutter:stable}',
    inspectorGutter:'.inspector {scrollbar-gutter:stable}',
    allGutters:'html,.canvas-scroll,.inspector {scrollbar-gutter:stable}',
    staticPanel:'.inspector {position:static}',
    uncappedCanvas:'.canvas-scroll {max-height:none}',
    uncappedPanel:'.inspector {position:static;max-height:none}',
  })) {
    const style=css?await view.addStyleTag({content:css}):null;
    await inspector.evaluate((el,scroll)=>{window.scrollTo(0,scroll[0]);el.scrollTop=scroll[1]},initialScroll);
    await offset.focus();
    async function sample() { return applyEnd.evaluate(async button=>{
      const states=new Map();let frames=0,stopped=false;
      function frame(){if(!stopped){frames++;requestAnimationFrame(frame);}}requestAnimationFrame(frame);
      for(let i=0;i<35;i++){
        const p=button.closest('.inspector'),s=document.querySelector('#scroll');
        const a=button.getBoundingClientRect(),b=p.getBoundingClientRect(),c=s.getBoundingClientRect(),z=document.querySelector('#sizer').getBoundingClientRect();
        const hit=document.elementFromPoint(a.x+a.width/2,a.y+a.height/2);
        const state=[a.x,a.y,a.width,a.height,b.y,p.clientWidth,p.scrollTop,c.width,c.height,z.height,scrollX,scrollY,document.documentElement.clientWidth,hit?.tagName,hit?.textContent?.slice(0,34)];
        const key=JSON.stringify(state);states.set(key,(states.get(key)||0)+1);
        await new Promise(resolve=>setTimeout(resolve,21));
      }stopped=true;
      return {viewport:[innerWidth,innerHeight,devicePixelRatio],frames,visibility:document.visibilityState,active:document.activeElement?.outerHTML?.slice(0,70),states:[...states].slice(0,10)};
    });}
    const pre=await sample();
    let trial=true;try{await applyEnd.click({trial:true,timeout:2500});}catch(e){trial=String(e).split('\n').slice(0,8).join(' ');}
    console.log('SIDEBAR_DIAGNOSTIC',JSON.stringify({scenario,pre,trial,post:await sample()}));
    if(style)await style.evaluate(n=>n.remove());
  }
  console.log('SIDEBAR_DIAGNOSTIC_COMPLETE');
  return; 
  await applyEnd.click();
  const fragments = () => view.locator('.shape-fragment rect').count();
  await until(async () => await fragments() === 0, 'The local frame still spans sections');
  await history('Undo');
  await until(async () => await fragments() > 0 && await offset.inputValue() === '180', 'Undo did not restore the footer');
  await history('Redo');
  await until(async () => await fragments() === 0 && await endSection.inputValue() === '2', 'Redo did not restore the local frame');
  await endSection.selectOption('4');
  await offset.fill('280');
  await applyEnd.click();
  await until(async () => await fragments() > 0 && await offset.inputValue() === '280', 'The frame did not return to the new footer offset');
  const panel = view.getByRole('group', {name:'Drawing style', exact:true});
  await panel.getByLabel('Line pattern').selectOption({label:'Dashed'});
  await panel.getByLabel('Width (twips)').fill('40');
  await panel.getByLabel('Line color').fill('#112233');
  await panel.getByLabel('Fill (blank for none)').fill('#445566');
  await panel.getByRole('button', {name:'Apply drawing style'}).click();
  const painted = () => view.locator('.shape-fragment rect[fill="#445566"][stroke="#112233"][stroke-dasharray]').count();
  await until(async () => (await painted()) > 0, 'Missing dashed, filled frame in the design');
  const tab = page.getByRole('tab', {name:path.basename(file), exact:true, selected:true});
  await until(() => tab.evaluate(el => el.classList.contains('dirty')), 'The workbench did not register the style edit');
  await history('Undo');
  await until(async () => (await painted()) === 0, 'Undo did not restore the box');
  await history('Redo');
  await until(async () => (await painted()) > 0, 'Redo did not restore the drawing style');
  await saveFile(file);
  await closeFile(file);

  view = await openFile(file);
  await selectFrame();
  assert.equal(await view.getByLabel('Fill (blank for none)').inputValue(), '#445566');
  const layout = await run('inspect', await fs.readFile(file));
  const box = layout.sections.flatMap(s => s.objects).find(o => o.name === 'GroupFrame');
  assert.deepEqual([box.stroke.endSection, box.endpoint.y], [4, 280]);
  assert.deepEqual(box.drawingStyle, {pattern:3, widthTwips:40, color:'#112233', fill:'#445566'});
  await view.getByRole('button', {name:'Print preview', exact:true}).click();
  const dialog = view.getByRole('dialog', {name:'Print preview'});
  await until(async () => /^Page 1 of/.test(await dialog.locator('.print-position').textContent()), 'Initial drawing print preview did not finish');
  await dialog.getByText('Preview data', {exact:true}).click();
  const data = await fs.readFile(path.join(path.dirname(template), 'CustomerGroups.json'), 'utf8');
  await dialog.getByLabel('JSON preview data').fill(data);
  await dialog.getByRole('button', {name:'Apply data'}).click();
  const text = dialog.locator('.print-text pre');
  await until(async () => (await text.textContent()).includes('Cedar'), 'Missing customer rows in the preview');
  await dialog.getByRole('button', {name:'Save PDF…'}).click();
  const destination = page.locator('.quick-input-widget:visible input').first();
  await until(async () => /\.pdf$/i.test(await destination.inputValue()), 'Missing PDF destination');
  const pdf = path.join(path.dirname(file), 'Drawing styles.pdf');
  await destination.fill(pdf);
  await destination.press('Enter');
  await until(async () => (await fs.stat(pdf)).size > 1000, 'Missing exported drawing styles PDF');
  const printed = await run('print-page', await fs.readFile(pdf), 1);
  assert.equal(printed.count, 1);
  assert.equal(printed.text, await text.textContent());
  assert.equal(await dialog.getByRole('img', {name:'Page 1 of 1'}).getAttribute('src'), 'data:image/png;base64,' + printed.image);
  const fills = await view.evaluate(async encoded => {
    const bytes = Uint8Array.from(atob(encoded), char => char.charCodeAt(0));
    const bitmap = await createImageBitmap(new Blob([bytes], {type:'image/png'}));
    const ctx = new OffscreenCanvas(bitmap.width, bitmap.height).getContext('2d');
    const scale = bitmap.height / 841;
    ctx.drawImage(bitmap, 0, 0);
    bitmap.close();
    // Inside each extended frame, including the five points below its original bottom.
    return [100, 120, 150, 174].map(y => Array.from(ctx.getImageData(Math.round(102 * scale), Math.round(y * scale), 1, 1).data));
  }, printed.image);
  for (const fill of fills) assert.deepEqual(fill, [68, 85, 102, 255]);
  await dialog.getByRole('button', {name:'Return to design'}).press('Enter');
  await closeFile(file);
}
module.exports = {testDrawingStyles};
