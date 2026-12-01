import test from 'node:test';
import assert from 'node:assert/strict';
import { promises as fs } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { execFile } from 'node:child_process';
import { promisify } from 'node:util';

// Generous: a freshly compiled, unsigned exe can stall on first launch while the runner scans it.
const run = promisify(execFile);
const root = fileURLToPath(new URL('../', import.meta.url));

test('installer launch reads real child results and preserves spaced owner paths', {skip:process.platform !== 'win32',timeout:180000}, async t => {
  const candidates = [
    process.env.NSIS_HOME && path.join(process.env.NSIS_HOME,'makensis.exe'),
    process.env['ProgramFiles(x86)'] && path.join(process.env['ProgramFiles(x86)'],'NSIS','makensis.exe'),
    process.env.ProgramFiles && path.join(process.env.ProgramFiles,'NSIS','makensis.exe'),
    ...(process.env.PATH||'').split(path.delimiter).filter(Boolean).map(dir=>path.join(dir,'makensis.exe')),
  ].filter(Boolean);
  let compiler;
  for (const candidate of candidates) {
    if (await fs.access(candidate).then(()=>true,()=>false)) { compiler=candidate; break; }
  }
  if (!compiler) {
    assert.notEqual(process.env.AWESOME_REQUIRE_NSIS,'1','packaging must provide the NSIS compiler for this regression');
    t.skip('Requires makensis.exe (NSIS_HOME, Program Files\\NSIS or PATH); run scripts/setup-windows.ps1.'); return;
  }
  const temporary = await fs.mkdtemp(path.join(os.tmpdir(),'awesome-installer-arguments-'));
  t.after(()=>fs.rm(temporary,{recursive:true,force:true}));
  const executable = path.join(temporary,'arguments.exe');
  await run(compiler,['/V2',`/DOUTPUT_FILE=${executable}`,path.join(root,'tests','fixtures','installer-arguments.nsi')],{windowsHide:true,timeout:30000});
  const source = await fs.readFile(path.join(root,'build','installer.nsh'),'utf8');
  const commands = [...source.matchAll(/!insertmacro AwesomeShellExecResult "runas"[^\r\n]*'([^']+)' \$0 \$1/g)].map(match=>match[1]);
  assert.equal(commands.length,2,'exercise both install and uninstall commands');
  for (const command of commands) {
    const raw = command.replaceAll('$\\"','"').replaceAll('$INSTDIR','C:\\Program Files\\Awesome Downloader');
    await run(executable,[raw],{windowsVerbatimArguments:true,windowsHide:true,timeout:30000});
  }
  const launcher = path.join(temporary,'launcher.exe');
  async function launch(child, args, legacy = false) {
    await run(compiler,['/V2',`/DOUTPUT_FILE=${launcher}`,`/DPROJECT_ROOT=${root}`,`/DCHILD_FILE=${child}`,`/DCHILD_ARGUMENTS=${args}`,...(legacy?['/DLEGACY_LAUNCH']:[]),path.join(root,'tests','fixtures','installer-launch.nsi')],{windowsHide:true,timeout:30000});
    return run(launcher,[],{windowsHide:true,timeout:30000});
  }
  // Exercise the production ShellExecuteEx/wait/GetExitCodeProcess macro.
  // "open" avoids elevation in tests; production uses the same code with "runas".
  await launch(executable,'/owner=$\\"C:\\Program Files\\Awesome Downloader$\\"');
  await assert.rejects(launch(executable,'/owner=invalid'),error=>error.code===2);
  await assert.rejects(launch(path.join(temporary,'missing.exe'),''),error=>error.code===99);
  // The previous launch instruction leaves $0 untouched even on success.
  await assert.rejects(launch(executable,'/owner=$\\"C:\\Program Files\\Awesome Downloader$\\"',true),error=>error.code===0x00070FD8);
  // Prove the regression harness rejects the exact original quoting defect.
  await assert.rejects(run(executable,['"/owner=C:\\Program Files\\Awesome Downloader"'],{windowsVerbatimArguments:true,windowsHide:true,timeout:30000}),error=>error.code===2);
});
