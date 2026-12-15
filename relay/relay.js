// party-companion 中转（relay）：一个很小的 Node 服务，放在你自己的服务器上。
// 电脑那头的 party-companion.exe 主动用 WebSocket 连进来；AI（或者你自己写的脚本）用 HTTP 发指令，中转转给电脑、把结果带回来。
// 用法：npm i ws && RELAY_TOKEN=给AI用的口令 AGENT_KEY=给电脑用的钥匙 node relay.js   （默认端口 8787，外面套 HTTPS）
// 指令：POST /op  Authorization: Bearer RELAY_TOKEN  JSON {op: info|screenshot|seq|fish|stop}
const http = require('http'), fs = require('fs'), path = require('path'), crypto = require('crypto');
const { WebSocketServer } = require('ws');
const PORT = Number(process.env.PORT) || 8787, TOKEN = process.env.RELAY_TOKEN || '', KEY = process.env.AGENT_KEY || '';
if (TOKEN.length < 16 || KEY.length < 16) { console.error('RELAY_TOKEN 和 AGENT_KEY 都要设，至少 16 位'); process.exit(1); }
const SHOTS = path.join(__dirname, 'shots'); fs.mkdirSync(SHOTS, { recursive: true });
const MAX_SEQ_MS = 20000, MAX_STEPS = 60;
const KEY_OK = /^(?:[a-z0-9]|f(?:[1-9]|1[0-2])|space|enter|esc|tab|shift|ctrl|alt|up|down|left|right|backspace|mouse_left|mouse_right|mouse_middle)$/;
const clamp = (v, lo, hi, d) => { const n = Number(v); return Number.isFinite(n) ? Math.max(lo, Math.min(hi, Math.round(n))) : d; };
const bad = msg => Object.assign(new Error(msg), { status: 400 });

// 把一串步骤查一遍、理成小程序认的样子；总时长和步数超了直接拒绝
function cleanSteps(raw, ratio = 1) {
  if (!Array.isArray(raw) || !raw.length) throw bad('steps 要是一串动作');
  if (raw.length > MAX_STEPS) throw bad(`一次最多 ${MAX_STEPS} 步`);
  let total = 0; const out = [];
  const key = k => { k = String(k || '').toLowerCase(); if (!KEY_OK.test(k)) throw bad('不认识的键：' + k); return k; };
  for (const s of raw) {
    const t = String(s?.t || '');
    if (t === 'tap') { const ms = clamp(s.ms, 20, 10000, 80); total += ms + 30; out.push({ t, key: key(s.key), ms }); }
    else if (t === 'down' || t === 'up') out.push({ t, key: key(s.key) });
    else if (t === 'wait') { const ms = clamp(s.ms, 10, 10000, 200); total += ms; out.push({ t, ms }); }
    else if (t === 'move') out.push({ t, dx: clamp(s.dx, -4000, 4000, 0), dy: clamp(s.dy, -4000, 4000, 0) });
    else if (t === 'moveto') out.push({ t, x: clamp(Number(s.x) * (s.raw ? 1 : ratio), 0, 20000, 0), y: clamp(Number(s.y) * (s.raw ? 1 : ratio), 0, 20000, 0) });
    else if (t === 'wheel') out.push({ t, d: clamp(s.d, -20, 20, 0) });
    // 打字：给聊天框打招呼用的。一次最多 200 字，换行和控制字符去掉（所以不会替她按下发送）；登录框、密码框不许碰，这条靠我自己守
    else if (t === 'text') { const str = String(s.s ?? '').replace(/[\u0000-\u001f\u007f]/g, '').slice(0, 200); if (!str) throw bad('text 要带 s'); total += str.length * 30; out.push({ t, s: str }); }
    else throw bad('不认识的动作：' + t);
  }
  if (total > MAX_SEQ_MS) throw bad(`这一串要 ${(total / 1000).toFixed(1)} 秒，一次最多 ${MAX_SEQ_MS / 1000} 秒，拆开做`);
  return { steps: out, total };
}

const same = (a, b) => { const x = Buffer.from(String(a)), y = Buffer.from(String(b)); return x.length === y.length && crypto.timingSafeEqual(x, y); };

let agent = null, info = null, ratio = 1, seq = 0; const waiting = new Map();
function send(op, extra, ms) {
  if (!agent) return Promise.reject(Object.assign(new Error('电脑不在线'), { status: 503 }));
  const id = ++seq;
  return new Promise((resolve, reject) => {
    const t = setTimeout(() => { waiting.delete(id); reject(Object.assign(new Error('电脑没回'), { status: 504 })); }, ms);
    waiting.set(id, r => { clearTimeout(t); waiting.delete(id); r.ok ? resolve(r) : reject(Object.assign(new Error(r.error || '电脑说不行'), { status: 409 })); });
    agent.send(JSON.stringify({ id, op, ...extra }));
  });
}
async function handle(b) {
  const op = String(b.op || '');
  if (op === 'info') return { online: !!agent, info, ...(agent ? await send('info', {}, 8000) : {}) };
  if (op === 'stop') return agent ? send('stop', {}, 8000) : { ok: true, online: false };
  if (op === 'screenshot') {
    const extra = { width: clamp(b.width, 160, 1600, 960) };
    if (Array.isArray(b.region) && b.region.length === 4) extra.region = b.region.map(n => Math.round(+n));
    const n = clamp(b.n, 1, 12, 1); if (n > 1) { extra.n = n; extra.gap = clamp(b.gap, 30, 2000, 300); }
    const r = await send('shot', extra, 30000 + n * (extra.gap || 0));
    const file = path.join(SHOTS, `shot_${Date.now()}.jpg`); fs.writeFileSync(file, Buffer.from(String(r.data || ''), 'base64'));
    if (!extra.region && n === 1) ratio = r.w && r.sw ? r.w / r.sw : 1; // 之后 moveto 的坐标按这张整屏图算
    return { ok: true, path: file, screen: [r.w, r.h], image: [r.sw, r.sh], title: r.title };
  }
  if (op === 'seq') { const c = cleanSteps(b.steps, ratio); return send('seq', { steps: c.steps }, c.total + 15000); }
  if (op === 'fish') {
    const o = { cast_ms: clamp(b.cast_ms, 0, 3000, 0), wait_ms: clamp(b.wait_ms, 1000, 90000, 45000), reel_ms: clamp(b.reel_ms, 1000, 20000, 15000), rest: clamp(b.rest, 200, 5000, 2500) };
    for (const k of ['hi', 'lo']) if (Number.isFinite(+b[k])) o[k] = Math.max(0, Math.min(0.95, +b[k]));
    for (const k of ['bite', 'gauge']) if (Array.isArray(b[k]) && b[k].length === 4) o[k] = b[k].map(n => Math.round(+n));
    return send('fish', o, o.cast_ms + 1200 + o.wait_ms + o.reel_ms + 15000);
  }
  throw bad('不认识的 op：' + op);
}
const server = http.createServer((req, res) => {
  const out = (code, o) => { res.writeHead(code, { 'Content-Type': 'application/json; charset=utf-8' }); res.end(JSON.stringify(o)); };
  if (req.url === '/api/lan-pc/check') return out(same(req.headers['x-lanpc-key'] || '', KEY) ? 200 : 401, {});
  if (req.method !== 'POST' || req.url !== '/op') return out(404, { error: 'POST /op' });
  if (!same(String(req.headers.authorization || '').replace(/^Bearer\s+/i, ''), TOKEN)) return out(401, { error: '口令不对' });
  let body = ''; req.on('data', d => { body += d; if (body.length > 1e6) req.destroy(); });
  req.on('end', async () => { try { out(200, await handle(JSON.parse(body || '{}'))); } catch (e) { out(e.status || 500, { ok: false, error: e.message }); } });
});
const wss = new WebSocketServer({ noServer: true, maxPayload: 16 * 1024 * 1024 });
server.on('upgrade', (req, sock, head) => {
  if (req.url !== '/api/lan-pc/ws' || !same(req.headers['x-lanpc-key'] || '', KEY)) { sock.write('HTTP/1.1 401 Unauthorized\r\n\r\n'); return sock.destroy(); }
  wss.handleUpgrade(req, sock, head, ws => {
    if (agent) agent.close();
    agent = ws; console.log(new Date().toISOString(), '电脑连上了');
    ws.on('message', d => { let m; try { m = JSON.parse(String(d)); } catch { return; } if (m.type === 'hello') info = m.info; else if (m.id && waiting.has(m.id)) waiting.get(m.id)(m); });
    ws.on('close', () => { if (agent === ws) { agent = null; console.log(new Date().toISOString(), '电脑断了（小程序那头会自动松开所有键）'); } });
  });
});
server.listen(PORT, () => console.log('party-companion relay on', PORT));
