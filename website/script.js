/*
 * The page around the picture: which plate is in view, how the camera flies from one to the next, and
 * the small demonstrations. All the words stay ordinary text in the page.
 */
import { kit } from './gl.js';
import { createHole } from './hole.js';
import { createOrbits, chain, impact, NAMES } from './orbits.js';
import { createPhoenix } from './phoenix.js';
import { createWords } from './words.js';

const root = document.documentElement;
const $ = (selector) => document.querySelector(selector);
const $$ = (selector) => [...document.querySelectorAll(selector)];
const clamp = (v, a = 0, b = 1) => Math.min(b, Math.max(a, v)), mix = (a, b, t) => a + (b - a) * t;
const smooth = (a, b, v) => { const t = clamp((v - a) / (b - a)); return t * t * (3 - 2 * t); };
const plates = $$('.plate'), last = plates.length - 1;
const [TOP, FIND, MAP, PROOF, TRUST, CONNECT, RISE] = plates.map((_, i) => i);
const canvas = $('#stage'), marks = $('#marks');
const calmQuery = matchMedia('(prefers-reduced-motion: reduce)'), narrow = matchMedia('(max-width: 1000px)'), finePointer = matchMedia('(pointer: fine)'), forced = matchMedia('(forced-colors: active)');
const store = { get: () => { try { return localStorage.getItem('phoenix-motion-paused') === 'true'; } catch { return false; } }, set: (v) => { try { localStorage.setItem('phoenix-motion-paused', String(v)); } catch { /* The control also works without storage. */ } } };
let paused = calmQuery.matches || store.get();

/*
 * The flight. For each plate: the distance from the hole in horizon radii, the height above the disc,
 * the turn around it and the roll of the camera; where the hole stands in the window and how large its
 * shadow is there; then the light. `swing` is what the camera does on the way to the next plate.
 */
const COURSE = [
  { r: 18, tilt: 0.13, turn: 0, roll: -0.165, x: 0.715, y: 0.445, size: 0.17, light: 1.25, gas: 1, outer: 12, heat: 2450, stars: 0.9, field: 0.6, swing: { size: 0.1, roll: 0.3, tilt: -0.1 } },
  { r: 15, tilt: 0.05, turn: 0.9, roll: 0.14, x: 0.31, y: 0.46, size: 0.15, light: 0.55, gas: 0.5, outer: 7, heat: 2300, stars: 0.35, field: 0.25, swing: { size: 0.06, roll: -0.35, tilt: 0.2 } },
  { r: 34, tilt: 0.92, turn: 1.7, roll: 0, x: 0.67, y: 0.5, size: 0.07, light: 0.75, gas: 0.8, outer: 3.9, heat: 2500, stars: 0.4, field: 0.3, swing: { size: 0.12, roll: 0.25, tilt: -0.3 } },
  { r: 40, tilt: 1.0, turn: 2.1, roll: 0, x: 0.23, y: 0.64, size: 0.056, light: 0.9, gas: 0.9, outer: 5, heat: 2400, stars: 0.6, field: 0.5, swing: { size: 0.05, roll: -0.4, tilt: 0 } },
  { r: 11, tilt: 1.33, turn: 3.0, roll: -0.1, x: 0.5, y: 0.5, size: 0.365, light: 0.85, gas: 1, outer: 13, heat: 2350, stars: 0.5, field: 0.4, swing: { size: -0.05, roll: 0.5, tilt: -0.5 } },
  { r: 17, tilt: 0.4, turn: 3.9, roll: 0.16, x: 0.72, y: 0.47, size: 0.115, light: 1, gas: 0.85, outer: 9, heat: 2450, stars: 0.8, field: 0.6, swing: { size: 0.3, roll: -0.7, tilt: 0.1 } },
  { r: 1.52, tilt: 0.3, turn: 4.6, roll: -0.4, x: 0.62, y: 0.5, size: 2.4, light: 0.4, gas: 0.5, outer: 9, heat: 2450, stars: 0.6, field: 0.5, swing: {} },
];
const SMALL = [[0.55, 0.3, 0.1], [0.5, 0.3, 0.1], [0.5, 0.32, 0.036], [0.42, 0.32, 0.05], [0.5, 0.31, 0.12], [0.5, 0.3, 0.075], [0.5, 0.3, 2.4]];

/* ---------- plates and position ---------- */
const links = $$('[data-link]'), reading = $('#course-reading');
let calm = [], tops = [], vh = innerHeight, vw = innerWidth, current = -1, place = 0, resting = 0;
const density = () => Math.min(devicePixelRatio || 1, narrow.matches ? 1.75 : 2) * quality;
function measure() {
  vh = innerHeight; vw = innerWidth;
  tops = plates.map((p) => p.offsetTop);
  calm = plates.map((p) => { const r = p.querySelector('.copy').getBoundingClientRect(); return { x: (r.left + r.width / 2) / vw, y: r.top + r.height / 2 + scrollY, w: (r.width / 2 + 50) / vw, h: r.height / 2 + 60 }; });
  if (!words) return;
  const wordy = !narrow.matches && !forced.matches;
  root.classList.toggle('words', wordy);
  words.set({
    width: vw, height: vh, dpr: density(), wallOn: true, code: getComputedStyle(root).getPropertyValue('--code'),
    plates: plates.map((p, i) => { const title = p.querySelector('h1, h2'); return { top: tops[i] - scrollY, title: wordy && !title.hasAttribute('data-front') ? title : null }; }),
  });
}
function track() {
  const y = scrollY;
  let i = 0;
  while (i < last && y >= tops[i + 1] - 0.5) i++;
  const after = tops[i + 1];
  place = after === undefined ? i : i + clamp((y - (after - vh)) / vh);
  resting = Math.abs(y - tops[i]) > 4 ? -1 : i;
  const now = Math.min(last, Math.round(place));
  if (now === current) return;
  current = now;
  for (const a of links) if (a.hash === `#${plates[now].id}`) a.setAttribute('aria-current', 'location'); else a.removeAttribute('aria-current');
  if (now !== FIND) ask(false, true);
  if (now === PROOF) run = paused ? 1 : 0;
}

/* ---------- plate by plate on large screens ---------- */
let travel = null, wheelSum = 0, wheelLast = 0, wheelSize = 0, armed = true;
const paged = () => live && !narrow.matches && finePointer.matches && plates.every((p) => p.offsetHeight <= vh * 1.9);
function travelTo(to) {
  const from = scrollY, far = Math.abs(to - from) / vh;
  // Without the picture there is no frame loop to ride on, so the browser does the scrolling.
  if (paused || !live || narrow.matches || far < 0.01) scrollTo({ top: to, behavior: live || paused ? 'instant' : 'smooth' });
  else travel = { from, to, t: 0, d: far < 0.9 ? 0.5 + far * 0.7 : 1.9 + Math.min(1.8, (far - 1) * 0.42) };
  wake();
}
/** Ends a flight under way at its destination. */
function arrive() {
  if (!travel) return;
  scrollTo({ top: travel.to, behavior: 'instant' });
  travel = null; track();
}
/** The window or the fonts have changed: the reader stays on the same plate, or still arrives at the one ahead. */
function remeasure() {
  const kept = resting, bound = travel ? tops.findLastIndex((t) => t <= travel.to + 1) : -1;
  measure();
  root.classList.toggle('free', !paged() || plates.some((p) => p.offsetHeight > vh + 2)); // then words can pass behind the header
  if (travel) travel.to = tops[bound];
  else if (kept >= 0 && !narrow.matches) scrollTo({ top: tops[kept], behavior: 'instant' });
  track(); wake();
}
/** The next resting place up or down. A plate taller than the window rests twice: at its top and at its end. */
function turn(way) {
  const y = travel ? travel.to : scrollY, stops = plates.flatMap((p, i) => (p.offsetHeight > vh + 2 ? [tops[i], tops[i] + p.offsetHeight - vh] : [tops[i]]));
  const to = way > 0 ? stops.find((s) => s > y + 4) : stops.findLast((s) => s < y - 4);
  if (to !== undefined) travelTo(to);
}
function goTo(i, focus) {
  const n = clamp(i, 0, last);
  travelTo(tops[n]);
  if (focus) { plates[n].tabIndex = -1; plates[n].focus({ preventScroll: true }); }
}
/** Something under the pointer that can still scroll by itself comes first. */
const scrolls = (target, dy) => { for (let e = target instanceof Element ? target : null; e && e !== document.body; e = e.parentElement) if (e.scrollHeight > e.clientHeight + 2 && /auto|scroll/.test(getComputedStyle(e).overflowY) && (dy > 0 ? e.scrollTop + e.clientHeight < e.scrollHeight - 1 : e.scrollTop > 0)) return true; return false; };
addEventListener('wheel', (e) => {
  if (e.ctrlKey || e.metaKey || e.shiftKey || Math.abs(e.deltaX) > Math.abs(e.deltaY) || !paged()) return;
  if (!travel && scrolls(e.target, e.deltaY)) { wheelLast = performance.now(); armed = false; return; }
  e.preventDefault();
  const now = performance.now(), delta = e.deltaY * (e.deltaMode === 1 ? 30 : 1), size = Math.abs(delta);
  // A touchpad keeps coasting after the fingers leave it: one swipe turns one page.
  const notched = e.wheelDeltaY && Math.abs(e.wheelDeltaY) % 120 === 0;
  if (now - wheelLast > 160) { wheelSum = 0; armed = true; }
  if (notched || size > wheelSize * 1.6 + 8) armed = true;
  wheelLast = now; wheelSize = size;
  if (travel || !armed) { if (travel) armed = false; return; }
  wheelSum += delta;
  if (Math.abs(wheelSum) < 30) return;
  turn(Math.sign(wheelSum));
  wheelSum = 0; armed = false;
}, { passive: false });
addEventListener('keydown', (e) => {
  if (e.key === 'Escape' && more.open) { more.open = false; more.querySelector('summary').focus(); return; }
  if (e.defaultPrevented || !paged() || e.altKey || e.ctrlKey || e.metaKey || (e.shiftKey && e.key !== ' ') || e.target.closest?.('[role="tab"], input, pre')) return;
  const step = { PageDown: 1, ArrowDown: 1, PageUp: -1, ArrowUp: -1, Home: -99, End: 99 }[e.key] ?? (e.key === ' ' && !e.target.closest('a, button, summary') ? (e.shiftKey ? -1 : 1) : 0);
  if (!step) return;
  e.preventDefault();
  if (Math.abs(step) > 1) goTo(step < 0 ? 0 : last); else turn(step);
});
document.addEventListener('click', (e) => {
  if (e.ctrlKey || e.metaKey || e.shiftKey) return;
  const a = e.target.closest('a[href^="#"]'), i = a ? plates.findIndex((p) => `#${p.id}` === a.getAttribute('href')) : -1;
  if (i < 0) return;
  e.preventDefault();
  if (location.hash !== a.hash) history.pushState(null, '', a.hash);
  goTo(i, true);
});
/** The Tab key can lead to another plate, and that plate then comes into view as a whole. */
document.addEventListener('focusin', (e) => {
  const n = plates.findIndex((p) => p !== e.target && p.contains(e.target));
  if (n < 0 || !paged() || !e.target.matches(':focus-visible')) return;
  const y = travel ? travel.to : scrollY, box = e.target.getBoundingClientRect(), end = tops[n] + plates[n].offsetHeight - vh;
  const seen = (at) => box.top + scrollY >= at && box.bottom + scrollY <= at + vh;
  const to = Math.abs(y - end) < 4 && seen(end) || !seen(tops[n]) ? end : tops[n];
  if (Math.abs(to - y) > 4) travelTo(to);
});
addEventListener('popstate', () => { const i = plates.findIndex((p) => `#${p.id}` === location.hash); goTo(i < 0 ? 0 : i); });
addEventListener('scroll', () => { track(); wake(); }, { passive: true });
addEventListener('resize', remeasure);
narrow.addEventListener('change', remeasure);
forced.addEventListener('change', remeasure);

/* ---------- tabs: arrows, Home and End, as well as clicks ---------- */
function bindTabs(tabs, activate) {
  const select = (tab, focus) => {
    for (const t of tabs) { const on = t === tab; t.setAttribute('aria-selected', String(on)); t.tabIndex = on ? 0 : -1; $(`#${t.getAttribute('aria-controls')}`).hidden = !on; }
    activate(tabs.indexOf(tab));
    if (focus) tab.focus();
  };
  tabs.forEach((tab, i) => {
    tab.addEventListener('click', () => select(tab));
    tab.addEventListener('keydown', (e) => {
      const to = { ArrowRight: i + 1, ArrowDown: i + 1, ArrowLeft: i - 1, ArrowUp: i - 1, Home: 0, End: tabs.length - 1 }[e.key];
      if (to === undefined) return;
      e.preventDefault();
      select(tabs[(to + tabs.length) % tabs.length], true);
    });
  });
}

/* ---------- plate II: many images of one name ---------- */
const askText = $('#ask-text'), askCompiler = $('#ask-compiler');
let asked = false, clear = 0;
function ask(compiler, quiet) {
  if (asked === compiler) return;
  asked = compiler;
  askText.setAttribute('aria-pressed', String(!compiler)); askCompiler.setAttribute('aria-pressed', String(compiler));
  $('[data-found="text"]').hidden = compiler; $('[data-found="compiler"]').hidden = !compiler;
  if (!quiet) wake();
}
askText.addEventListener('click', () => ask(false)); askCompiler.addEventListener('click', () => ask(true));

/* ---------- plate III: the repository ---------- */
const project = $('#project'), report = $('#reading');
$('#projects').append(...NAMES.filter((n) => NAMES.indexOf(n) === NAMES.lastIndexOf(n)).sort().map((n) => Object.assign(document.createElement('option'), { value: n })));
let chosen = 0, turnBy = 0, told = false;
const plural = (n) => `${n} project${n === 1 ? '' : 's'}`;
function choose(i) {
  if (i === chosen && !told) return;
  chosen = i; told = false;
  const felt = impact(i), way = chain(i), direct = [...felt.values()].filter((s) => s === 1).length, all = felt.size - 1;
  const p = document.createElement('p'), b = document.createElement('b');
  b.textContent = NAMES[i];
  p.append(b, all ? `${plural(direct)} refer${direct === 1 ? 's' : ''} to it${all > direct ? `, ${all - direct} more reach${all - direct === 1 ? 'es' : ''} it through ${direct === 1 ? 'that one' : 'them'}` : ''}. ` : 'No other project refers to it. ');
  if (i && way.length > 1) { const ol = document.createElement('ol'); ol.append(...way.map((j) => Object.assign(document.createElement('li'), { textContent: NAMES[j].replace('Microsoft.CodeAnalysis.', '…') }))); p.append(ol); }
  report.replaceChildren(p);
  orbits?.choose(i); wake();
}
let typed = -9e9;
const wanted = () => project.value.trim().toLowerCase();
project.addEventListener('input', () => { typed = performance.now(); const all = NAMES.flatMap((n, i) => (n.toLowerCase() === wanted() ? [i] : [])); if (all.length === 1) choose(all[0]); });
project.addEventListener('change', () => {
  if (!wanted() || NAMES[chosen].toLowerCase() === wanted()) return;
  const all = NAMES.flatMap((n, i) => (n.toLowerCase().includes(wanted()) ? [i] : []));
  if (all.length === 1) { choose(all[0]); return; }
  told = true;
  report.replaceChildren(Object.assign(document.createElement('p'), { textContent: all.length ? `${all.length} projects have that in their name. Pick one from the list or point at it in the picture.` : 'No C# or F# project here has that in its name.' }));
});
project.addEventListener('focus', () => project.select());

/* ---------- plate IV: one path of light, five steps ---------- */
let step = 0, run = 0;
const steps = $$('.steps button');
bindTabs(steps, (i) => { step = i; wake(); });

/* ---------- plates V and VI ---------- */
const more = $('#languages');
document.addEventListener('click', (e) => { if (more.open && !more.contains(e.target)) more.open = false; });
bindTabs($$('.ways button'), () => {});
$$('[data-copy]').forEach((button) => {
  const code = $(`#${button.dataset.copy}`);
  let timer;
  button.addEventListener('click', async () => {
    clearTimeout(timer);
    try { await navigator.clipboard.writeText(code.textContent); button.textContent = 'Copied'; $('#status').textContent = 'Copied to the clipboard.'; } catch {
      const range = document.createRange(); range.selectNodeContents(code);
      const selection = getSelection(); selection.removeAllRanges(); selection.addRange(range);
      button.textContent = 'Selected'; $('#status').textContent = 'The clipboard is not available. The text is selected; use your browser’s Copy command.';
    }
    timer = setTimeout(() => { button.textContent = 'Copy'; $('#status').textContent = ''; }, 2400);
  });
});

/* ---------- motion ---------- */
const motion = $('#motion');
function setPaused(v) {
  paused = v;
  root.classList.toggle('motion-paused', v);
  motion.textContent = calmQuery.matches ? 'Reduced motion' : v ? 'Resume motion' : 'Pause motion';
  motion.disabled = calmQuery.matches;
  if (v) { arrive(); clear = asked ? 1 : 0; run = 1; form = current === RISE ? 1 : 0; pull.x = pull.y = 0; }
  wake();
}
motion.addEventListener('click', () => { setPaused(!paused); store.set(paused); });
calmQuery.addEventListener('change', () => setPaused(calmQuery.matches || store.get()));

/* ---------- the hand: look around, take hold of the hole ---------- */
const hand = { x: 0, y: 0, tx: 0, ty: 0, held: false, fromX: 0, fromY: 0 }, pull = { x: 0, y: 0, vx: 0, vy: 0 };
let hole = null, orbits = null, words = null, bird = null, cam = null, over = false;
const grabbable = () => live && !narrow.matches && !travel && Math.abs(place - Math.round(place)) < 0.02 && current !== RISE && current !== PROOF && current !== TRUST;
const reach = (e) => cam && Math.hypot(e.clientX - cam.at[0], e.clientY - cam.at[1]) < Math.max(70, cam.radius * 1.9);
addEventListener('pointermove', (e) => {
  if (e.pointerType === 'touch') return;
  hand.tx = (e.clientX / vw) * 2 - 1; hand.ty = (e.clientY / vh) * 2 - 1;
  if (hand.held) { pull.x = (e.clientX - hand.fromX) / vw; pull.y = (e.clientY - hand.fromY) / vh; pull.vx = pull.vy = 0; } else {
    over = grabbable() && !e.target.closest?.('a, button, input, pre, summary, p, h1, h2') && reach(e) && current !== MAP;
    root.classList.toggle('grab', over);
    if (current === MAP && live && !narrow.matches && !e.target.closest?.('a, button, input, p')) point(e.clientX, e.clientY);
  }
  wake();
}, { passive: true });
addEventListener('pointerdown', (e) => {
  if (e.button || !over || e.pointerType === 'touch') return;
  e.preventDefault(); hand.held = true; hand.fromX = e.clientX - pull.x * vw; hand.fromY = e.clientY - pull.y * vh;
  root.classList.add('grabbing');
});
const release = () => { if (!hand.held) return; hand.held = false; root.classList.remove('grabbing'); if (paused) pull.x = pull.y = 0; wake(); };
addEventListener('pointerup', (e) => { if (e.pointerType === 'touch' && current === MAP && !e.target.closest?.('a, button, input, .copy')) point(e.clientX, e.clientY); });
addEventListener('pointerup', release); addEventListener('pointercancel', release); addEventListener('blur', release);
document.addEventListener('pointerleave', () => { hand.tx = hand.ty = 0; wake(); });
/** The project nearest to the pointer. */
function point(x, y) {
  if (!cam?.spot || performance.now() - typed < 1200) return;
  let best = -1, near = narrow.matches ? 34 : 26;
  NAMES.forEach((_, i) => { const p = cam.spot(i); if (!p) return; const d = Math.hypot(p[0] - x, p[1] - y); if (d < near) { near = d; best = i; } });
  if (best < 0 && Math.hypot(x - cam.at[0], y - cam.at[1]) < cam.radius) best = 0;
  if (best >= 0 && best !== chosen) { choose(best); project.value = ''; }
}

/* ---------- marks: the few names that stand in the picture ---------- */
const mark = (name) => { const e = document.createElement('span'); e.textContent = name; marks.append(e); return e; };
const heavy = ['Microsoft.CodeAnalysis.CSharp', 'Microsoft.CodeAnalysis.Workspaces', 'Microsoft.CodeAnalysis.Features', 'Microsoft.CodeAnalysis.LanguageServer.Protocol', 'Microsoft.CodeAnalysis.CSharp.Features'].map((n) => NAMES.indexOf(n));
const heavyMarks = heavy.map((i) => mark(NAMES[i].replace('Microsoft.CodeAnalysis.', ''))), pickMark = mark(''), guestMarks = ['Claude Code', 'Codex', 'your terminal', 'a reviewer', 'an explorer'].map(mark);
guestMarks.forEach((e) => e.classList.add('guest'));
function put(e, p, shown, flip) {
  e.classList.toggle('is-shown', !!(shown && p));
  if (!p) return;
  e.classList.toggle('flip', !!flip);
  e.style.transform = `translate(${p[0].toFixed(1)}px, ${p[1].toFixed(1)}px)${flip ? ' translateX(-100%)' : ''}`;
}

/* ---------- the camera ---------- */
function fly() {
  const i = Math.min(last - 1, Math.floor(place)), t = place - i, e = t * t * (3 - 2 * t), a = COURSE[i], b = COURSE[i + 1], out = {}, arc = Math.sin(Math.PI * t) ** 2;
  for (const key in a) if (key !== 'swing') out[key] = key === 'r' || key === 'size' ? a[key] * (b[key] / a[key]) ** e : mix(a[key], b[key], e);
  if (narrow.matches) { [out.x, out.y, out.size] = SMALL[i].map((v, n) => (n === 2 ? v * (SMALL[i + 1][n] / v) ** e : mix(v, SMALL[i + 1][n], e))); out.roll *= 0.6; } else for (const key in a.swing) out[key] += a.swing[key] * arc;
  // A wide window has room to spare; a square one has not.
  const wide = vw / vh;
  if (!narrow.matches && wide < 1.6) { if (i + e < 1) out.x += (1 - i - e) * (1.6 - wide) * 0.22; const k = 0.72 + 0.28 * clamp((wide - 1.1) / 0.5); if (i + e < 3.5 || i + e > 4.5) out.size *= i + e > 5.2 ? 1 : k; }
  return out;
}

/* ---------- loop ---------- */
let live = false, raf = 0, before = 0, clock = 40, quality = 1, stale = true, tick = 0, form = 0;
function wake() { stale = true; if (raf || !live) return; before = performance.now(); raf = requestAnimationFrame(frame); }

/*
 * Give up pixels before giving up frames. If that does not make the frames shorter, it was not the
 * pixels: the display or the browser holds the pace, and the picture gets its pixels back. If even the
 * smallest picture is a slide show, the stills are the better page.
 */
const pace = { time: 0, frames: 0, late: 0, fine: 0, limit: 0.0215, tried: [] };
function judge(raw) {
  pace.time += raw; pace.frames++;
  if (raw > pace.limit) { pace.late++; pace.fine = 0; } else pace.fine++;
  if (pace.fine > 90) pace.time = pace.frames = pace.late = pace.fine = 0;
  if (pace.late < 24 && (pace.late < 6 || pace.time < 1.5)) return;
  const mean = pace.time / pace.frames, was = quality;
  pace.time = pace.frames = pace.late = pace.fine = 0;
  if (mean <= pace.limit) return;
  pace.tried.push([quality, mean]);
  if (quality > 0.5) quality = mean > 0.06 ? 0.5 : Math.max(0.5, quality * 0.84);
  else {
    const best = Math.min(...pace.tried.map((t) => t[1]));
    if (best > 0.12) { flat(); return; }
    quality = pace.tried.find((t) => t[1] <= best * 1.1)[0];
    pace.limit = best * 1.4; pace.tried = [];
  }
  if (quality !== was) measure();
}
function frame(now) {
  raf = 0;
  const { gl } = hole.k;
  if (gl.isContextLost()) return;
  const raw = Math.max(0.001, (now - before) / 1000), dt = Math.min(0.05, raw); before = now;
  if (!paused) clock += dt;
  if (travel) {
    travel.t = Math.min(1, travel.t + Math.min(raw, 0.25) / travel.d); // on a slow machine a flight has fewer pictures, not more seconds
    const t = travel.t, e = t < 0.5 ? 4 * t * t * t : 1 - (-2 * t + 2) ** 3 / 2;
    scrollTo({ top: mix(travel.from, travel.to, e), behavior: 'instant' });
    track();
    if (t >= 1) travel = null;
  }
  const ease = (rate) => (paused ? 1 : 1 - Math.exp(-dt * rate)), step_ = (value, want, rate) => { const d = want - value; return Math.abs(d) < 0.0008 ? want : value + d * ease(rate); };
  hand.x = step_(hand.x, paused ? 0 : hand.tx, 2.6); hand.y = step_(hand.y, paused ? 0 : hand.ty, 2.6);
  if (!hand.held && !paused) { // let go, it swings back like something heavy
    pull.vx += (-pull.x * 26 - pull.vx * 5.2) * dt; pull.vy += (-pull.y * 26 - pull.vy * 5.2) * dt; pull.x += pull.vx * dt; pull.y += pull.vy * dt;
  }
  clear = step_(clear, asked ? 1 : 0, 3.2);
  run = step_(run, orbits.stays[step] + (step === 4 ? 0.2 : 0), 1.9);
  form = paused ? (place > 5.6 ? 1 : 0) : clamp(form + clamp((place > 5.62 ? 1 : 0) - form, -dt * 1.6, dt * 0.42));

  const dpr = density(), w = Math.max(2, Math.round(canvas.clientWidth * dpr)), h = Math.max(2, Math.round(canvas.clientHeight * dpr));
  if (canvas.width !== w || canvas.height !== h) { canvas.width = w; canvas.height = h; }
  hole.resize(w, h);
  const view = fly(), at = Math.floor(place), slid = narrow.matches ? clamp(scrollY - tops[at], 0, plates[at].offsetHeight - vh) / vh * (1 - smooth(0, 1, place - at)) : 0, held = 1 - smooth(5.1, 5.8, place);
  view.x += pull.x + hand.x * -0.008 * held; view.y += pull.y - slid; view.turn += hand.x * 0.1; view.tilt += hand.y * 0.05 * held;
  view.sky = view.turn * 0.35 + pull.x * 1.2;
  const near = (n, wide = 0.42) => smooth(wide, wide * 0.25, Math.abs(place - n)), find = near(FIND, 0.7);
  const c = hole.camera(view, w, h), still = calm[current], quiet = narrow.matches || current === TRUST || current === PROOF ? 0 : near(current, 0.4);
  cam = { at: [view.x * vw, view.y * vh], radius: view.size * vh, spot: null };

  const wordy = root.classList.contains('words') || find > 0.01, page = wordy ? words.page(w, h, dpr, tops, scrollY, FIND) : null;
  const look = {
    clock, stars: view.stars, field: view.field, light: view.light, gas: view.gas, outer: view.outer, heat: view.heat, beam: 0.72, few: narrow.matches,
    words: page, wordBend: [narrow.matches ? 0.3 : mix(0.6, 0.46, near(PROOF)), mix(1.6, 0.36, clear)], calm: narrow.matches ? null : [still.x * w, h - (still.y - scrollY) * dpr, still.w * w, still.h * dpr], hush: quiet, bars: [130 / vh, mix(120, 200, near(RISE)) / vh, narrow.matches ? 0 : 1], wordLight: [root.classList.contains('words') ? 1.9 : 0, mix(0.95, 0.075, clear) * find, mix(1.1, 3.4, clear) * find], halo: 0.05,
  };
  hole.draw(c, look);
  const scale = (p) => p && [p[0] / dpr, p[1] / dpr];
  let moving = false;
  // The words of a page step back while the camera is under way, and only then: a page can also come to rest between two plates.
  plates.forEach((p, i) => { const v = narrow.matches || !travel ? '1' : (1 - smooth(0.1, 0.36, Math.abs(place - i))).toFixed(3); if (p.dataset.near !== v) { p.dataset.near = v; p.style.setProperty('--near', v); } });

  const mapped = near(MAP, 0.55);
  if (mapped > 0.01) {
    turnBy = paused ? 0.35 : clock * 0.012;
    moving = orbits.map(c, { show: mapped, turnBy, dt: paused ? 9 : dt, clock });
    if (mapped > 0.9) cam.spot = (i) => (i ? scale(hole.locate(c, orbits.spot(i, turnBy))) : null);
  }
  { // Names stand beside their projects, and the less heavy one gives way where two would meet.
    const p = chosen && !narrow.matches ? cam.spot?.(chosen) : null, taken = p ? [p] : [];
    if (p) pickMark.textContent = NAMES[chosen];
    pickMark.classList.add('is-chosen'); put(pickMark, p, p, p && p[0] > vw - 380);
    heavyMarks.forEach((e, n) => { const q = narrow.matches ? null : cam.spot?.(heavy[n]), free = q && chosen !== heavy[n] && taken.every((o) => Math.abs(o[1] - q[1]) > 24 || Math.abs(o[0] - q[0]) > 260); if (free) taken.push(q); put(e, q, free, q && q[0] + (e.wide ||= e.offsetWidth) > vw - 12); });
  }

  const shown = near(PROOF, 0.5);
  if (shown > 0.01) {
    orbits.trace(c, { show: shown, step, run, clock });
    if (!narrow.matches) steps.forEach((b, n) => { const p = scale(hole.locate(c, orbits.point(orbits.stops[n]))), box = b.offsetParent.getBoundingClientRect(); if (p) b.style.transform = `translate(${(p[0] - box.left - 19).toFixed(1)}px, ${(p[1] - box.top - 22).toFixed(1)}px)`; });
  }

  const joined = near(CONNECT, 0.5);
  if (joined > 0.01) {
    const where = orbits.agents(c, { show: joined, clock });
    guestMarks.forEach((e, n) => { const p = joined > 0.8 && !narrow.matches ? scale(hole.locate(c, orbits.point(where[n]))) : null; put(e, p, p, p && p[0] > vw - 170); });
  } else guestMarks.forEach((e) => put(e, null, false));

  if (form > 0.001 || place > 5.55) {
    const come = smooth(5.5, 5.85, place), tall = narrow.matches;
    bird.draw({ screen: [w, h], centre: [w * (tall ? 0.5 : vw / vh < 1.5 ? 0.7 : 0.68), h * (tall ? 0.66 + slid : 0.53)], scale: h * (tall ? Math.min(0.2, 0.42 * vw / vh) : Math.min(0.375, 0.235 * vw / vh)) * mix(0.7, 1, smooth(0, 1, form)), clock, form, light: 0.95 * come, heat: 2350, lean: [0.22 + hand.x * 0.3, hand.y * 0.12], glide: 0.012 * Math.sin(clock * 2.1 - 0.6) });
  }
  hole.finish(look, paused ? 1 : tick++ & 1023);

  if (current !== RISE && !narrow.matches && (travel || resting >= 0)) reading.textContent = `${view.r < 10 ? view.r.toFixed(1) : view.r.toFixed(0)} radii from the hole. A clock here runs at ${(Math.sqrt(1 - 1 / view.r) * 100).toFixed(0)}% speed.`;
  else reading.textContent = '';
  if (!root.classList.contains('live')) root.classList.add('live');
  stale = false;

  if (!paused && raw < 5) judge(raw);
  if (!live) return;
  if ((!paused || travel || moving || stale) && !document.hidden) raf = requestAnimationFrame(frame);
}
document.addEventListener('visibilitychange', () => { before = performance.now(); wake(); });

/* ---------- start ---------- */
/** From the picture to the stills. That can also happen halfway through a flight, so finish that first. */
function flat() {
  cancelAnimationFrame(raf); raf = 0; live = false; cam = null;
  arrive(); root.classList.add('flat'); root.classList.remove('live', 'words', 'grab', 'grabbing'); words = null; reading.textContent = '';
  plates.forEach((p) => p.style.removeProperty('--near'));
  remeasure();
}
async function start() {
  measure(); track(); setPaused(paused);
  try {
    const k = kit(canvas);
    hole = createHole(k); orbits = createOrbits(k, hole); bird = createPhoenix(k, hole, { few: narrow.matches }); words = createWords(k);
    orbits.choose(0);
  } catch (error) {
    if (location.hostname === 'localhost') console.error(error);
    flat();
    return;
  }
  canvas.addEventListener('webglcontextlost', (e) => { e.preventDefault(); flat(); });
  // The headlines are drawn from the letters on the page, so the letters have to be there.
  await Promise.allSettled(['800 90px Syne', '400 20px Familjen', '700 20px Familjen', '400 16px Cascadia'].map((f) => document.fonts.load(f)));
  if (root.classList.contains('flat')) return;
  live = true; before = performance.now(); remeasure();
  form = place > 5.6 ? 1 : 0;
}
root.classList.replace('no-js', 'js');
start();
window.__phoenixReady = true;
