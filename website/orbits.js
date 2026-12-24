/*
 * Everything that has a place near the hole: the projects of a repository and the references between
 * them, one path of light, and the agents. All of it is seen through the same bent light as the rest.
 */
import { LIGHT, ray } from './spacetime.js';
import { VIEW } from './hole.js';
import { PROJECTS } from './roslyn.js';

const BENT = `${LIGHT}${VIEW}
vec4 bent(vec3 p) {
  float r = max(length(p), 1.02); vec3 d = p / r;
  vec2 side = normalize(vec2(dot(d, right), dot(d, up)) + 1e-9);
  return place(seek(acos(clamp(dot(d, outward), -1., 1.)), 1. / r), side, 1.);
}`;

const LINE = `${BENT}
layout(location = 0) in vec2 at; layout(location = 1) in vec4 ends_; layout(location = 2) in vec4 kind; layout(location = 3) in float glow;
uniform float turnBy, wide, dim, free;
out vec3 on; flat out vec4 how;
vec3 way(float t) {
  float r = mix(mix(ends_.x, ends_.z, t), 1. / mix(1. / ends_.x, 1. / ends_.z, t), free), a = mix(ends_.y, ends_.w, t) + turnBy;
  return vec3(cos(a) * r, kind.z * sin(t * PI), sin(a) * r);
}
void main() {
  float bright = dim + glow;
  if (bright < .004) { gl_Position = vec4(3., 3., 0., 1.); return; }
  float t = at.x, by = mix(.03, .3, free); vec4 p = bent(way(t));
  vec2 run = (bent(way(t + by)).xy - bent(way(t - by)).xy) * screen; run /= max(length(run), 1e-5);
  on = vec3(t, at.y, bright); how = vec4(kind.x, kind.y, glow, kind.w);
  gl_Position = p + vec4(vec2(-run.y, run.x) * at.y * wide * kind.w * (1. + glow) * screen.y / 900. * 2. / screen, 0., 0.);
}`;
const LIT = `
in vec3 on; flat in vec4 how; out vec4 color; uniform vec3 cold, hot; uniform float clock, pulse;
void main() {
  float soft = exp(-on.y * on.y * 4.5), run = fract(on.x * how.x - clock * pulse + how.y), beat = how.x > 0. ? exp(-run * 9.) : 0.;
  color = vec4(mix(cold, hot, smoothstep(0., .14, how.z)) * on.z * soft * (.75 + beat * 3.), 0.);
}`;
const DOT = `${BENT}
layout(location = 0) in vec4 spot; layout(location = 1) in float glow;
uniform float turnBy, wide, dim, fire; uniform vec3 cold, hot; out vec4 tint;
void main() {
  float a = spot.y + turnBy; vec4 p = bent(vec3(cos(a) * spot.x, 0., sin(a) * spot.x));
  float s = screen.y / 900.;
  gl_Position = p; gl_PointSize = (2.6 + spot.z * 2.1) * wide * s * (1. + .55 * glow) * 2.4;
  tint = vec4(mix(cold, hot, smoothstep(0., .3, glow)) * (dim * spot.w + glow * fire), 1.);
}`;
const ROUND = 'in vec4 tint; out vec4 color; void main() { vec2 p = gl_PointCoord * 2. - 1.; float r = length(p); color = vec4(tint.rgb * (smoothstep(.46, .34, r) * 1.2 + exp(-r * r * 6.) * .55) * smoothstep(1., .8, r), 0.); }';

/** Lines, each with two ends in the plane of the disc: [r, turn, r, turn], and [beats, phase, lift, width]. */
function lines(k, program, rows, kinds, steps) {
  const { gl } = k, n = rows.length / 4, strip = new Float32Array((steps + 1) * 4), glow = new Float32Array(n);
  for (let i = 0; i <= steps; i++) strip.set([i / steps, -1, i / steps, 1], i * 4);
  const { vao, buffers } = k.shape([[2, strip], [4, rows, 1], [4, kinds, 1], [1, glow, 1]]);
  return {
    glow,
    move(rows) { gl.bindBuffer(gl.ARRAY_BUFFER, buffers[1]); gl.bufferData(gl.ARRAY_BUFFER, rows, gl.DYNAMIC_DRAW); },
    draw(all) {
      gl.bindBuffer(gl.ARRAY_BUFFER, buffers[3]); gl.bufferData(gl.ARRAY_BUFFER, glow, gl.DYNAMIC_DRAW);
      program(all); gl.bindVertexArray(vao); gl.drawArraysInstanced(gl.TRIANGLE_STRIP, 0, (steps + 1) * 2, n);
    },
  };
}
function dots(k, program, rows) {
  const { gl } = k, n = rows.length / 4, glow = new Float32Array(n), { vao, buffers } = k.shape([[4, rows], [1, glow]]);
  return {
    glow,
    move(rows) { gl.bindBuffer(gl.ARRAY_BUFFER, buffers[0]); gl.bufferData(gl.ARRAY_BUFFER, rows, gl.DYNAMIC_DRAW); },
    draw(all) {
      gl.bindBuffer(gl.ARRAY_BUFFER, buffers[1]); gl.bufferData(gl.ARRAY_BUFFER, glow, gl.DYNAMIC_DRAW);
      program(all); gl.bindVertexArray(vao); gl.drawArrays(gl.POINTS, 0, n);
    },
  };
}
const near = (a, b) => b + Math.round((a - b) / (Math.PI * 2)) * Math.PI * 2;
const follow = (now, want, rate) => { let moving = false; for (let i = 0; i < now.length; i++) { const d = want[i] - now[i]; if (Math.abs(d) > 0.002) { now[i] += d * rate; moving = true; } else now[i] = want[i]; } return moving; };

/* ---------- the repository ---------- */
export const NAMES = PROJECTS.map((p) => p[0]);
const USERS = PROJECTS.map(() => []);
PROJECTS.forEach((p, i) => p[4].forEach((o) => USERS[o].push(i)));
/** Every project that would feel a change in this one, with the number of steps to it. */
export function impact(i) {
  const steps = new Map([[i, 0]]), queue = [i];
  for (let a; (a = queue.shift()) !== undefined;) for (const b of USERS[a]) if (!steps.has(b)) { steps.set(b, steps.get(a) + 1); queue.push(b); }
  return steps;
}
/** The shortest chain of references from a project to the one in the middle. */
export function chain(i) {
  const from = new Map([[i, -1]]), queue = [i];
  for (let a; (a = queue.shift()) !== undefined;) { if (!a) break; for (const b of PROJECTS[a][4]) if (!from.has(b)) { from.set(b, a); queue.push(b); } }
  if (!from.has(0)) return [];
  const way = []; for (let a = 0; a !== -1; a = from.get(a)) way.unshift(a);
  return way;
}
const AZ = PROJECTS.map((p) => p[3] / 10000 * Math.PI * 2), RADIUS = PROJECTS.map((p) => Math.max(1.3, p[2] / 100));

export function createOrbits(k, hole) {
  const line = k.program(LINE, LIT), dot = k.program(DOT, ROUND), { gl } = k;
  const HOT = [1, 0.3, 0.045], COLD = [0.16, 0.27, 0.46];

  const weight = PROJECTS.map((_, i) => impact(i).size - 1);
  const stars = dots(k, dot, new Float32Array(PROJECTS.flatMap((p, i) => [RADIUS[i], AZ[i], i ? Math.sqrt(weight[i]) * 0.36 : -1.2, p[1] < 0 ? 0.42 : i ? 1 : 0])));
  const ties = PROJECTS.flatMap((p, i) => p[4].map((o) => [i, o]));
  const web = lines(k, line, new Float32Array(ties.flatMap(([a, b]) => [RADIUS[b], AZ[b] === 0 && !b ? AZ[a] - 0.5 : near(AZ[a], AZ[b]), RADIUS[a], AZ[a]])), new Float32Array(ties.flatMap(([a], i) => [1, (i * 0.618) % 1, 0.12 + 0.5 * ((i * 0.37) % 1), 0.8])), 20);
  const wantStar = new Float32Array(PROJECTS.length), wantTie = new Float32Array(ties.length);

  // A path of light that comes in, swings past the hole and leaves: the way a question becomes an answer.
  const path = ray(3.35, 161, 60), first = path[80][1], bend = [], AIM = 2.52;
  const at = path.map(([r, a]) => [r, AIM - (a - first)]);
  for (let i = 0; i < at.length - 1; i++) bend.push([at[i][0], at[i][1], at[i + 1][0], at[i + 1][1]]);
  const light = lines(k, line, new Float32Array(bend.flat()), new Float32Array(bend.flatMap(() => [0, 0, 0, 1.5])), 6);
  const reached = (r, from, way) => { let i = from; while (at[i][0] < r) i += way; return i; };
  const STAY = [reached(13.5, 80, -1), reached(6, 80, -1), 80, reached(6, 80, 1), reached(13.5, 80, 1)], STOPS = STAY.map((i) => at[i]);
  const beads = dots(k, dot, new Float32Array(STOPS.flatMap(([r, a]) => [r, a, 2.2, 1])));

  // Five guests of one engine. Each trails its orbit behind it and sends its questions down.
  const GUESTS = [[4.7, 0.2], [5.9, 2.3], [7.2, 3.9], [8.4, 5.4], [6.6, 1.25]];
  const guests = dots(k, dot, new Float32Array(GUESTS.length * 4)), trails = lines(k, line, new Float32Array(GUESTS.length * 8), new Float32Array(GUESTS.flatMap((_, i) => [0, 0, 0, 1.1, 2, i * 0.29, 0.5, 1]).flat()), 72);

  return {
    stops: STOPS, stays: STAY.map((i) => i / (bend.length - 1)),
    spot: (i, turnBy) => [Math.cos(AZ[i] + turnBy) * RADIUS[i], 0, Math.sin(AZ[i] + turnBy) * RADIUS[i]],
    point: ([r, a], turnBy = 0) => [Math.cos(a + turnBy) * r, 0, Math.sin(a + turnBy) * r],
    /** Lights up a project, all that depend on it, and its own way to the middle. */
    choose(i) {
      wantStar.fill(0); wantTie.fill(0);
      const felt = impact(i), way = chain(i), on = new Set(way);
      for (const [j, step] of felt) wantStar[j] = j === i ? 1.6 : 0.95 / (1 + step * 0.35);
      ties.forEach(([a, b], n) => { if (felt.has(b) && felt.has(a) && felt.get(a) === felt.get(b) + 1) wantTie[n] = 0.42 / (1 + felt.get(b) * 0.6); if (on.has(a) && on.has(b) && way.indexOf(b) === way.indexOf(a) + 1) wantTie[n] = 1.1; });
      for (const j of way) wantStar[j] = Math.max(wantStar[j], j ? 1.2 : 0);
      if (!i) wantTie.forEach((v, n) => { wantTie[n] = v * 0.8; });
      return { felt, way };
    },
    map(cam, { show, turnBy, dt, clock }) {
      const moving = follow(stars.glow, wantStar, 1 - Math.exp(-dt * 6)) | follow(web.glow, wantTie, 1 - Math.exp(-dt * 5));
      gl.blendFunc(gl.ONE, gl.ONE);
      const all = { ...cam, turnBy, clock, cold: COLD.map((v) => v * show), hot: HOT.map((v) => v * show) };
      web.draw({ ...all, dim: 0.03, wide: 1.5, pulse: 0.32, free: 0 }); stars.draw({ ...all, dim: 0.6, wide: 1, fire: 0.9 });
      return moving;
    },
    trace(cam, { show, step, run, clock }) {
      // The part already travelled burns; the rest waits.
      const reach = run * (bend.length - 1);
      for (let i = 0; i < bend.length; i++) light.glow[i] = Math.max(0, Math.min(1, reach - i + 1)) * (0.35 + 1.5 * Math.exp(-(((i - reach) / 5) ** 2)));
      STOPS.forEach((_, i) => { beads.glow[i] = i === step ? 1.5 : i < step ? 0.5 : 0; });
      gl.blendFunc(gl.ONE, gl.ONE);
      const all = { ...cam, turnBy: 0, clock, pulse: 0, cold: COLD.map((v) => v * show), hot: HOT.map((v) => v * show) };
      light.draw({ ...all, dim: 0.5, wide: 1.5, free: 1 }); beads.draw({ ...all, dim: 0.9, wide: 1.5, fire: 1.9 });
    },
    agents(cam, { show, clock }) {
      const ends = new Float32Array(GUESTS.length * 8), spots = new Float32Array(GUESTS.length * 4), where = [];
      GUESTS.forEach(([r, a], i) => {
        const now = a + clock * 1.1 / r ** 1.5; where.push([r, now]);
        ends.set([r, now - 1.5, r, now, r, now, 1.25, now + 1.3], i * 8); spots.set([r, now, 3.4, 1], i * 4);
        trails.glow[i * 2] = 0.55; trails.glow[i * 2 + 1] = 0.3; guests.glow[i] = 1.1;
      });
      trails.move(ends); guests.move(spots);
      gl.blendFunc(gl.ONE, gl.ONE);
      const all = { ...cam, turnBy: 0, clock, dim: 0, cold: COLD.map((v) => v * show), hot: [0.62 * show, 0.85 * show, 1.1 * show] };
      trails.draw({ ...all, wide: 1.6, pulse: 0.4, free: 0 }); guests.draw({ ...all, wide: 1.1, fire: 1.9 });
      return where;
    },
  };
}
