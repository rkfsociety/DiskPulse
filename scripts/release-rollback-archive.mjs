// Build only version-exact installer archives from trusted historical releases.
import { createHash } from 'node:crypto';
import { mkdir, readFile, writeFile } from 'node:fs/promises';
import { join } from 'node:path';

const migrationVersion = '0.1.41';
const canonical = /^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$/;
const assetVersion = /^DiskPulse-rollback-((?:0|[1-9]\d*)\.(?:0|[1-9]\d*)\.(?:0|[1-9]\d*))-Setup\.exe$/;
const maxBytes = 512 * 1024 * 1024;
const maxIndexBytes = 1024 * 1024;
export const rollbackIndexName = 'DiskPulse-rollback-index.json';
const parseVersion = value => typeof value === 'string' && canonical.test(value) ? value.split('.').map(BigInt) : null;
const compare = (left, right) => {
  const a = parseVersion(left), b = parseVersion(right);
  if (!a || !b) throw new Error('Invalid rollback archive version');
  for (let i = 0; i < 3; i++) {
    if (a[i] !== b[i]) return a[i] < b[i] ? -1 : 1;
  }
  return 0;
};
const archiveName = version => `DiskPulse-rollback-${version}-Setup.exe`;
const matchTag = tag => typeof tag === 'string' && tag.startsWith('v') && canonical.test(tag.slice(1)) ? tag.slice(1) : null;
const validCommit = value => typeof value === 'string' && /^[a-f0-9]{40}$/.test(value);
const isRecord = value => value && Number.isSafeInteger(value.size) && value.size > 0 &&
  value.size <= maxBytes && /^[a-f0-9]{64}$/.test(value.sha256) && validCommit(value.sourceCommit);
const same = (left, right) => left.size === right.size && left.sha256 === right.sha256 && left.sourceCommit === right.sourceCommit;
const neededVersion = version => compare(version, migrationVersion) >= 0;

export async function resolveTagCommit(github, owner, repo, tag, allowMissing = false) {
  let response;
  try {
    response = await github.rest.git.getRef({owner, repo, ref: `tags/${tag}`});
  } catch (error) {
    if (allowMissing && error.status === 404) return null;
    throw error;
  }
  if (response.data.ref !== `refs/tags/${tag}`) throw new Error(`Unexpected Git tag: ${tag}`);
  let object = response.data.object;
  for (let depth = 0; depth < 8; depth++) {
    if (!object || !validCommit(object.sha)) throw new Error(`Invalid tag object: ${tag}`);
    if (object.type === 'commit') return object.sha;
    if (object.type !== 'tag') throw new Error(`Tag is not a commit: ${tag}`);
    const tagged = await github.rest.git.getTag({owner, repo, tag_sha: object.sha});
    if (tagged.data.sha !== object.sha) throw new Error(`Annotated tag changed: ${tag}`);
    object = tagged.data.object;
  }
  throw new Error(`Unresolved tag: ${tag}`);
}

function assertReleaseCommit(release, tagCommits) {
  const version = matchTag(release.tag_name);
  const commit = tagCommits[version];
  if (!validCommit(commit) || release.target_commitish !== commit)
    throw new Error(`Release does not match exact Git tag commit: ${release.tag_name}`);
  return commit;
}
function assertAsset(owner, repo, release, asset, limit=maxBytes) {
  if (asset.state !== 'uploaded' || typeof asset.digest !== 'string' || !/^sha256:[a-f0-9]{64}$/.test(asset.digest))
    throw new Error(`Missing trusted digest: ${asset.name}`);
  const url = `https://github.com/${owner}/${repo}/releases/download/${release.tag_name}/${asset.name}`;
  if (!Number.isSafeInteger(asset.size) || asset.size < 1 || asset.size > limit || asset.browser_download_url !== url)
    throw new Error(`Invalid release asset: ${asset.name}`);
  return {size:asset.size, sha256:asset.digest.slice(7), url};
}
function assertIndex(owner, repo, release, json, tagCommits) {
  const targetCommit = assertReleaseCommit(release, tagCommits);
  if (!json || json.schema !== 1 || json.product !== 'DiskPulse' ||
      json.targetTag !== release.tag_name || json.targetCommit !== targetCommit || !Array.isArray(json.archives))
    throw new Error(`Invalid rollback provenance index: ${release.tag_name}`);
  const rows = new Map();
  for (const row of json.archives) {
    if (!isRecord(row) || !parseVersion(row.version) || row.sourceTag !== `v${row.version}` ||
        row.sourceCommit !== tagCommits[row.version] || row.assetName !== archiveName(row.version) ||
        compare(row.version, matchTag(release.tag_name)) >= 0 || rows.has(row.version))
      throw new Error(`Invalid rollback provenance row: ${release.tag_name}`);
    const asset = release.assets.filter(x => x.name === row.assetName);
    if (asset.length !== 1) throw new Error(`Missing provenance archive asset: ${row.assetName}`);
    const verified = assertAsset(owner, repo, release, asset[0]);
    if (verified.size !== row.size || verified.sha256 !== row.sha256)
      throw new Error(`Provenance index differs from actual archive asset: ${row.assetName}`);
    rows.set(row.version,row);
  }
  for (const asset of release.assets) {
    const match = assetVersion.exec(asset.name);
    if (match && !rows.has(match[1])) throw new Error(`Unindexed rollback archive: ${asset.name}`);
  }
  return rows;
}

export function planRollbackArchives({ owner, repo, version, refs, releases, pins, tagCommits, indexes }) {
  if (owner !== 'rkfsociety' || repo !== 'DiskPulse' || !parseVersion(version) ||
      compare(version, migrationVersion) < 0) throw new Error('Unexpected rollback archive repository/version');
  const expected = new Set();
  for (const [prior, pin] of Object.entries(pins)) {
    if (!parseVersion(prior) || compare(prior, migrationVersion) >= 0 || !isRecord(pin) ||
        pin.sourceCommit !== tagCommits[prior] || typeof pin.sidecarSha256 !== 'string' ||
        createHash('sha256').update(pin.sha256, 'utf8').digest('hex') !== pin.sidecarSha256)
      throw new Error(`Invalid legacy rollback pin: ${prior}`);
    expected.add(prior);
  }
  for (const ref of refs) {
    const prior = matchTag(ref.ref?.replace(/^refs\/tags\//, ''));
    if (prior && neededVersion(prior) && compare(prior, version) < 0) expected.add(prior);
  }
  const sources = new Map();
  function addCandidate(prior, release, asset, sourceCommit) {
    if (!expected.has(prior)) return;
    const verified = assertAsset(owner, repo, release, asset);
    const candidate = {prior, name:archiveName(prior), sourceCommit, ...verified};
    if (!isRecord(candidate) || sourceCommit !== tagCommits[prior]) throw new Error(`Invalid source provenance: ${prior}`);
    if (pins[prior] && !same(candidate, pins[prior]))
      throw new Error(`Rollback differs from its fixed historical pin: ${prior}`);
    const known = sources.get(prior);
    if (known && !same(known, candidate)) throw new Error(`Conflicting rollback bytes for ${prior}`);
    if (!known || asset.name === 'DiskPulse-Setup.exe') sources.set(prior, candidate);
  }
  for (const release of releases) {
    const released = matchTag(release.tag_name);
    if (!released || release.draft !== false || release.prerelease !== false || compare(released, version) > 0) continue;
    if (!Array.isArray(release.assets)) throw new Error('Missing release assets');
    const seen = new Set();
    for (const asset of release.assets) {
      if (seen.has(asset.name)) throw new Error(`Duplicate release asset: ${asset.name}`);
      seen.add(asset.name);
    }
    const carriesArchive = release.assets.some(x => assetVersion.test(x.name));
    const rows = carriesArchive ? assertIndex(owner, repo, release, indexes[release.tag_name], tagCommits) : new Map();
    if (expected.has(released) && compare(released, version) < 0) {
      const setup = release.assets.filter(x => x.name === 'DiskPulse-Setup.exe');
      if (setup.length !== 1) throw new Error(`Missing original setup: ${release.tag_name}`);
      addCandidate(released, release, setup[0], assertReleaseCommit(release, tagCommits));
    }
    for (const [prior,row] of rows) {
      if (!expected.has(prior)) throw new Error(`Archive for unexpected version: ${prior}`);
      const asset = release.assets.find(x => x.name === row.assetName);
      addCandidate(prior, release, asset, row.sourceCommit);
    }
  }
  for (const prior of expected) if (!sources.has(prior)) throw new Error(`Missing exact rollback archive for ${prior}`);
  return [...sources.values()].sort((a, b) => compare(a.prior, b.prior));
}

async function verifiedBytes(source, fetchAsset) {
  const response = await fetchAsset(source.url, {redirect:'follow', signal:AbortSignal.timeout(180_000)});
  if (!response.ok || !response.body) throw new Error(`Cannot fetch verified asset: ${response.status}`);
  const declared = response.headers.get('content-length');
  if (declared !== null && Number(declared) !== source.size) throw new Error('Response size differs');
  const hash = createHash('sha256');
  const chunks = [];
  let length = 0;
  for await (const part of response.body) {
    length += part.byteLength;
    if (length > source.size) throw new Error('Response exceeds exact size');
    hash.update(part); chunks.push(Buffer.from(part));
  }
  if (length !== source.size || hash.digest('hex') !== source.sha256)
    throw new Error('Downloaded asset differs from official bytes');
  return Buffer.concat(chunks,length);
}

export async function materializeRollbackArchives(plan, destination, fetchAsset = fetch) {
  await mkdir(destination, {recursive:false});
  for (const source of plan) {
    await writeFile(join(destination, source.name), await verifiedBytes(source, fetchAsset), {flag:'wx'});
  }
}

export async function prepareRollbackArchives({ github, owner, repo, version, commit, refs, releases, destination }) {
  if (!validCommit(commit)) throw new Error('Invalid target release commit');
  const pins = JSON.parse(await readFile(new URL('./rollback-legacy-pins.json', import.meta.url), 'utf8'));
  const required = ['0.1.35','0.1.36','0.1.37','0.1.38','0.1.39','0.1.40'];
  if (Object.keys(pins).length !== required.length || !required.every(prior => Object.hasOwn(pins, prior)))
    throw new Error('Legacy rollback pins are incomplete');
  const tagCommits = {};
  for (const ref of refs) {
    const prior = matchTag(ref.ref?.replace(/^refs\/tags\//, ''));
    if (prior && (required.includes(prior) || neededVersion(prior)) && compare(prior, version) <= 0)
      tagCommits[prior] = await resolveTagCommit(github, owner, repo, `v${prior}`);
  }
  const indexes = {};
  for (const release of releases) {
    const released = matchTag(release.tag_name);
    if (!released || release.draft !== false || release.prerelease !== false ||
        compare(released, version) > 0 || !release.assets.some(x=>assetVersion.test(x.name))) continue;
    const assets = release.assets.filter(x=>x.name===rollbackIndexName);
    if (assets.length !== 1) throw new Error(`Archive carrier lacks provenance index: ${release.tag_name}`);
    const source = assertAsset(owner,repo,release,assets[0],maxIndexBytes);
    indexes[release.tag_name] = JSON.parse((await verifiedBytes(source,fetch)).toString('utf8'));
  }
  const plan = planRollbackArchives({owner,repo,version,refs,releases,pins,tagCommits,indexes});
  await materializeRollbackArchives(plan,destination);
  const index = {schema:1, product:'DiskPulse', targetTag:`v${version}`,targetCommit:commit,
    archives:plan.map(source=>({version:source.prior,sourceTag:`v${source.prior}`,sourceCommit:source.sourceCommit,
      assetName:source.name,size:source.size,sha256:source.sha256}))};
  const data = Buffer.from(JSON.stringify(index,null,2)+'\n','utf8');
  if (data.length > maxIndexBytes) throw new Error('Rollback provenance index exceeds bound');
  await writeFile(join(destination,rollbackIndexName),data,{flag:'wx'});
  return plan;
}
