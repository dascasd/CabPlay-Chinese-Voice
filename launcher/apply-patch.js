'use strict';
// ============================================================================
// CabPlay 语音增强补丁应用器（就地改写 resources\app.asar）
//
// 由启动器调用：
//   CabPlay.exe apply-patch.js --dir="<CabPlay 目录>"      (ELECTRON_RUN_AS_NODE=1)
//
// 参数：
//   --dir=<目录>   指定 CabPlay 目录；不给则自动查找
//   --check        只比对版本，不写盘（已适配 0，未适配 1）
//   --dry-run      只报告要改什么，不写盘
//
// 退出码（启动器据此给用户提示）：
//   0  成功 / 已是最新（无需改动）
//   1  --check 时版本不一致
//   2  找不到 CabPlay
//   3  app.asar 结构不符合预期（缺文件）
//   4  补丁锚点找不到 → 官方代码大改，需要重新适配
//   5  没有写入权限（需要以管理员身份运行）
//   6  文件被占用（CabPlay 正在运行）
//   9  其他异常
// ============================================================================

// Electron 的 fs 会把 app.asar 当压缩包拦截，必须用 original-fs
let fs;
try { fs = require('original-fs'); } catch { fs = require('fs'); }
const path = require('path');
const crypto = require('crypto');

function _sha256(buf) { return crypto.createHash('sha256').update(buf).digest('hex'); }
function integrityOf(buf) {
  const blockSize = 4194304;
  const blocks = [];
  for (let i = 0; i < buf.length; i += blockSize) blocks.push(_sha256(buf.subarray(i, i + blockSize)));
  if (!blocks.length) blocks.push(_sha256(Buffer.alloc(0)));
  return { algorithm: 'SHA256', hash: _sha256(buf), blockSize, blocks };
}

const HERE = __dirname;
const PATCH_DIR = fs.existsSync(path.join(HERE, 'announceTurn.txt')) ? HERE : path.join(HERE, 'patch-data');
const MARKER = path.join(HERE, 'patched-version.txt');

// 打过补丁的判据：patch-data/speak.txt 里的一句独有注释。
// 只要 asar 里出现它，就说明这份 asar 已经是中文版。
const SENTINEL = '播报优先级队列';
const SENTINEL_BUF = Buffer.from(SENTINEL, 'utf8');

const EXE = 'CabPlay.exe';
const ASAR_REL = path.join('resources', 'app.asar');

// ---------------------------------------------------------------------------
// 找 CabPlay（绝不写死盘符/路径，全部运行时发现）
// ---------------------------------------------------------------------------
function looksLikeCabPlay(dir) {
  if (!dir) return false;
  try {
    return fs.existsSync(path.join(dir, EXE)) && fs.existsSync(path.join(dir, ASAR_REL));
  } catch { return false; }
}

function dirFromAsar(p) {
  // ...\CabPlay\resources\app.asar -> ...\CabPlay
  return path.dirname(path.dirname(p));
}

// CabPlay 每次启动都会写 %APPDATA%\CabPlay\instance.json，里面是它自己的绝对路径。
// 这是便携版/安装版都必定留下的痕迹，比注册表可靠。
function fromInstanceJson() {
  const p = path.join(process.env.APPDATA || '', 'CabPlay', 'instance.json');
  let j;
  try { j = JSON.parse(fs.readFileSync(p, 'utf8')); } catch { return null; }
  if (!j) return null;
  const cands = [];
  if (typeof j.exe === 'string') cands.push(path.dirname(j.exe));
  if (typeof j.dir === 'string') cands.push(dirFromAsar(j.dir));
  for (const c of cands) if (looksLikeCabPlay(c)) return c;
  return null;
}

// CabPlay 的日志里会带出 app.asar 的完整路径（栈回溯）
function fromAppLog() {
  const p = path.join(process.env.APPDATA || '', 'CabPlay', 'app.log');
  let t;
  try { t = fs.readFileSync(p, 'utf8'); } catch { return null; }
  const re = /([A-Za-z]:\\[^\r\n"']*?)\\resources\\app\.asar/g;
  const hits = [];
  let m;
  while ((m = re.exec(t)) !== null) hits.push(m[1]);
  for (let i = hits.length - 1; i >= 0; i--) if (looksLikeCabPlay(hits[i])) return hits[i];
  return null;
}

function fromConfig() {
  const files = [
    path.join(HERE, 'launcher.ini'),
    path.join(process.env.APPDATA || '', 'CabPlayVoice', 'launcher.ini'),
  ];
  for (const p of files) {
    try {
      if (fs.existsSync(p)) {
        const v = fs.readFileSync(p, 'utf8').replace(/^\uFEFF/, '').trim();
        if (looksLikeCabPlay(v)) return v;
      }
    } catch { }
  }
  return null;
}

function regInstallLocation() {
  for (const hive of ['HKCU', 'HKLM']) {
    for (const view of ['64', '32']) {
      // 只认 electron-builder 的 App-ID，但两种注册表视图都试
      const key = `${hive}\\Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\41601c43-6000-5b58-9039-bbdfb3baa6da`;
      try {
        const out = require('child_process').execFileSync(
          'reg', ['query', key, '/v', 'InstallLocation', '/reg:' + view],
          { encoding: 'utf8', windowsHide: true });
        const m = /InstallLocation\s+REG_\w+\s+(.+)/.exec(out);
        if (m) {
          const v = m[1].trim().replace(/^"|"$/g, '');
          if (looksLikeCabPlay(v)) return v;
        }
      } catch { }
    }
  }
  return null;
}

function fromLocalPrograms() {
  const base = path.join(process.env.LOCALAPPDATA || '', 'Programs');
  let ents = [];
  try { ents = fs.readdirSync(base, { withFileTypes: true }); } catch { return null; }
  for (const e of ents) {
    if (!e.isDirectory() || !/cabplay/i.test(e.name)) continue;
    const d = path.join(base, e.name);
    if (looksLikeCabPlay(d)) return d;
  }
  return null;
}

function scanForCabPlay(root, maxDepth) {
  if (!root) return null;
  let n = 0;
  const q = [[root, 0]];
  while (q.length && n < 4000) {
    const item = q.shift();
    const dir = item[0];
    const depth = item[1];
    n++;
    try { if (looksLikeCabPlay(dir)) return dir; } catch { }
    if (depth >= maxDepth) continue;
    let subs = [];
    try {
      subs = fs.readdirSync(dir, { withFileTypes: true })
        .filter((e) => e.isDirectory())
        .map((e) => path.join(dir, e.name));
    } catch { continue; }
    for (const s of subs) q.push([s, depth + 1]);
  }
  return null;
}

function findCabPlay() {
  const arg = process.argv.find((a) => a.startsWith('--dir='));
  const fromArgs = arg ? arg.slice(6).replace(/^"|"$/g, '') : null;
  const direct = [
    fromArgs,
    process.env.CABPLAY_DIR || null,
    fromConfig(),
    fromInstanceJson(),
    regInstallLocation(),
    fromAppLog(),
    fromLocalPrograms(),
    path.join(process.env.LOCALAPPDATA || '', 'Programs', 'CabPlay'),
    path.join(process.env.ProgramFiles || '', 'CabPlay'),
    path.join(process.env['ProgramFiles(x86)'] || '', 'CabPlay'),
  ];
  for (const c of direct) if (looksLikeCabPlay(c)) return c;

  // 启动器目录、上一级、上两级（覆盖 …\CabPlay-1.24.0\CabPlay 这种隔一层的布局）
  const roots = [HERE];
  let up = path.dirname(HERE);
  for (let i = 0; i < 2; i++) {
    if (!up || up === roots[roots.length - 1]) break;
    roots.push(up);
    const next = path.dirname(up);
    if (next === up) break;
    up = next;
  }
  for (const r of roots) {
    const hit = scanForCabPlay(r, 3);
    if (hit) return hit;
  }
  return null;
}

// ---------------------------------------------------------------------------
// asar 读写
// ---------------------------------------------------------------------------
function align(n, a) { return n + ((a - (n % a)) % a); }

function parseAsar(buf) {
  if (buf.length < 16) throw new Error('asar 太小，不是有效的 asar 文件');
  const headerBufLen = buf.readUInt32LE(4);
  const jsonLen = buf.readUInt32LE(12);
  if (!jsonLen || 16 + jsonLen > buf.length) throw new Error('asar 头部损坏');
  const header = JSON.parse(buf.toString('utf8', 16, 16 + jsonLen));
  const base = 8 + headerBufLen;
  return { buf, header, base };
}

function getFile(a, rel) {
  let n = a.header;
  for (const p of rel.split('/')) { n = n.files && n.files[p]; if (!n) return null; }
  if (n.unpacked || n.link) return null;
  return a.buf.subarray(a.base + Number(n.offset), a.base + Number(n.offset) + Number(n.size));
}

// 用「原 asar 的目录结构 + 被替换的文件内容」重新打包，保留 unpacked / link / integrity
function packAsar(a, replacement, additions) {
  const order = [];
  let offset = 0;
  // 按目录分组待新增的文件：'ui' -> Map('amap-lane.js' -> Buffer)
  const newByDir = new Map();
  for (const [rel, buf] of (additions || new Map())) {
    const dir = rel.includes('/') ? rel.slice(0, rel.lastIndexOf('/')) : '';
    if (!newByDir.has(dir)) newByDir.set(dir, new Map());
    newByDir.get(dir).set(rel.slice(rel.lastIndexOf('/') + 1), buf);
  }
  function walk(node, rel) {
    const out = {};
    for (const [name, e] of Object.entries(node.files || {})) {
      const r = rel + '/' + name;
      if (e.files) { out[name] = { files: walk(e, r) }; continue; }
      if (e.link) { out[name] = { link: e.link }; continue; }
      if (e.unpacked) {
        const x = { size: e.size, unpacked: true };
        if (e.executable !== undefined) x.executable = e.executable;
        out[name] = x;
        continue;
      }
      const key = r.replace(/^\/+/, '');
      const replaced = replacement[key] !== undefined;
      const buf = replaced
        ? replacement[key]
        : a.buf.subarray(a.base + Number(e.offset), a.base + Number(e.offset) + Number(e.size));
      const x = { size: buf.length };
      if (e.executable) x.executable = true;
      // 1.23.0 起会校验 integrity：改过的文件必须重算，没改的原样保留
      if (e.integrity) x.integrity = replaced ? integrityOf(buf) : e.integrity;
      x.offset = String(offset);
      out[name] = x;
      offset += buf.length;
      order.push(buf);
    }
    // 需要新增到这个目录的文件（如 ui/amap-lane.js）
    const dirKey = rel.replace(/^\/+/, '');
    const extra = newByDir.get(dirKey);
    if (extra) {
      for (const [name, buf] of extra) {
        if (out[name]) continue;
        out[name] = { size: buf.length, offset: String(offset) };
        offset += buf.length;
        order.push(buf);
      }
    }
    return out;
  }
  const header = { files: walk(a.header, '') };
  const s = JSON.stringify(header);
  const strLen = Buffer.byteLength(s, 'utf8');
  const al = align(strLen, 4);
  const hb = Buffer.alloc(8 + al);
  hb.writeUInt32LE(4 + al, 0);
  hb.writeInt32LE(strLen, 4);
  hb.write(s, 8, 'utf8');
  const sizeBuf = Buffer.alloc(8);
  sizeBuf.writeUInt32LE(4, 0);
  sizeBuf.writeUInt32LE(hb.length, 4);
  return Buffer.concat([sizeBuf, hb].concat(order));
}

// ---------------------------------------------------------------------------
// 补丁定义
// ---------------------------------------------------------------------------
const P = [];
const ADD = []; // 需要新增进 asar 的文件 { file, dataFile }
function block(file, from, to, dataFile) { P.push({ file: file, kind: 'block', from: [].concat(from), to: [].concat(to), dataFile: dataFile }); }
function insert(file, anchor, pos, dataFile) { P.push({ file: file, kind: 'insert', anchor: anchor, pos: pos, dataFile: dataFile }); }
function replace(file, from, to) { P.push({ file: file, kind: 'replace', from: from, to: to, dataFile: /\.txt$/.test(to) ? to : null }); }
function addFile(file, dataFile) { ADD.push({ file: file, dataFile: dataFile }); }

block('ui/app.js', '  function speak(text, onEnd0, {', '  function speakIn(lang, text, token, play, onEnd) {', 'speak.txt');
block('ui/app.js', '  let lastFirstTurn = null;', '  // ------------------------------------------------------------------ Video (YouTube, Twitch)', 'announceTurn.txt');
block('ui/app.js', '  // Ansage zum Einordnen', '  let navActive = false;', 'laneVoice-new.txt');
insert('ui/app.js', '  let onRouteSeen = false;', 'after', 'decls.txt');
insert('ui/app.js', '    naviEvents(m, offRoute);', 'after', 'offroute-safe.txt');
insert('ui/app.js', '    if (!m) return;\n    const t = telemetry || {};', 'before', 'arrival.txt');
insert('ui/app.js', '      laneSpoken.clear();', 'after', 'resets2.txt');
replace('updater.js', '  return installed && setup ? setup : zip;', '  return zip || setup;');
replace('ui/defaults.js', 'navVoice: false,', 'navVoice: true,');
replace('ui/defaults.js', 'curveWarn: false,', 'curveWarn: true,');
insert('ui/i18n-zh.js', 'window.CarI18nZh = function (translate) {', 'after', 'lanehelpers-zh.txt');
insert('ui/i18n-zh.js', '    "Bitte rechts einordnen.":', 'after', 'i18n-exact-zh.txt');
insert('ui/i18n-zh.js', '  const SENTENCES = [', 'after', 'i18n-sent-zh.txt');
insert('ui/i18n-zh-hant.js', 'window.CarI18nZhHant = function (translate) {', 'after', 'lanehelpers-hant.txt');
insert('ui/i18n-zh-hant.js', '    "Bitte rechts einordnen.":', 'after', 'i18n-exact-hant.txt');
insert('ui/i18n-zh-hant.js', '  const SENTENCES = [', 'after', 'i18n-sent-hant.txt');

// ---- 高德风格车道级导航：把「辅助驾驶」右侧的场景换成我们自己的页面 ----------------
// 只改一处 iframe 地址，不碰 382 KB 的 cluster.js：新页面说同一套 postMessage 协议。
replace('ui/app.js',
  'src="cluster.html?${escape(assistSceneQuery())}"',
  'src="amap-lane.html?${escape(assistSceneQuery())}"');
// 打开辅助驾驶就直接是全屏车道视图（原先默认「左地图 + 右场景」）
replace('ui/defaults.js', "assistLayout: 'split',", "assistLayout: 'scene',");
addFile('ui/amap-lane.html', 'add/amap-lane.html');
addFile('ui/amap-lane.js', 'add/amap-lane.js');

// 补丁数据一律按 LF 处理。
// 否则 Git 在 Windows 上检出成 CRLF 时，asm 内容（已归一化为 LF）永远匹配不上，
// 第二次运行会误判成"锚点找不到 / 需要重新适配"。
function readData(name) {
  let s = fs.readFileSync(path.join(PATCH_DIR, name), 'utf8');
  s = s.replace(/^\uFEFF/, '').replace(/\r\n/g, '\n');
  if (!s.endsWith('\n')) s += '\n'; // 必须换行结尾，否则插入后会和下一行粘连
  return s;
}

function applyPatch(content, p) {
  if (p.kind === 'replace') {
    const to = p.dataFile ? readData(p.dataFile) : p.to;
    if (content.includes(p.from)) {
      const out = content.split(p.from).join(to);
      return { ok: true, out: out, changed: out !== content };
    }
    if (content.includes(to)) return { ok: true, out: content, changed: false, skipped: true }; // 已打过
    return { ok: false, why: 'not found: ' + p.from.slice(0, 60) };
  }

  const data = readData(p.dataFile);

  if (p.kind === 'insert') {
    if (content.includes(data.trim().slice(0, 60))) return { ok: true, out: content, changed: false, skipped: true };
    const i = content.indexOf(p.anchor);
    if (i < 0) return { ok: false, why: 'anchor not found: ' + p.anchor.slice(0, 60) };
    let at;
    if (p.pos === 'before') at = i;
    else { const nl = content.indexOf('\n', i); at = nl < 0 ? content.length : nl + 1; }
    return { ok: true, out: content.slice(0, at) + data + content.slice(at), changed: true };
  }

  // block
  if (content.includes(data)) return { ok: true, out: content, changed: false, skipped: true };
  let from = null;
  for (const a of p.from) { if (content.includes(a)) { from = a; break; } }
  if (!from) return { ok: false, why: 'start not found: ' + p.from[0].slice(0, 60) };
  const i = content.indexOf(from);
  let to = null;
  for (const a of p.to) { if (content.indexOf(a, i) >= 0) { to = a; break; } }
  if (!to) return { ok: false, why: 'end not found: ' + p.to[0].slice(0, 60) };
  const j = content.indexOf(to, i);
  return { ok: true, out: content.slice(0, i) + data + content.slice(j), changed: true };
}

// ---------------------------------------------------------------------------
// 工具
// ---------------------------------------------------------------------------
function isPatchedFile(buf) {
  try { return buf.includes(SENTINEL_BUF); } catch { return false; }
}

function writeMarker(ver) {
  try {
    let old = '';
    if (fs.existsSync(MARKER)) old = fs.readFileSync(MARKER, 'utf8').trim();
    if (old !== ver) fs.writeFileSync(MARKER, ver, 'utf8');
  } catch { }
}

function errCode(e) {
  return (e && (e.code || e.errno)) || '';
}

function isPermErr(e) {
  const c = String(errCode(e));
  return c === 'EACCES' || c === 'EPERM' || c === 'EROFS';
}

function busyHint(dir) {
  let running = false;
  try {
    const { execFileSync } = require('child_process');
    const out = execFileSync('tasklist', ['/FI', 'IMAGENAME eq CabPlay.exe', '/NH'], { encoding: 'utf8', windowsHide: true });
    running = /CabPlay\.exe/i.test(out);
  } catch { }
  return running ? '（检测到 CabPlay 正在运行，请完全退出后重试）' : '';
}

// ---------------------------------------------------------------------------
// 主流程
// ---------------------------------------------------------------------------
async function main() {
  const argv = process.argv.slice(2);
  const has = (f) => argv.some((a) => a.toLowerCase() === f);
  const checkOnly = has('--check');
  const dryRun = has('--dry-run');

  const dirArg = argv.find((a) => a.startsWith('--dir='));
  const dir = (dirArg ? dirArg.slice(6).replace(/^"|"$/g, '') : null) || findCabPlay();
  if (!dir || !looksLikeCabPlay(dir)) {
    console.error('找不到 CabPlay 安装目录');
    process.exit(2);
  }

  const asarPath = path.join(dir, 'resources', 'app.asar');
  let raw;
  try { raw = fs.readFileSync(asarPath); }
  catch (e) { console.error('读取 app.asar 失败: ' + e.message); process.exit(isPermErr(e) ? 5 : 9); }

  const a = parseAsar(raw);
  const pkgBuf = getFile(a, 'package.json');
  if (!pkgBuf) { console.error('app.asar 里没有 package.json，结构不符合预期'); process.exit(3); }

  let ver = '?';
  try { ver = JSON.parse(pkgBuf.toString('utf8')).version || '?'; } catch { }

  const patchVer = fs.existsSync(MARKER) ? fs.readFileSync(MARKER, 'utf8').trim() : '';
  const wasPatched = isPatchedFile(raw);

  console.log('CabPlay: ' + dir);
  console.log('当前版本: ' + ver + '   已适配版本: ' + (patchVer || '(无)') + '   当前状态: ' + (wasPatched ? '中文版' : '官方原版'));

  if (checkOnly) {
    process.exit(wasPatched && ver === patchVer ? 0 : 1);
  }

  // 提取需要的文件
  const needFiles = Array.from(new Set(P.map((p) => p.file)));
  const texts = {};
  for (const f of needFiles) {
    const b = getFile(a, f);
    if (!b) { console.error('缺少文件: ' + f); process.exit(3); }
    texts[f] = b.toString('utf8').replace(/\r\n/g, '\n');
  }

  // 应用补丁
  let changedCount = 0;
  const failed = [];
  const changedFiles = {};
  for (const p of P) {
    const before = texts[p.file];
    const r = applyPatch(before, p);
    if (!r.ok) { failed.push(p.file + ' / ' + (p.dataFile || String(p.from).slice(0, 30)) + ': ' + r.why); continue; }
    texts[p.file] = r.out;
    if (r.changed) { changedCount++; changedFiles[p.file] = true; }
  }

  // 需要写进 asar 的页面文件：不存在则新增，存在且内容不同则替换，内容相同才跳过。
  // （早先只做「存在就跳过」，导致页面更新后永远打不进去。）
  const additions = new Map();   // 目录里还没有的文件
  const overrides = {};          // 已存在但内容需要更新的文件
  for (const spec of ADD) {
    try {
      const buf = fs.readFileSync(path.join(PATCH_DIR, spec.dataFile));
      const existing = getFile(a, spec.file);
      if (existing) {
        if (Buffer.compare(Buffer.from(existing), buf) === 0) continue; // 内容一致
        overrides[spec.file] = buf;
      } else {
        additions.set(spec.file, buf);
      }
      changedCount++;
    } catch (e) {
      failed.push(spec.file + '（读取页面文件失败）: ' + e.message);
    }
  }

  if (failed.length) {
    console.error('补丁失败 ' + failed.length + ' 处:');
    for (const f of failed) console.error('  ' + f);
    console.error('（官方代码已大改，需要重新适配）');
    process.exit(4);
  }

  // 没有变化：不碰文件（避免每次启动都重写 14MB 的 asar）
  if (changedCount === 0) {
    if (!wasPatched) {
      // 补丁全被判定成「已打过」但 sentinel 不在，理论上不会发生；保险起见提示
      console.log('注意：补丁显示已存在但未找到中文标记，可能 asar 被替换成了别的东西。');
    }
    writeMarker(ver);
    console.log('已是最新，无需改动。');
    process.exit(0);
  }

  if (dryRun) {
    console.log('将修改 ' + changedCount + ' 处（dry-run，未写盘）: ' +
      Object.keys(changedFiles).concat(Array.from(additions.keys())).concat(Object.keys(overrides)).join(', '));
    process.exit(0);
  }

  // 组装新 asar
  const replacement = {};
  for (const f of Object.keys(texts)) replacement[f] = Buffer.from(texts[f], 'utf8');
  for (const f of Object.keys(overrides)) replacement[f] = overrides[f];
  const out = packAsar(a, replacement, additions);

  // 写盘前自检：新 asar 必须能被解析、版本一致、中文标记在
  try {
    const v = parseAsar(out);
    const pv = JSON.parse(getFile(v, 'package.json').toString('utf8')).version;
    if (pv !== ver) throw new Error('版本不一致 ' + pv + ' != ' + ver);
    if (!isPatchedFile(out)) throw new Error('补丁标记缺失');
    if (!getFile(v, 'ui/app.js')) throw new Error('ui/app.js 丢失');
    for (const rel of additions.keys()) if (!getFile(v, rel)) throw new Error(rel + ' 未写入');
    for (const rel of Object.keys(overrides)) if (!getFile(v, rel)) throw new Error(rel + ' 未更新');
  } catch (e) {
    console.error('自检失败，已放弃写盘（原有文件未改动）: ' + e.message);
    process.exit(9);
  }

  // 写入权限探测（Program Files 下需要管理员）
  try {
    const fd = fs.openSync(asarPath, 'r+');
    fs.closeSync(fd);
  } catch (e) {
    console.error('没有写入权限: ' + asarPath);
    console.error('CabPlay 装在受保护的位置，请以管理员身份运行启动器。');
    process.exit(5);
  }

  // 备份策略：只把「真正的官方原版」存成 .bak，绝不拿已打补丁的副本冒充原版
  const bakPath = asarPath + '.bak';
  const verBak = asarPath + '.' + ver + '.bak';
  const preBak = asarPath + '.' + ver + '.pre-repatch.bak';
  try {
    if (!wasPatched) {
      if (!fs.existsSync(bakPath) || isPatchedFile(fs.readFileSync(bakPath))) {
        fs.copyFileSync(asarPath, bakPath);
        console.log('已备份官方原版: ' + path.basename(bakPath));
      }
      if (!fs.existsSync(verBak)) {
        fs.copyFileSync(asarPath, verBak);
        console.log('已备份官方原版: ' + path.basename(verBak));
      }
    } else {
      // 已经是中文版却还有补丁要打：这次改动前的副本另存，不动 .bak
      if (!fs.existsSync(preBak)) fs.copyFileSync(asarPath, preBak);
      if (fs.existsSync(bakPath) && isPatchedFile(fs.readFileSync(bakPath))) {
        console.log('提示: 现有 ' + path.basename(bakPath) + ' 是「已打补丁」的副本，不能用来还原原版。');
        console.log('      需要原版时请重新解压官方 zip 里的 resources\\app.asar。');
      }
    }
  } catch (e) {
    console.error('备份失败，已放弃写盘: ' + e.message);
    process.exit(isPermErr(e) ? 5 : 9);
  }

  // 原子替换
  const tmpOut = asarPath + '.new';
  try {
    fs.writeFileSync(tmpOut, out);
    fs.renameSync(tmpOut, asarPath);
  } catch (e) {
    try { if (fs.existsSync(tmpOut)) fs.unlinkSync(tmpOut); } catch { }
    if (isPermErr(e)) {
      console.error('写入 app.asar 失败: ' + e.message + busyHint(dir));
      process.exit(6);
    }
    console.error('写入 app.asar 失败: ' + e.message);
    process.exit(9);
  }

  writeMarker(ver);
  console.log('补丁已应用，版本 ' + ver + ' 已适配（共修改 ' + changedCount + ' 处）。');
  process.exit(0);
}

main().catch((e) => { console.error(e && e.stack ? e.stack : String(e)); process.exit(9); });
