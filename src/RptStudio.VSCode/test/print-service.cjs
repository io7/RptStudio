const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const os = require('node:os');
const path = require('node:path');

const commands = ['lp','lpstat','lpoptions','cancel'];

// Puts the stand-in print service first on PATH for this process and the editors that it starts. No job can reach
// a printer: the system's own commands come later on PATH, and CUPS_SERVER names a port where nothing listens.
async function installPrintService(folder) {
  for (const name of commands) {
    await fs.copyFile(path.resolve(__dirname,'../../../tests/fixtures/print-service.sh'),path.join(folder,name));
    await fs.chmod(path.join(folder,name),0o700);
  }
  const at = name => path.join(folder,name);
  const read = name => fs.readFile(at(name),'utf8').catch(() => '');
  const service = {
    folder,
    env:{PATH:folder+path.delimiter+process.env.PATH, CUPS_SERVER:'127.0.0.1:9'},
    set:(name,text) => fs.writeFile(at(name),text+'\n'),
    remove:name => fs.rm(at(name),{force:true}),
    log:() => read('log'),
    jobs:async () => Number(await read('jobs')),
    arguments:async job => (await read('job-'+job+'.arguments')).split('\n').slice(0,-1),
    input:job => fs.readFile(at('job-'+job+'.pdf')),
    async waitForJob(job) {
      const end = Date.now()+30000;
      while (!(await read('log')).split('\n').some((line,i,all) => line.startsWith('lpstat -l') && all.slice(0,i).filter(l => l.startsWith('lp ')).length >= job)) {
        assert.ok(Date.now() < end,'Job '+job+' did not reach the queue');
        await new Promise(resolve => setTimeout(resolve,50));
      }
    }
  };
  await service.set('printers','Office\nLabels');
  await service.set('default','Office');
  await service.set('sizes','*Letter A4 A4.Fullbleed A5');
  await service.set('states','job-completed-successfully|');
  return service;
}

async function printService(t) {
  const service = await installPrintService(await fs.mkdtemp(path.join(os.tmpdir(),'rptstudio-print-service-')));
  const before = {PATH:process.env.PATH,CUPS_SERVER:process.env.CUPS_SERVER};
  Object.assign(process.env,service.env);
  t.after(async () => {
    for (const [name,value] of Object.entries(before)) if (value === undefined) delete process.env[name]; else process.env[name] = value;
    await fs.rm(service.folder,{recursive:true,force:true});
  });
  return service;
}

module.exports = {installPrintService,printService};
