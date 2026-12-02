#!/usr/bin/env node
/**
 * Updates SHA-256 hashes in version.json and optionally publishes an atomic DPI release
 * bundle to a self-hosted relay server (/api/admin/dpi-releases/publish).
 *
 * Usage:
 *   node scripts/push-vds.mjs --hashes-only
 *   SCT_VDS_URL="https://your-relay.example.com" SCT_ADMIN_PASSWORD="..." node scripts/push-vds.mjs
 */

import fs from 'node:fs';
import path from 'node:path';
import http from 'node:http';
import https from 'node:https';
import crypto from 'node:crypto';
import { execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const __filename = fileURLToPath(import.meta.url);
const __dirname = path.dirname(__filename);
const ROOT_DIR = path.resolve(__dirname, '..');

const RELEASE_ASSETS = [
  'sctdpiservices.cs',
  'blacklist.txt',
  'app.manifest',
  'RULES.md'
];

function parseCliArgs(argv) {
  const args = {
    url: process.env.SCT_VDS_URL || '',
    password: process.env.SCT_ADMIN_PASSWORD || '',
    auditScript: process.env.SCT_AUDIT_SCRIPT || '',
    skipAudit: false,
    hashesOnly: false
  };
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a === '--url' && argv[i + 1]) {
      args.url = argv[++i];
    } else if (a === '--password' && argv[i + 1]) {
      args.password = argv[++i];
    } else if (a === '--skip-audit') {
      args.skipAudit = true;
    } else if (a === '--hashes-only') {
      args.hashesOnly = true;
    }
  }
  return args;
}

function sha256Hex(buf) {
  return crypto.createHash('sha256').update(buf).digest('hex').toLowerCase();
}

function requestJson(method, fullUrl, headers = {}, bodyObj = null, timeoutMs = 45000) {
  return new Promise((resolve, reject) => {
    const parsed = new URL(fullUrl);
    const transport = parsed.protocol === 'http:' ? http : https;
    const bodyStr = bodyObj !== null ? JSON.stringify(bodyObj) : null;
    const reqHeaders = {
      Accept: 'application/json',
      ...headers
    };
    if (bodyStr !== null) {
      reqHeaders['Content-Type'] = 'application/json; charset=utf-8';
      reqHeaders['Content-Length'] = Buffer.byteLength(bodyStr);
    }

    const req = transport.request(
      {
        hostname: parsed.hostname,
        port: parsed.port || (parsed.protocol === 'http:' ? 80 : 443),
        path: parsed.pathname + parsed.search,
        method,
        headers: reqHeaders,
        timeout: timeoutMs
      },
      (res) => {
        const chunks = [];
        res.on('data', (c) => chunks.push(c));
        res.on('end', () => {
          const raw = Buffer.concat(chunks).toString('utf8');
          let json = null;
          try {
            json = raw ? JSON.parse(raw) : null;
          } catch (_) {}
          resolve({ statusCode: res.statusCode || 0, raw, json });
        });
      }
    );

    req.on('timeout', () => {
      req.destroy(new Error(`İstek zaman aşımına uğradı: ${fullUrl}`));
    });
    req.on('error', reject);
    if (bodyStr !== null) req.write(bodyStr);
    req.end();
  });
}

async function main() {
  const opts = parseCliArgs(process.argv.slice(2));

  const versionPath = path.join(ROOT_DIR, 'version.json');
  const sourcePath = path.join(ROOT_DIR, 'sctdpiservices.cs');
  const blacklistPath = path.join(ROOT_DIR, 'blacklist.txt');
  const manifestPath = path.join(ROOT_DIR, 'app.manifest');

  if (!fs.existsSync(versionPath) || !fs.existsSync(sourcePath) || !fs.existsSync(blacklistPath) || !fs.existsSync(manifestPath)) {
    throw new Error('Gerekli kaynak dosyalar (version.json, sctdpiservices.cs, blacklist.txt, app.manifest) bulunamadı.');
  }

  const versionJson = JSON.parse(fs.readFileSync(versionPath, 'utf8').replace(/^\uFEFF/, ''));
  const buildId = String(versionJson.buildId || '').trim();
  const version = String(versionJson.version || '').trim();
  if (!buildId || !version) {
    throw new Error('version.json içinde version ve buildId alanları zorunludur.');
  }

  // Enforce encoding invariants before computing hashes
  const rawCs = fs.readFileSync(sourcePath, 'utf8').replace(/^\uFEFF/, '');
  if (!rawCs.includes(`APP_BUILD_ID = "${buildId}"`) || !rawCs.includes(`APP_VERSION = "${version}"`)) {
    throw new Error(`sctdpiservices.cs içindeki APP_BUILD_ID / APP_VERSION değerleri version.json (${version} / ${buildId}) ile eşleşmiyor!`);
  }
  fs.writeFileSync(sourcePath, '\uFEFF' + rawCs, 'utf8');

  const rawBlacklist = fs.readFileSync(blacklistPath, 'utf8').replace(/^\uFEFF/, '');
  fs.writeFileSync(blacklistPath, rawBlacklist, 'utf8');

  const filesPayload = {};
  const hashes = {};

  for (const relName of RELEASE_ASSETS) {
    const absPath = path.join(ROOT_DIR, relName);
    if (!fs.existsSync(absPath)) {
      if (relName !== 'RULES.md') {
        throw new Error(`Zorunlu sürüm dosyası eksik: ${relName}`);
      }
      continue;
    }
    const buf = fs.readFileSync(absPath);
    const hash = sha256Hex(buf);
    hashes[relName] = hash;
    filesPayload[relName] = {
      sha256: hash,
      size: buf.length,
      contentBase64: buf.toString('base64')
    };
  }

  const nextVersionJson = {
    ...versionJson,
    hashes
  };
  fs.writeFileSync(versionPath, JSON.stringify(nextVersionJson, null, 2) + '\n', 'utf8');

  if (!opts.skipAudit && opts.auditScript && fs.existsSync(opts.auditScript)) {
    console.log('🛡️ Structural audit çalıştırılıyor...');
    execFileSync(process.execPath, [opts.auditScript, ROOT_DIR], { stdio: 'inherit' });
  }

  console.log(`\n📦 DPI Sürüm Paketi Hazır: v${version} (${buildId})`);
  for (const [relName, hash] of Object.entries(hashes)) {
    console.log(`   - ${relName} (sha256: ${hash.slice(0, 12)}...)`);
  }

  if (opts.hashesOnly) {
    console.log('✅ version.json SHA-256 hash değerleri güncellendi (--hashes-only).');
    return;
  }

  const vdsBase = opts.url.replace(/\/+$/, '');
  if (!vdsBase || !opts.password) {
    throw new Error('Uzak sunucuya yayınlamak için SCT_VDS_URL (--url) ve SCT_ADMIN_PASSWORD (--password) zorunludur. Sadece hash güncellemek için --hashes-only kullanın.');
  }

  const statePath = path.join(ROOT_DIR, '.vds-release-state.json');

  console.log(`\n🚀 Relay sunucusuna pushlanıyor: ${vdsBase}/api/admin/dpi-releases/publish`);
  const publishResp = await requestJson(
    'POST',
    `${vdsBase}/api/admin/dpi-releases/publish`,
    { Authorization: `Bearer ${opts.password}` },
    {
      version,
      buildId,
      releasedAt: nextVersionJson.releasedAt || new Date().toISOString(),
      notes: nextVersionJson.notes || '',
      changelog: Array.isArray(nextVersionJson.changelog) ? nextVersionJson.changelog : [],
      files: filesPayload
    },
    60000
  );

  if (publishResp.statusCode !== 200 || !publishResp.json || !publishResp.json.ok) {
    const errDetail = (publishResp.json && publishResp.json.error) || publishResp.raw || `HTTP ${publishResp.statusCode}`;
    throw new Error(`DPI yayınlama başarısız: ${errDetail}`);
  }

  const verifyUrl = `${vdsBase}/dpi-releases/version.json?t=${Date.now()}`;
  const verifyResp = await requestJson('GET', verifyUrl, {}, null, 10000);
  if (verifyResp.statusCode !== 200 || !verifyResp.json || verifyResp.json.buildId !== buildId) {
    throw new Error(`Canlı sunucu doğrulaması başarısız (${verifyUrl}): HTTP ${verifyResp.statusCode}`);
  }
  for (const [relName, expectedHash] of Object.entries(hashes)) {
    const liveHash = verifyResp.json.hashes && verifyResp.json.hashes[relName];
    if (liveHash !== expectedHash) {
      throw new Error(`Canlı hash doğrulaması uyuşmadı (${relName}): beklenen ${expectedHash}, canlı ${liveHash}`);
    }
  }
  console.log(`✅ DPI sürümü yayınlandı ve canlı doğrulandı: ${vdsBase}/dpi-releases/version.json -> ${verifyResp.json.buildId}`);

  fs.writeFileSync(
    statePath,
    JSON.stringify(
      {
        lastPushedBuildId: buildId,
        version,
        pushedAt: new Date().toISOString(),
        vdsUrl: vdsBase,
        hashes
      },
      null,
      2
    ) + '\n',
    'utf8'
  );
  console.log('💾 Yerel .vds-release-state.json güncellendi.');
}

main().catch((err) => {
  console.error(`\n❌ [DPI PUSH HATASI] ${err && err.message ? err.message : err}`);
  process.exit(1);
});
