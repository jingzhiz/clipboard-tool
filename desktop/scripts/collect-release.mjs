#!/usr/bin/env node
// Copy Windows release deliverables from Cargo/Tauri's deep target directory
// to the repository-root `release/` folder for easy access.
import { createHash } from 'node:crypto';
import {
  cpSync,
  existsSync,
  mkdirSync,
  readFileSync,
  readdirSync,
  rmSync,
  statSync,
  writeFileSync,
} from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const desktopDir = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const repoRoot = resolve(desktopDir, '..');
const targetDir = join(desktopDir, 'src-tauri', 'target', 'release');
const bundleDir = join(targetDir, 'bundle', 'nsis');
const releaseDir = join(repoRoot, 'release');
const tauriConfig = JSON.parse(
  readFileSync(join(desktopDir, 'src-tauri', 'tauri.conf.json'), 'utf8'),
);
const version = tauriConfig.version;
if (typeof version !== 'string' || !/^\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?$/.test(version)) {
  console.error(`tauri.conf.json 中的版本号无效：${String(version)}`);
  process.exit(1);
}

const exeName = `ClipboardBridge_${version}_x64.exe`;
const exeSource = join(targetDir, 'clipboardbridge.exe');
if (!existsSync(exeSource)) {
  console.error(`找不到 Windows release 可执行文件：${exeSource}`);
  console.error('请先构建：在 desktop 下运行 npm run tauri build（或 npm run release:build）。');
  console.error('不要用裸 cargo build --release：未启用 tauri/custom-protocol 的产物会加载 devUrl，不能独立分发。');
  process.exit(1);
}

const setupName = `ClipboardBridge_${version}_x64-setup.exe`;
const setupSource = join(bundleDir, setupName);
if (!existsSync(setupSource)) {
  console.error(`找不到与版本 ${version} 匹配的 NSIS 安装包：${setupSource}`);
  console.error('请先构建：在 desktop 下运行 npm run tauri build。');
  process.exit(1);
}

mkdirSync(releaseDir, { recursive: true });
// Keep only this version's generated deliverables in release/. Never touch source or docs.
const generatedExe = /^(?:clipboardbridge|ClipboardBridge_\d+\.\d+\.\d+.*_(?:x64|x64-setup))\.exe$/i;
for (const name of readdirSync(releaseDir)) {
  if (generatedExe.test(name) && name !== exeName && name !== setupName) {
    rmSync(join(releaseDir, name), { force: true });
  }
}

const deliverables = [
  [exeSource, join(releaseDir, exeName)],
  [setupSource, join(releaseDir, setupName)],
];
for (const [source, destination] of deliverables) {
  cpSync(source, destination, { force: true });
}

const sha256 = (file) => createHash('sha256').update(readFileSync(file)).digest('hex');
const lines = deliverables.map(([, destination]) => {
  const name = destination.slice(releaseDir.length + 1);
  const size = statSync(destination).size;
  const digest = sha256(destination);
  console.log(`${name}  ${size} bytes  sha256=${digest}`);
  return `${digest}  ${name}`;
});
writeFileSync(join(releaseDir, 'SHA256SUMS.txt'), `${lines.join('\n')}\n`, 'ascii');
console.log(`已更新：${releaseDir}`);
