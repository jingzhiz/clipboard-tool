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

const exeName = 'clipboardbridge.exe';
const exeSource = join(targetDir, exeName);
if (!existsSync(exeSource)) {
  console.error(`找不到 Windows release 可执行文件：${exeSource}`);
  console.error('请先构建：在 desktop 下运行 npm run tauri build（或 npm run release:build）。');
  console.error('不要用裸 cargo build --release：未启用 tauri/custom-protocol 的产物会加载 devUrl，不能独立分发。');
  process.exit(1);
}

const setupCandidates = existsSync(bundleDir)
  ? readdirSync(bundleDir).filter((name) => /^ClipboardBridge_.*_x64-setup\.exe$/i.test(name))
  : [];
if (setupCandidates.length === 0) {
  console.error(`找不到 NSIS 安装包：${bundleDir}\\ClipboardBridge_*_x64-setup.exe`);
  console.error('请先构建：在 desktop 下运行 npm run tauri build。');
  process.exit(1);
}
setupCandidates.sort(
  (a, b) => statSync(join(bundleDir, b)).mtimeMs - statSync(join(bundleDir, a)).mtimeMs,
);
const setupName = setupCandidates[0];
const setupSource = join(bundleDir, setupName);

mkdirSync(releaseDir, { recursive: true });
// Remove installer(s) from an older version so release/ only holds the current build.
for (const name of readdirSync(releaseDir)) {
  if (/^ClipboardBridge_.*_x64-setup\.exe$/i.test(name) && name !== setupName) {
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
