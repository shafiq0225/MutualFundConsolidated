import fs from 'node:fs';
import path from 'node:path';

const distIndexPath = path.resolve(process.cwd(), 'dist/mutualfund-shell-web/browser/index.html');
if (!fs.existsSync(distIndexPath)) {
  console.log('[stamp-deploy] dist/mutualfund-shell-web/browser/index.html not found; skipping.');
  process.exit(0);
}

const now = new Date();
const utcIso = now.toISOString().replace(/\.\d{3}Z$/, 'Z');

const istDate = new Date(now.getTime() + 5.5 * 60 * 60 * 1000);
const months = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
const pad = (n) => String(n).padStart(2, '0');
const h24 = istDate.getUTCHours();
const ampm = h24 >= 12 ? 'PM' : 'AM';
const h12 = h24 % 12 || 12;
const istLabel = `${pad(istDate.getUTCDate())} ${months[istDate.getUTCMonth()]} ${istDate.getUTCFullYear()}, ${pad(h12)}:${pad(istDate.getUTCMinutes())}:${pad(istDate.getUTCSeconds())} ${ampm} IST`;

let html = fs.readFileSync(distIndexPath, 'utf8');
html = html.replace(/\s*<meta\s+name="ui-deployed-at-(?:utc|ist)"[^>]*>\s*/gi, '\n');

const metaTags =
  `  <meta name="ui-deployed-at-utc" content="${utcIso}">\n` +
  `  <meta name="ui-deployed-at-ist" content="${istLabel}">\n`;

html = html.replace('</head>', `${metaTags}</head>`);
html = html.replace(
  /<shell-root(?:\s+data-ui-deployed-at(?:-(?:utc|ist))?="[^"]*")*/i,
  `<shell-root data-ui-deployed-at="${istLabel}" data-ui-deployed-at-utc="${utcIso}"`
);

fs.writeFileSync(distIndexPath, html, 'utf8');
console.log(`[stamp-deploy] Stamped UI deployment metadata: ${istLabel} (${utcIso})`);
