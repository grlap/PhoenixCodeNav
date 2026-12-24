/*
 * Light around a black hole that does not turn (the Schwarzschild metric), in units of the horizon
 * radius. A light path stays in one plane, and in that plane it is a curve u(φ), where u = 1/r:
 *
 *     u'' = 3/2·u² − u        with u = 0 and u' = 1/b far away
 *
 * so one number, the impact parameter b, names the whole path. Every path is computed once, below.
 * After that the picture needs a few look-ups for each pixel instead of a walk along each ray.
 */
export const CRITICAL = Math.sqrt(27) / 2; // paths with a smaller b end in the hole
const ROWS = 256, HALF = 512, STEP = 0.0035;

const bOf = (half, s) => (half ? CRITICAL / Math.max(1e-9, 1 - s * s) : CRITICAL * (1 - s * s));

/** The table of all light paths: u at equal steps of φ, and the φ at which each path turns or ends. */
export function paths() {
  const width = HALF * 2, bend = new Float32Array(width * ROWS), end = new Float32Array(width), track = new Float64Array(6000);
  for (let half = 0; half < 2; half++) for (let i = 0; i < HALF; i++) {
    // Columns crowd towards the critical path, where a hair's breadth decides between out and in.
    const s = (i + 0.5) / HALF, b = bOf(half, s), at = half * HALF + i;
    let u = 0, v = 1 / b, n = 0, stop = 0;
    track[0] = 0;
    // Wide paths are nearly straight and shallow, so they need no more steps than the others.
    for (; n < track.length - 1;) {
      const f = (x) => 1.5 * x * x - x, h = STEP;
      const k1 = v, l1 = f(u), k2 = v + h / 2 * l1, l2 = f(u + h / 2 * k1), k3 = v + h / 2 * l2, l3 = f(u + h / 2 * k2), k4 = v + h * l3, l4 = f(u + h * k3);
      const nu = u + h / 6 * (k1 + 2 * k2 + 2 * k3 + k4), nv = v + h / 6 * (l1 + 2 * l2 + 2 * l3 + l4);
      track[++n] = nu;
      if (half && nv <= 0) { stop = (n - 1 + v / (v - nv)) * h; break; }
      if (!half && nu >= 1) { stop = (n - 1 + (1 - u) / (nu - u)) * h; break; }
      u = nu; v = nv;
    }
    if (!stop) stop = n * STEP;
    end[at] = stop;
    for (let j = 0; j < ROWS; j++) {
      const x = Math.min(n - 1e-6, j / (ROWS - 1) * stop / STEP), k = Math.floor(x);
      bend[j * width + at] = Math.min(1, track[k] + (track[k + 1] - track[k]) * (x - k));
    }
  }
  return { width, rows: ROWS, bend, end };
}

/** Where a camera at radius r meets every path: one column for each angle α away from the hole. */
export function lens(table, columns = 512) {
  const { width, rows, bend, end } = table, data = new Float32Array(columns * 2 * 4);
  const view = { columns, data, r: 0, edge: 0 };
  const u = (at, j) => bend[j * width + at];
  /** φ at which path `x` first reaches u. */
  function reach(x, target) {
    const half = x >= HALF ? 1 : 0, p = Math.min(HALF - 1.001, Math.max(0, x - half * HALF)), i = half * HALF + Math.floor(p), f = p % 1;
    let lo = 0, hi = rows - 1;
    while (hi - lo > 1) { const mid = (lo + hi) >> 1; if (u(i, mid) + (u(i + 1, mid) - u(i, mid)) * f < target) lo = mid; else hi = mid; }
    const a = u(i, lo) + (u(i + 1, lo) - u(i, lo)) * f, c = u(i, hi) + (u(i + 1, hi) - u(i, hi)) * f, stop = end[i] + (end[i + 1] - end[i]) * f;
    return [(lo + Math.min(1, Math.max(0, (target - a) / Math.max(1e-9, c - a)))) / (rows - 1) * stop, stop];
  }
  view.at = (r) => {
    if (view.r === r) return false;
    const uc = 1 / r, slow = Math.sqrt(1 - uc);
    const inside = CRITICAL * slow / r, edge = r >= 1.5 ? Math.asin(Math.min(1, inside)) : Math.PI - Math.asin(Math.min(1, inside));
    view.r = r; view.edge = edge;
    for (let half = 0; half < 2; half++) for (let i = 0; i < columns; i++) {
      const s = (i + 0.5) / columns, alpha = half ? edge + (Math.PI - edge) * s * s : edge * (1 - s * s), b = r * Math.sin(alpha) / slow, o = (half * columns + i) * 4;
      let x, start, left, fate = half;
      if (half) {
        const wide = Math.max(b, CRITICAL * 1.000001);
        x = HALF + Math.min(HALF - 1, Math.max(0, Math.sqrt(1 - CRITICAL / wide) * HALF - 0.5));
        const [phi, stop] = reach(x, uc);
        start = alpha < Math.PI / 2 ? phi : 2 * stop - phi; left = 2 * stop - start;
      } else {
        x = Math.min(HALF - 1, Math.max(0, Math.sqrt(Math.max(0, 1 - b / CRITICAL)) * HALF - 0.5));
        const [phi, stop] = reach(x, uc);
        start = phi; left = stop - phi;
      }
      data[o] = x; data[o + 1] = start; data[o + 2] = left; data[o + 3] = fate;
    }
    return true;
  };
  /** The same search as `seek` below, for the few things the page itself has to find. */
  view.find = (psi, target) => {
    let lo = 0, hi = Math.PI;
    for (let i = 0; i < 18; i++) {
      const a = (lo + hi) / 2, half = a > view.edge ? 1 : 0, s = half ? Math.sqrt((a - view.edge) / (Math.PI - view.edge)) : Math.sqrt(Math.max(0, 1 - a / view.edge));
      const p = Math.min(columns - 1.001, Math.max(0, s * columns - 0.5)), o = (half * columns + Math.floor(p)) * 4, f = p % 1, v = (c) => data[o + c] + (data[o + 4 + c] - data[o + c]) * f;
      const start = v(1), left = v(2);
      let near;
      if (psi > left) near = !half;
      else {
        const x = Math.min(HALF - 1.001, Math.max(0, v(0) - half * HALF)), c = half * HALF + Math.floor(x), g = x % 1, stop = end[c] + (end[c + 1] - end[c]) * g;
        let phi = start + psi; if (half && phi > stop) phi = 2 * stop - phi;
        const y = Math.min(1, Math.max(0, phi / stop)) * (rows - 1), j = Math.min(rows - 2, Math.floor(y)), h = y - j, at = (c, j) => bend[j * width + c];
        near = (at(c, j) + (at(c + 1, j) - at(c, j)) * g) * (1 - h) + (at(c, j + 1) + (at(c + 1, j + 1) - at(c, j + 1)) * g) * h > target;
      }
      if (near) lo = a; else hi = a;
    }
    return (lo + hi) / 2;
  };
  return view;
}

/** A light path that passes the hole at the impact parameter b: its points as [r, φ], from far to far. */
export function ray(b, points, nearest) {
  const h = 0.002, track = [];
  let u = 0, v = 1 / b, phi = 0;
  while (u >= 0 && phi < 12) {
    if (u > 1 / nearest) track.push([1 / u, phi]);
    const f = (x) => 1.5 * x * x - x, k1 = v, l1 = f(u), k2 = v + h / 2 * l1, l2 = f(u + h / 2 * k1), k3 = v + h / 2 * l2, l3 = f(u + h / 2 * k2), k4 = v + h * l3, l4 = f(u + h * k3);
    u += h / 6 * (k1 + 2 * k2 + 2 * k3 + k4); v += h / 6 * (l1 + 2 * l2 + 2 * l3 + l4); phi += h;
  }
  return Array.from({ length: points }, (_, i) => track[Math.round(i / (points - 1) * (track.length - 1))]);
}

/**
 * The same tables read by shaders. `look(α)` gives the path seen at angle α from the hole;
 * `depth(path, swept)` the u it has reached after turning by `swept` around the hole.
 */
export const LIGHT = `
uniform sampler2D paths, ends, seen;
uniform float edge;
const float PI = 3.14159265359, HALF = ${HALF}., ROWS = ${ROWS}.;
struct Path { float x, start, left, fate; };
Path look(float a) {
  float n = float(textureSize(seen, 0).x) * .5, away = step(edge, a);
  float s = away > .5 ? sqrt(max(0., a - edge) / (PI - edge)) : sqrt(max(0., 1. - a / edge));
  float p = clamp(s * n - .5, 0., n - 1.001), i = floor(p);
  vec4 v = mix(texelFetch(seen, ivec2(int(away * n + i), 0), 0), texelFetch(seen, ivec2(int(away * n + i) + 1, 0), 0), p - i);
  return Path(v.x, v.y, v.z, away);
}
float depth(Path q, float swept) {
  float base = q.fate * HALF, p = clamp(q.x - base, 0., HALF - 1.001), i = floor(p), f = p - i;
  int c = int(base + i);
  float stop = mix(texelFetch(ends, ivec2(c, 0), 0).r, texelFetch(ends, ivec2(c + 1, 0), 0).r, f), phi = q.start + swept;
  if (q.fate > .5 && phi > stop) phi = 2. * stop - phi;
  float y = clamp(phi / stop, 0., 1.) * (ROWS - 1.), j = min(floor(y), ROWS - 2.), g = y - j;
  int k = int(j);
  vec2 a = vec2(texelFetch(paths, ivec2(c, k), 0).r, texelFetch(paths, ivec2(c, k + 1), 0).r), b = vec2(texelFetch(paths, ivec2(c + 1, k), 0).r, texelFetch(paths, ivec2(c + 1, k + 1), 0).r);
  vec2 v = mix(a, b, f);
  return mix(v.x, v.y, g);
}
float impact(Path q) { float s = (q.x + .5 - q.fate * HALF) / HALF; return q.fate > .5 ? ${CRITICAL.toFixed(6)} / max(1e-6, 1. - s * s) : ${CRITICAL.toFixed(6)} * (1. - s * s); }
/** The angle from the hole at which something at distance r, turned by ψ from the observer, is seen. u = 0 is infinitely far. */
float seek(float psi, float u) {
  float lo = 0., hi = PI;
  for (int i = 0; i < 18; i++) {
    float m = (lo + hi) * .5;
    Path q = look(m);
    // Too close to the hole: the path ends in it, or is still nearer than the thing when it gets there.
    bool near = q.fate < .5 ? (psi > q.left || depth(q, psi) > u) : (psi < q.left && depth(q, psi) > u);
    if (near) lo = m; else hi = m;
  }
  return (lo + hi) * .5;
}
`;
