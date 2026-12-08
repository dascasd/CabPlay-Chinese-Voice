// 高德风格车道级导航场景 —— 替换 CabPlay「辅助驾驶」右侧的 cluster.html?embed=assist
//
// 协议与 CabPlay 的原生场景完全一致（ui/app.js 的 assistEmit / window.message）：
//   收：{ assist: 'settings' | 'telemetry' | 'state' | 'traffic' | 'lights' | 'frame', data }
//   发：{ assistReady: 1 }
//
// 数据全部来自 CabPlay 自己：
//   state.road   前方路线点 [[x,z],…]（世界坐标，最多 260 点）
//   state.lanes  { lane, own, pos }        当前车道 / 本路车道数
//   state.advice { lanes, mask, lane, dist } 车道路由建议（mask 第 i 位 = 第 i 条车道可通往目的地）
//   state.nav    { arrow(HTML), dist, road, eta } 转向提示（arrow 直接是图标 HTML）
//   telemetry    { x, z, speedKmh, … }
'use strict';

(function () {
  const params = new URLSearchParams(location.search);
  const standalone = window.parent === window;      // 直接在浏览器里打开（看样式用）
  const canvas = document.getElementById('scene');
  const ctx = canvas.getContext('2d');
  const elBanner = document.getElementById('banner');
  const elIco = elBanner.querySelector('.ico');
  const elDist = elBanner.querySelector('.dist');
  const elRoad = elBanner.querySelector('.road');
  const elLanes = document.getElementById('lanes');
  const elCap = elLanes.querySelector('.cap');
  const elHint = document.getElementById('hint');
  const elWait = document.getElementById('wait');

  const LANE_W = 3.7;        // 一条车道宽（米，ETS2 近似值）
  const MIRROR = 1;          // 若左右反了，改成 -1

  let state = null;
  let telemetry = null;
  let settings = {};
  let dirty = true;
  let lastDraw = 0;
  let lastPanelKey = '';

  // ---------------------------------------------------------------- 协议
  window.addEventListener('message', (e) => {
    if (e.source !== window.parent || !e.data || typeof e.data.assist !== 'string') return;
    const kind = e.data.assist;
    const data = e.data.data;
    if (kind === 'settings') settings = (data && data.settings) || {};
    else if (kind === 'telemetry') telemetry = data || null;
    else if (kind === 'state') { state = data || null; dirty = true; }
  });
  try { window.parent.postMessage({ assistReady: 1 }, '*'); } catch { /* 不在 iframe 里 */ }

  // ---------------------------------------------------------------- 浏览器预览用的样例数据
  function demoState() {
    const road = [];
    for (let i = 0; i <= 60; i++) road.push([Math.sin(i / 22) * 14, i * 4]);
    return {
      road: road,
      lanes: { lane: 1, own: 3, pos: 0.1 },
      advice: { lanes: 3, mask: 0b110, lane: 1, dist: 180 },
      nav: { active: true, arrow: '<span class="turn k-turn">右</span>', dist: '180 米', road: '前方路口右转 · 进入 G2 京沪高速' },
      net: [
        { p: [-120, 250, 120, 250], l: 1, r: 1 },
        { p: [72, -60, 72, 240], l: 1, r: 1 },
        { p: [-72, 40, -72, 240], l: 1, r: 1 }
      ]
    };
  }
  if (standalone) {
    state = demoState();
    telemetry = { x: 0, z: 0, speedKmh: 84 };
    elHint.textContent = '高德车道级导航 · 浏览器预览（样例数据）';
    elHint.classList.remove('hidden');
    setInterval(() => { state = demoState(); dirty = true; }, 500);
  }

  // ---------------------------------------------------------------- 本地坐标系
  // 用路线自身的切线建立「前 / 右」正交基，避免依赖航向角的正负号
  function makeFrame(road) {
    if (!road || road.length < 2) return null;
    let i = 1;
    while (i < road.length && Math.hypot(road[i][0] - road[0][0], road[i][1] - road[0][1]) < 0.5) i++;
    if (i >= road.length) return null;
    const dx = road[i][0] - road[0][0];
    const dz = road[i][1] - road[0][1];
    const len = Math.hypot(dx, dz) || 1;
    const fx = dx / len, fz = dz / len;
    return { ox: road[0][0], oz: road[0][1], fx, fz, rx: fz * MIRROR, rz: -fx * MIRROR };
  }

  // 纵深方向做一点非线性拉伸：近处放大、远处收拢，接近高德车道级的那种透视感。
  // 所有图元都走这一个函数，所以路面、车道线、车永远是对齐的。
  function project(f, x, z, cam) {
    const dx = x - f.ox, dz = z - f.oz;
    const ahead = dx * f.fx + dz * f.fz;
    const right = dx * f.rx + dz * f.rz;
    const shrink = 1 - 0.38 * Math.min(1, Math.max(0, ahead) / 170);
    return [cam.cx + right * cam.ppm, cam.cy - ahead * shrink * cam.ppm];
  }

  // ---------------------------------------------------------------- 车道箭头（SVG）
  const SVG_HEAD = '<svg viewBox="0 0 26 44" xmlns="http://www.w3.org/2000/svg">';
  const PATH = {
    straight: 'M13 3 L23 17 H17 V41 H9 V17 H3 Z',
    right: 'M5 41 V27 C5 19 10 15 18 15 H19 V7 L26 18 L19 29 V21 H18 C14 21 12 23 12 27 V41 Z',
    left: 'M21 41 V27 C21 19 16 15 8 15 H7 V7 L0 18 L7 29 V21 H8 C12 21 14 23 14 27 V41 Z',
  };
  function arrowSvg(kind) {
    return SVG_HEAD + '<path class="a" d="' + (PATH[kind] || PATH.straight) + '"/></svg>';
  }

  // 从 CabPlay 的转向图标 HTML 里认出方向。
  // 标记形如 <span class="turn k-turn mirror">（镜像 = 左转），见 ui/app.js 的 arrowIcon()。
  function turnSide(html) {
    if (!html) return 'straight';
    const m = /k-([a-z-]+)/.exec(html);
    const kind = m ? m[1] : '';
    const mirrored = /mirror/.test(html);
    if (kind === 'turn' || kind === 'slight' || kind === 'sharp' || kind === 'merge' || kind === 'uturn') {
      return mirrored ? 'left' : 'right';
    }
    if (kind === 'roundabout' || kind === 'exit' || kind === 'fork') return mirrored ? 'left' : 'right';
    return 'straight';
  }

  // ---------------------------------------------------------------- 车道面板
  function adviceOf(s) {
    const ad = s && s.advice;
    if (ad && ad.lanes > 0) return { lanes: ad.lanes, mask: ad.mask | 0, cur: ad.lane, dist: ad.dist, arrows: ad.arrows || null };
    const ln = s && s.lanes;
    if (ln && ln.own > 0) return { lanes: ln.own, mask: -1, cur: ln.lane, dist: null, arrows: null };
    return null;
  }

  function updatePanel() {
    const ad = adviceOf(state);
    if (!ad) { elLanes.classList.add('hidden'); return; }

    // 车道箭头跟随下一次转向：左转 ← / 右转 → / 直行 ↑
    const side = turnSide(state && state.nav && state.nav.arrow);
    const turnKind = side === 'left' ? 'left' : side === 'right' ? 'right' : 'straight';

    const key = ad.lanes + '|' + ad.mask + '|' + ad.cur + '|' + Math.round((ad.dist || 0) / 25) + '|' + turnKind;
    if (key !== lastPanelKey) {
      lastPanelKey = key;
      let html = '';
      for (let i = 0; i < ad.lanes; i++) {
        // mask = -1（没有建议数据）时全部视为可走
        const usable = ad.mask === -1 ? true : !!((ad.mask >> i) & 1);
        const kind = ad.arrows && ad.arrows[i] ? ad.arrows[i] : (usable ? turnKind : 'straight');
        html += '<div class="lane' + (usable ? ' on' : '') + (i === ad.cur ? ' cur' : '') + '">' + arrowSvg(kind) + '</div>';
      }
      elLanes.innerHTML = '<div class="cap"></div>' + html;
      elLanes._cap = elLanes.querySelector('.cap');
    }
    const cap = elLanes._cap;
    if (cap) {
      const d = ad.dist;
      // 顶部的转向条已经写了距离，这里就不再重复
      cap.textContent = ad.dist == null || (state && state.nav && state.nav.active)
        ? ''
        : d >= 1000 ? '距路口 ' + (d / 1000).toFixed(1) + ' 公里' : '距路口 ' + Math.round(d) + ' 米';
    }
    elLanes.classList.remove('hidden');
  }

  // ---------------------------------------------------------------- 转向提示条
  function updateBanner() {
    const nav = state && state.nav;
    if (!nav || !nav.active) { elBanner.classList.add('hidden'); return; }
    const key = (nav.arrow || '') + '|' + (nav.dist || '') + '|' + (nav.road || '');
    if (key !== updateBanner._key) {
      updateBanner._key = key;
      if (nav.arrow) {
        if (elIco.dataset.html !== nav.arrow) { elIco.dataset.html = nav.arrow; elIco.innerHTML = nav.arrow; }
        elIco.classList.remove('hidden');
      } else {
        elIco.innerHTML = arrowSvg('straight');
      }
      elDist.textContent = String(nav.dist || '').replace(/^.*?([\d.,]+\s*(?:m|km|米|公里))/i, '$1') || nav.dist || '';
      elRoad.textContent = nav.road || '';
    }
    elBanner.classList.remove('hidden');
  }

  // ---------------------------------------------------------------- 画布
  function resize() {
    const dpr = Math.min(2, window.devicePixelRatio || 1);
    const w = canvas.clientWidth || window.innerWidth;
    const h = canvas.clientHeight || window.innerHeight;
    canvas.width = Math.round(w * dpr);
    canvas.height = Math.round(h * dpr);
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    dirty = true;
  }
  window.addEventListener('resize', resize);

  function roundRect(x, y, w, h, r) {
    ctx.beginPath();
    ctx.moveTo(x + r, y);
    ctx.arcTo(x + w, y, x + w, y + h, r);
    ctx.arcTo(x + w, y + h, x, y + h, r);
    ctx.arcTo(x, y + h, x, y, r);
    ctx.arcTo(x, y, x + w, y, r);
    ctx.closePath();
  }

  function draw() {
    const w = canvas.clientWidth || window.innerWidth;
    const h = canvas.clientHeight || window.innerHeight;

    // 背景（高德夜间底色的极简版：深蓝灰 + 远处渐亮）
    const g = ctx.createLinearGradient(0, 0, 0, h);
    g.addColorStop(0, '#0b1220');
    g.addColorStop(1, '#0a0f16');
    ctx.fillStyle = g;
    ctx.fillRect(0, 0, w, h);

    const road = state && Array.isArray(state.road) ? state.road : null;
    const f = makeFrame(road);
    const ad = adviceOf(state);

    if (!f) {
      ctx.fillStyle = 'rgba(139,155,176,.5)';
      ctx.font = '15px "Microsoft YaHei", sans-serif';
      ctx.textAlign = 'center';
      ctx.fillText('未在路线上', w / 2, h / 2 + 30);
      return;
    }

    const cam = { cx: w / 2, cy: h * 0.66, ppm: Math.max(2, Math.min(9, h / 82)) };
    const lanes = ad ? ad.lanes : (state.lanes && state.lanes.own) || 3;
    const roadHalf = (lanes * LANE_W) / 2;

    // ---- 周边路网（state.net）：世界坐标折线，l/r 为中线两侧的车道数
    if (state && Array.isArray(state.net)) {
      let budget = 24000; // 点数护栏：路网过大时只画前面的，避免掉帧
      ctx.lineCap = 'butt';
      for (const r of state.net) {
        if (budget <= 0) break;
        if (!r || !Array.isArray(r.p) || r.p.length < 4) continue;
        budget -= r.p.length;
        const half = Math.max(1, ((Number(r.l) || 1) + (Number(r.r) || 1)) * LANE_W * 0.5);
        ctx.strokeStyle = 'rgba(116,136,166,.32)';
        ctx.lineWidth = Math.max(1.5, Math.min(30, half * 2 * cam.ppm));
        const np = new Path2D();
        for (let i = 0; i + 1 < r.p.length; i += 2) {
          const q = project(f, r.p[i], r.p[i + 1], cam);
          if (i === 0) np.moveTo(q[0], q[1]); else np.lineTo(q[0], q[1]);
        }
        ctx.stroke(np);
      }
      ctx.lineCap = 'round';
    }

    // 车后方补一小段，免得路面像从车头才开始
    const behind = [road[0][0] - f.fx * 26, road[0][1] - f.fz * 26];
    const pts = [project(f, behind[0], behind[1], cam)].concat(road.map((p) => project(f, p[0], p[1], cam)));
    const path = new Path2D();
    path.moveTo(pts[0][0], pts[0][1]);
    for (let i = 1; i < pts.length; i++) path.lineTo(pts[i][0], pts[i][1]);

    ctx.lineJoin = 'round';
    ctx.lineCap = 'round';
    ctx.strokeStyle = 'rgba(10,16,26,.9)';
    ctx.lineWidth = Math.max(12, lanes * LANE_W * cam.ppm + 10);
    ctx.stroke(path);

    ctx.strokeStyle = '#1b46b8';
    ctx.lineWidth = Math.max(9, lanes * LANE_W * cam.ppm + 4);
    ctx.stroke(path);

    ctx.strokeStyle = '#2f6bff';
    ctx.lineWidth = Math.max(7, lanes * LANE_W * cam.ppm);
    ctx.stroke(path);

    // ---- 车道分隔虚线
    ctx.strokeStyle = 'rgba(255,255,255,.5)';
    ctx.lineWidth = Math.max(1, cam.ppm * 0.22);
    ctx.setLineDash([Math.max(6, cam.ppm * 3), Math.max(7, cam.ppm * 4)]);
    for (let k = 1; k < lanes; k++) {
      const off = (k - lanes / 2) * LANE_W;
      const dp = new Path2D();
      road.forEach((p, i) => {
        const x = p[0] + f.rx * off;
        const z = p[1] + f.rz * off;
        const q = project(f, x, z, cam);
        if (i === 0) dp.moveTo(q[0], q[1]); else dp.lineTo(q[0], q[1]);
      });
      ctx.stroke(dp);
    }
    // 两侧实线
    ctx.setLineDash([]);
    ctx.strokeStyle = 'rgba(255,255,255,.8)';
    ctx.lineWidth = Math.max(1.2, cam.ppm * 0.3);
    for (const side of [-1, 1]) {
      const off = side * roadHalf;
      const ep = new Path2D();
      road.forEach((p, i) => {
        const q = project(f, p[0] + f.rx * off, p[1] + f.rz * off, cam);
        if (i === 0) ep.moveTo(q[0], q[1]); else ep.lineTo(q[0], q[1]);
      });
      ctx.stroke(ep);
    }

    // ---- 当前位置：自己的车道高亮一段（可走的车道染绿，像高德的车道级导航）
    if (ad) {
      const from = project(f, road[0][0], road[0][1], cam);
      const mid = project(f, road[Math.min(9, road.length - 1)][0], road[Math.min(9, road.length - 1)][1], cam);
      for (let i = 0; i < ad.lanes; i++) {
        const usable = ad.mask === -1 ? true : !!((ad.mask >> i) & 1);
        if (!usable && i !== ad.cur) continue;
        const off = (i - ad.lanes / 2 + 0.5) * LANE_W;
        const a = project(f, road[0][0] + f.rx * off, road[0][1] + f.rz * off, cam);
        const b = project(f, road[Math.min(12, road.length - 1)][0] + f.rx * off, road[Math.min(12, road.length - 1)][1] + f.rz * off, cam);
        ctx.strokeStyle = usable ? 'rgba(53,208,127,.55)' : 'rgba(111,162,255,.45)';
        ctx.lineWidth = Math.max(4, LANE_W * cam.ppm * 0.82);
        ctx.beginPath();
        ctx.moveTo(a[0], a[1]);
        ctx.lineTo(b[0], b[1]);
        ctx.stroke();
      }
      void from; void mid;
    }

    // ---- 自己的车
    const vw = 22, vh = 34;
    const glow = ctx.createRadialGradient(cam.cx, cam.cy - vh / 2, 2, cam.cx, cam.cy - vh / 2, 34);
    glow.addColorStop(0, 'rgba(47,107,255,.42)');
    glow.addColorStop(1, 'rgba(47,107,255,0)');
    ctx.fillStyle = glow;
    ctx.beginPath();
    ctx.ellipse(cam.cx, cam.cy - vh / 2, 34, 40, 0, 0, Math.PI * 2);
    ctx.fill();
    ctx.fillStyle = 'rgba(0,0,0,.45)';
    roundRect(cam.cx - vw / 2 + 1, cam.cy - vh + 2, vw, vh, 7);
    ctx.fill();
    const cg = ctx.createLinearGradient(0, cam.cy - vh, 0, cam.cy);
    cg.addColorStop(0, '#9cc4ff');
    cg.addColorStop(1, '#2f6bff');
    ctx.fillStyle = cg;
    roundRect(cam.cx - vw / 2, cam.cy - vh, vw, vh, 7);
    ctx.fill();
    ctx.fillStyle = 'rgba(255,255,255,.85)';
    ctx.beginPath();
    ctx.moveTo(cam.cx, cam.cy - vh + 6);
    ctx.lineTo(cam.cx + 5, cam.cy - vh + 15);
    ctx.lineTo(cam.cx - 5, cam.cy - vh + 15);
    ctx.closePath();
    ctx.fill();

    // ---- 车速（右下角）
    const spd = telemetry && Number.isFinite(Number(telemetry.speedKmh)) ? Math.round(Number(telemetry.speedKmh)) : null;
    if (spd != null) {
      const bw = 96, bh = 52, bx = w - bw - 16, by = h - bh - 16;
      ctx.fillStyle = 'rgba(12,20,32,.78)';
      roundRect(bx, by, bw, bh, 12);
      ctx.fill();
      ctx.fillStyle = '#eaf1ff';
      ctx.textAlign = 'center';
      ctx.font = '700 26px "Microsoft YaHei", sans-serif';
      ctx.fillText(String(spd), bx + bw / 2, by + 34);
      ctx.fillStyle = '#8b9bb0';
      ctx.font = '11px "Microsoft YaHei", sans-serif';
      ctx.fillText('km/h', bx + bw / 2, by + 46);
    }
  }

  // ---------------------------------------------------------------- 主循环
  function tick(now) {
    if (dirty || now - lastDraw > 350) {
      dirty = false;
      lastDraw = now;
      updatePanel();
      updateBanner();
      draw();
      elWait.classList.add('hidden');
      if (!standalone) elHint.classList.add('hidden');
    }
    requestAnimationFrame(tick);
  }

  resize();
  requestAnimationFrame(tick);
})();
