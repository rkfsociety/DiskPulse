import test from 'node:test';
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { mkdtemp, readFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { materializeRollbackArchives, planRollbackArchives, resolveTagCommit } from '../scripts/release-rollback-archive.mjs';

const owner = 'rkfsociety', repo = 'DiskPulse';
const data = Buffer.from('official setup bytes');
const record = bytes => ({size: bytes.length, sha256: createHash('sha256').update(bytes).digest('hex')});
const tagCommits = {'0.1.40':'a'.repeat(40),'0.1.41':'b'.repeat(40)};
const pin = {sourceCommit:tagCommits['0.1.40'], ...record(data), sidecarSha256: createHash('sha256').update(record(data).sha256, 'utf8').digest('hex')};
const asset = (tag, name, bytes = data) => ({
  name, state: 'uploaded', size: bytes.length, digest: `sha256:${record(bytes).sha256}`,
  browser_download_url: `https://github.com/${owner}/${repo}/releases/download/${tag}/${name}`
});
const release = (tag, assets, draft = false) => ({tag_name: tag, target_commitish:tagCommits[tag.slice(1)], draft, prerelease: false, assets});
const legacyName = 'DiskPulse-rollback-0.1.40-Setup.exe';
const normal = 'DiskPulse-Setup.exe';
const old = release('v0.1.40', [asset('v0.1.40', normal)]);
const migrated = release('v0.1.41', [asset('v0.1.41', normal), asset('v0.1.41', legacyName)]);
const provenance = {schema:1,product:'DiskPulse',targetTag:'v0.1.41',targetCommit:tagCommits['0.1.41'],archives:[{version:'0.1.40',sourceTag:'v0.1.40',sourceCommit:pin.sourceCommit,assetName:legacyName,...record(data)}]};
const opts = releases => ({
  owner, repo, version: '0.1.42', refs: [{ ref: 'refs/tags/v0.1.41' }],
  releases, pins: {'0.1.40': pin}, tagCommits, indexes:{'v0.1.41':provenance}
});

test('missing historical release is replaced by the exact published archive', () => {
  const plan = planRollbackArchives(opts([migrated]));
  assert.deepEqual(plan.map(x => x.prior), ['0.1.40', '0.1.41']);
  assert.equal(plan[0].name, legacyName);
  assert.equal(plan[0].sha256, pin.sha256);
  assert.equal(plan[1].size, pin.size);
});

test('historical original and carried archive must agree', () => {
  const changed = release('v0.1.41', [asset('v0.1.41', normal), asset('v0.1.41', legacyName, Buffer.from('changed'))]);
  assert.throws(() => planRollbackArchives(opts([old, changed])));
  assert.deepEqual(planRollbackArchives(opts([old, migrated])).map(x => x.prior), ['0.1.40','0.1.41']);
});

test('missing migrated release fails closed, as do wrong URLs, drafts or duplicate assets', () => {
  assert.throws(() => planRollbackArchives(opts([old])));
  assert.throws(() => planRollbackArchives(opts([old, release('v0.1.41', migrated.assets, true)])));
  const wrong = {...migrated.assets[0], browser_download_url: 'https://example.com/other.exe'};
  assert.throws(() => planRollbackArchives(opts([old, release('v0.1.41',[wrong,migrated.assets[1]])])));
  assert.throws(() => planRollbackArchives(opts([old, release('v0.1.41',[...migrated.assets, migrated.assets[1]])])));
  assert.throws(() => planRollbackArchives(opts([old, release('v0.1.41',[{...migrated.assets[0],digest:null},migrated.assets[1]])])));
});

test('materialization verifies exact bytes, not just asset names', async () => {
  const root = await mkdtemp(join(tmpdir(), 'diskpulse-release-archive-'));
  try {
    const plan = planRollbackArchives(opts([migrated]));
    const out = join(root, 'archives');
    await materializeRollbackArchives(plan, out, async () => new Response(data));
    assert.deepEqual(await readFile(join(out, plan[0].name)), data);
    await assert.rejects(materializeRollbackArchives(plan, join(root, 'wrong'), async () => new Response(Buffer.alloc(data.length, 32))));
  } finally { await rm(root,{recursive:true,force:true}); }
});

test('provenance binds exact source and carrier commits', () => {
  const options = opts([migrated]);
  assert.throws(() => planRollbackArchives({...options,indexes:{}}));
  assert.throws(() => planRollbackArchives({...options,tagCommits:{...tagCommits,'0.1.40':'c'.repeat(40)}}));
  assert.throws(() => planRollbackArchives(opts([{...migrated,target_commitish:'main'}])));
  assert.throws(() => planRollbackArchives({...options,indexes:{'v0.1.41':{...provenance,archives:[{...provenance.archives[0],sourceCommit:'c'.repeat(40)}]}}}));
  assert.throws(() => planRollbackArchives({...options,indexes:{'v0.1.41':{...provenance,archives:[{...provenance.archives[0],sha256:'c'.repeat(64)}]}}}));
});
test('exact tag resolution rejects wrong refs and resolves annotated tag', async () => {
  const tag='v0.1.41', commit=tagCommits['0.1.41'], annotated='d'.repeat(40);
  const github={rest:{git:{getRef:async()=>({data:{ref:'refs/tags/'+tag,object:{type:'commit',sha:commit}}})}}};
  assert.equal(await resolveTagCommit(github,owner,repo,tag),commit);
  github.rest.git.getRef=async()=>({data:{ref:'refs/tags/'+tag,object:{type:'tag',sha:annotated}}});
  github.rest.git.getTag=async()=>({data:{sha:annotated,object:{type:'commit',sha:commit}}});
  assert.equal(await resolveTagCommit(github,owner,repo,tag),commit);
  github.rest.git.getRef=async()=>({data:{ref:'refs/tags/v0.1.40',object:{type:'commit',sha:commit}}});
  await assert.rejects(resolveTagCommit(github,owner,repo,tag));
  github.rest.git.getRef=async()=>{throw Object.assign(new Error('missing'),{status:404})};
  assert.equal(await resolveTagCommit(github,owner,repo,tag,true),null);
  await assert.rejects(resolveTagCommit(github,owner,repo,tag));
});
