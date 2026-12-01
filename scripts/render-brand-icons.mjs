// Regenerate the shipped icons from the master SVG. See docs/design/handoff.md.
import fs from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { createRequire } from 'node:module';

const require = createRequire(import.meta.url);
const { chromium } = require(process.argv[2] ? path.resolve(process.argv[2]) : 'playwright');
const dir = fileURLToPath(new URL('../src/Orchestra.Portal/portal/public/icons/', import.meta.url));
const source = await fs.readFile(path.join(dir, 'orchestra.svg'), 'utf8');
const sizes = [16, 20, 24, 32, 40, 48, 64, 128, 192, 256, 512, 1024];
const png = new Map();
const browser = await chromium.launch();
try {
  const page = await browser.newPage();
  async function render(size, fullBleed = false) {
    const data = await page.evaluate(async ({ source, size, fullBleed }) => {
      const svg = new DOMParser().parseFromString(source, 'image/svg+xml');
      svg.documentElement.setAttribute('width', size); svg.documentElement.setAttribute('height', size);
      if (fullBleed) {
        const tile = svg.getElementById('tile');
        for (const [k,v] of Object.entries({ x: 0, y: 0, width: 128, height: 128, rx: 0 })) tile.setAttribute(k, v);
      } else if (size <= 32) {
        svg.getElementById('mark').setAttribute('transform', 'translate(64 64) scale(1.12) translate(-64 -64)');
      }
      const im = new Image(); im.src = 'data:image/svg+xml;charset=utf-8,' + encodeURIComponent(new XMLSerializer().serializeToString(svg));
      await im.decode(); const canvas = document.createElement('canvas'); canvas.width = canvas.height = size;
      canvas.getContext('2d').drawImage(im, 0, 0); return canvas.toDataURL('image/png').split(',')[1];
    }, { source, size, fullBleed });
    return Buffer.from(data, 'base64');
  }
  for (const size of sizes) png.set(size, await render(size));
  for (const size of [192, 512]) await fs.writeFile(path.join(dir, `orchestra-${size}.png`), png.get(size));
  await fs.writeFile(path.join(dir, 'orchestra-maskable-512.png'), await render(512, true));
  await fs.writeFile(path.join(dir, 'orchestra-touch-180.png'), await render(180, true));
} finally { await browser.close(); }

// PNG frames in ICO: Windows picks a native frame instead of scaling a 256px music-era icon down.
const icoSizes = [16, 20, 24, 32, 40, 48, 64, 128, 256];
const header = Buffer.alloc(6 + icoSizes.length * 16);
header.writeUInt16LE(1, 2); header.writeUInt16LE(icoSizes.length, 4);
let offset = header.length;
icoSizes.forEach((s, i) => {
  const at = 6 + i * 16; header[at] = header[at + 1] = s % 256;
  header.writeUInt16LE(1, at + 4); header.writeUInt16LE(32, at + 6);
  header.writeUInt32LE(png.get(s).length, at + 8); header.writeUInt32LE(offset, at + 12); offset += png.get(s).length;
});
await fs.writeFile(path.join(dir, 'orchestra.ico'), Buffer.concat([header, ...icoSizes.map(s => png.get(s))]));

const chunks = Object.entries({ icp4:16, icp5:32, icp6:64, ic07:128, ic08:256, ic09:512, ic10:1024, ic11:32, ic12:64, ic13:256, ic14:512 }).map(([type, s]) => {
  const h = Buffer.alloc(8); h.write(type); h.writeUInt32BE(h.length + png.get(s).length, 4); return Buffer.concat([h, png.get(s)]);
});
const icns = Buffer.alloc(8); icns.write('icns'); icns.writeUInt32BE(8 + chunks.reduce((n, c) => n + c.length, 0), 4);
await fs.writeFile(path.join(dir, 'orchestra.icns'), Buffer.concat([icns, ...chunks]));
