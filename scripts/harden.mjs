#!/usr/bin/env node
import { createHash, createPrivateKey, createPublicKey, sign } from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';

const PKCS8_ED25519_PREFIX = Buffer.from('302e020100300506032b657004220420', 'hex');

function parseArgs(argv) {
  const args = {};
  for (let i = 2; i < argv.length; i++) {
    const k = argv[i];
    if (k.startsWith('--') && i + 1 < argv.length && !argv[i + 1].startsWith('--')) {
      args[k.slice(2)] = argv[++i];
    } else if (k.startsWith('--')) {
      args[k.slice(2)] = 'true';
    }
  }
  return args;
}

function parsePrivateKey(raw) {
  const trimmed = raw.trim();
  if (trimmed.includes('BEGIN PRIVATE KEY')) {
    return createPrivateKey({ key: trimmed, format: 'pem', type: 'pkcs8' });
  }
  if (/^[0-9a-fA-F]{64}$/.test(trimmed)) {
    return createPrivateKey({
      key: Buffer.concat([PKCS8_ED25519_PREFIX, Buffer.from(trimmed, 'hex')]),
      format: 'der',
      type: 'pkcs8',
    });
  }
  const b64u = Buffer.from(trimmed, 'base64url');
  if (b64u.length === 32) {
    return createPrivateKey({
      key: Buffer.concat([PKCS8_ED25519_PREFIX, b64u]),
      format: 'der',
      type: 'pkcs8',
    });
  }
  const b64 = Buffer.from(trimmed, 'base64');
  if (b64.length === 32) {
    return createPrivateKey({
      key: Buffer.concat([PKCS8_ED25519_PREFIX, b64]),
      format: 'der',
      type: 'pkcs8',
    });
  }
  return createPrivateKey({ key: b64, format: 'der', type: 'pkcs8' });
}

function stripDebugArtifacts(root) {
  function walk(dir) {
    for (const ent of fs.readdirSync(dir, { withFileTypes: true })) {
      const full = path.join(dir, ent.name);
      if (ent.isDirectory()) {
        if (ent.name.endsWith('.dSYM')) {
          fs.rmSync(full, { recursive: true, force: true });
        } else {
          walk(full);
        }
      } else if (ent.isFile() && (ent.name.endsWith('.pdb') || ent.name.endsWith('.dbg'))) {
        fs.rmSync(full, { force: true });
      }
    }
  }
  walk(root);
}

function collectIntegrityTargets(root) {
  const out = [];
  function walk(dir) {
    for (const ent of fs.readdirSync(dir, { withFileTypes: true })) {
      const full = path.join(dir, ent.name);
      if (ent.isDirectory()) {
        walk(full);
      } else if (ent.isFile()) {
        const rel = path.relative(root, full).split(path.sep).join('/');
        if (rel === 'integrity.json' || rel === 'SHA256SUMS') continue;
        if (rel === 'fbmcp' || rel.endsWith('.dylib') || rel.endsWith('.so')) {
          out.push({ rel, full });
        }
      }
    }
  }
  walk(root);
  out.sort((a, b) => (a.rel < b.rel ? -1 : a.rel > b.rel ? 1 : 0));
  return out;
}

function getSigningKey() {
  const envKey = process.env.INTEGRITY_SIGNING_KEY?.trim();
  if (!envKey) {
    throw new Error('INTEGRITY_SIGNING_KEY environment variable is required.');
  }
  const privateKey = parsePrivateKey(envKey);
  const pubDer = createPublicKey(privateKey).export({ format: 'der', type: 'spki' });
  const pubRaw = pubDer.subarray(pubDer.length - 32);
  return {
    kid: process.env.INTEGRITY_KEY_ID?.trim() || 'ci-2026-01',
    privateKey,
    publicKeyHex: pubRaw.toString('hex'),
  };
}

const args = parseArgs(process.argv);
if (args['print-pubkey'] === 'true') {
  const { kid, publicKeyHex } = getSigningKey();
  console.log(JSON.stringify({ kid, publicKeyHex }));
  process.exit(0);
}

const dir = path.resolve(args.dir || '');
const version = args.version || '3.0.1';
if (!fs.existsSync(dir)) {
  throw new Error(`Stage directory does not exist: ${dir}`);
}

stripDebugArtifacts(dir);

const files = {};
for (const { rel, full } of collectIntegrityTargets(dir)) {
  const bytes = fs.readFileSync(full);
  files[rel] = {
    sha512: createHash('sha512').update(bytes).digest('base64url'),
    size: bytes.length,
  };
}

const { kid, privateKey } = getSigningKey();
const payload = {
  v: 1,
  product: 'fbmcp-w',
  version,
  kid,
  iat: Math.floor(Date.now() / 1000),
  files,
};
const payloadB64 = Buffer.from(JSON.stringify(payload), 'utf8').toString('base64url');
const signingInput = `FBMINT1.${payloadB64}`;
const sigB64 = sign(null, Buffer.from(signingInput, 'utf8'), privateKey).toString('base64url');
const manifest = {
  token: `${signingInput}.${sigB64}`,
  kid,
};
fs.writeFileSync(path.join(dir, 'integrity.json'), JSON.stringify(manifest, null, 2));
console.log(
  `Hardened fbmcp-w stage (${Object.keys(files).length} binary files signed, kid=${kid}).`,
);
