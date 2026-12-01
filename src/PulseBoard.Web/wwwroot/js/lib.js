// Shared helpers: API client, formatting and small SVG charts.

export class ApiError extends Error {
  constructor(status, problem) {
    super(problem?.title || `Request failed (${status})`);
    this.status = status;
    this.problem = problem;
  }
}

export async function api(path, { method = 'GET', body } = {}) {
  const res = await fetch(path, {
    method,
    credentials: 'same-origin',
    headers: body ? { 'Content-Type': 'application/json' } : {},
    body: body ? JSON.stringify(body) : undefined,
  });
  if (res.status === 401 && !path.startsWith('/api/auth')) {
    location.href = '/login';
    throw new ApiError(401);
  }
  if (!res.ok) {
    let problem = null;
    try { problem = await res.json(); } catch { /* empty body */ }
    throw new ApiError(res.status, problem);
  }
  const text = await res.text(); // some endpoints (cookie login, 204s) return an empty body
  return text ? JSON.parse(text) : null;
}

export const $ = (s, r = document) => r.querySelector(s);
export const $$ = (s, r = document) => [...r.querySelectorAll(s)];
export const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

export const fmtPct = v => v == null ? '—' : `${v >= 99.995 ? '100' : v.toFixed(2)}%`;
export const fmtMs = v => v == null ? '—' : `${Math.round(v)} ms`;
export function fmtAgo(iso) {
  if (!iso) return 'never';
  const s = Math.max(0, (Date.now() - new Date(iso).getTime()) / 1000);
  if (s < 60) return `${Math.round(s)}s ago`;
  if (s < 3600) return `${Math.round(s / 60)}m ago`;
  if (s < 86400) return `${Math.round(s / 3600)}h ago`;
  return `${Math.round(s / 86400)}d ago`;
}
export function fmtDuration(sec) {
  if (sec < 60) return `${sec}s`;
  if (sec < 3600) return `${Math.round(sec / 60)}m`;
  const h = Math.floor(sec / 3600), m = Math.round((sec % 3600) / 60);
  return m ? `${h}h ${m}m` : `${h}h`;
}
export const host = url => { try { return new URL(url).host; } catch { return url; } };

/** Recent-check bars: one bar per check, height by latency, red when failed. */
export function barsHtml(points, slots = 40) {
  const pad = Math.max(0, slots - points.length);
  const max = Math.max(1, ...points.map(p => p.ms));
  const empty = Array.from({ length: pad }, (_, i) => `<i class="empty" style="--i:${i}"></i>`).join('');
  return empty + points.map((p, i) => {
    const h = p.ok ? Math.max(18, Math.round((p.ms / max) * 100)) : 100;
    const title = `${new Date(p.at).toLocaleTimeString()} · ${p.ok ? p.ms + ' ms' : 'failed'}`;
    return `<i class="${p.ok ? '' : 'fail'}" style="height:${h}%;--i:${pad + i}" title="${title}"></i>`;
  }).join('');
}

/** Latency area chart (avg + p95) for 30-minute buckets, with a hover readout. */
export function latencyChart(el, buckets) {
  const W = Math.max(320, Math.round(el.clientWidth || 600)), H = 180, P = { t: 16, r: 12, b: 22, l: 40 };
  const vals = buckets.flatMap(b => [b.avgMs, b.p95Ms]).filter(v => v != null);
  const max = Math.max(50, ...vals) * 1.15;
  const x = i => P.l + (i / (buckets.length - 1)) * (W - P.l - P.r);
  const y = v => H - P.b - (v / max) * (H - P.t - P.b);
  const line = key => buckets.map((b, i) => b[key] == null ? null : [x(i), y(b[key])])
    .reduce((acc, pt) => { if (!pt) acc.push([]); else acc.at(-1).push(pt); return acc; }, [[]])
    .filter(s => s.length).map(s => 'M' + s.map(p => p.map(n => n.toFixed(1)).join(',')).join('L')).join('');
  const avgPath = line('avgMs');
  const area = buckets.map((b, i) => b.avgMs == null ? null : [x(i), y(b.avgMs)]).filter(Boolean);
  const areaPath = area.length ? `M${area[0][0]},${H - P.b}L${area.map(p => p.join(',')).join('L')}L${area.at(-1)[0]},${H - P.b}Z` : '';
  const ticks = [0, max / 2, max].map(v => `<text x="${P.l - 8}" y="${y(v) + 4}" text-anchor="end">${Math.round(v)}</text><line x1="${P.l}" x2="${W - P.r}" y1="${y(v)}" y2="${y(v)}"/>`).join('');
  const fails = buckets.map((b, i) => b.failures ? `<rect x="${x(i) - 3}" y="${P.t}" width="6" height="${H - P.t - P.b}" class="fail"/>` : '').join('');
  const hours = [0, 16, 32, 47].map(i => `<text x="${x(i)}" y="${H - 6}" text-anchor="middle">${new Date(buckets[i].at).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}</text>`).join('');

  el.innerHTML = `
    <svg viewBox="0 0 ${W} ${H}" role="img" aria-label="Response time over the last 24 hours">
      <defs><linearGradient id="g" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#6D4AFF" stop-opacity=".35"/><stop offset="1" stop-color="#6D4AFF" stop-opacity="0"/></linearGradient></defs>
      <g class="axis">${ticks}${hours}</g>
      ${fails}
      <path d="${areaPath}" fill="url(#g)"/>
      <path d="${line('p95Ms')}" class="p95"/>
      <path d="${avgPath}" class="avg" pathLength="1"/>
      <line class="cursor" y1="${P.t}" y2="${H - P.b}" x1="-10" x2="-10"/>
    </svg><div class="tip"></div>`;
  const svg = el.querySelector('svg'), tip = el.querySelector('.tip'), cursor = el.querySelector('.cursor');
  el.onpointermove = e => {
    const r = svg.getBoundingClientRect();
    const px = ((e.clientX - r.left) / r.width) * W;
    const i = Math.max(0, Math.min(buckets.length - 1, Math.round(((px - P.l) / (W - P.l - P.r)) * (buckets.length - 1))));
    const b = buckets[i];
    cursor.setAttribute('x1', x(i)); cursor.setAttribute('x2', x(i));
    tip.innerHTML = `${new Date(b.at).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })} · avg ${fmtMs(b.avgMs)} · p95 ${fmtMs(b.p95Ms)}${b.failures ? ` · <span style="color:var(--down)">${b.failures} failed</span>` : ''}`;
    const left = (x(i) / W) * r.width;
    tip.style.left = `${Math.min(r.width - tip.offsetWidth - 8, Math.max(8, left - tip.offsetWidth / 2))}px`;
  };
}

export function toast(title, detail, tone = 'info') {
  let host = $('.toasts');
  if (!host) {
    host = document.createElement('div');
    host.className = 'toasts';
    host.setAttribute('aria-live', 'polite');
    host.popover = 'manual'; // top layer, so toasts show above open modal dialogs
    document.body.append(host);
  }
  // Re-show to move the toasts above any dialog opened since.
  if (host.matches(':popover-open')) host.hidePopover();
  host.showPopover();
  const el = document.createElement('div');
  el.className = 'toast';
  const color = tone === 'down' ? 'var(--down)' : tone === 'up' ? 'var(--up)' : 'var(--accent-text)';
  el.innerHTML = `<span class="dot" style="background:${color};margin-top:6px"></span><div><b>${esc(title)}</b>${detail ? `<small>${esc(detail)}</small>` : ''}</div>`;
  host.append(el);
  setTimeout(() => { el.classList.add('out'); el.addEventListener('animationend', () => el.remove(), { once: true }); }, 5000);
}
