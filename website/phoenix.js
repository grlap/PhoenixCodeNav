/*
 * The bird. Every feather is one ribbon of the same glowing gas as the disc, hung on a small skeleton:
 * shoulder, elbow, wrist and tip. Before it is a bird, each ribbon is a strand in orbit, and `form`
 * takes it from one to the other.
 */
import { NOISE } from './hole.js';

const WING = 0, TAIL = 1, BODY = 2, CREST = 3, HEAD = 4;
const STEPS = 40;

/** One row for each feather: kind, place along the limb, side, length, width, layer, seed, heat. */
function feathers(few) {
  const list = [], add = (...row) => list.push(row);
  let seed = 7;
  const rnd = () => { seed = (seed * 16807) % 2147483647; return seed / 2147483647; };
  for (const side of [-1, 1]) {
    // Flight feathers first, then three rows of coverts, each shorter, hotter and nearer the bone.
    for (const [layer, n, long, wide] of [[0, few ? 20 : 30, 1, 0.052], [1, few ? 18 : 30, 0.6, 0.04], [2, few ? 16 : 28, 0.36, 0.032], [3, few ? 12 : 24, 0.2, 0.026]])
      for (let i = 0; i < n; i++) add(WING, (i + 0.35 + rnd() * 0.3) / n, side, long * (0.93 + rnd() * 0.14), wide * (0.9 + rnd() * 0.25), layer, rnd(), 0);
  }
  for (let i = 0; i < 13; i++) { const x = (i - 6) / 6; add(TAIL, x, 1, 1.75 - Math.abs(x) * 0.75 + rnd() * 0.14, 0.05, 0, rnd(), 0); }
  for (let i = 0; i < 16; i++) { const x = (i - 7.5) / 7.5; add(TAIL, x * 0.9, 1, 0.72 - Math.abs(x) * 0.2 + rnd() * 0.12, 0.045, 1, rnd(), 0); }
  for (let row = 0; row < 13; row++) for (let i = 0; i < 7; i++) add(BODY, (row + rnd() * 0.4) / 13, (i - 3) / 3, 0.17 + rnd() * 0.05, 0.03, 0, rnd(), 0);
  for (let i = 0; i < 9; i++) add(CREST, i / 8, 1, 0.3 - Math.abs(i / 8 - 0.45) * 0.2 + rnd() * 0.05, 0.013, 0, rnd(), 0);
  for (let i = 0; i < 9; i++) add(HEAD, i / 8, 1, 0.16, 0.024, 0, rnd(), 0);
  return new Float32Array(list.flat());
}

const SHAPE = `
uniform vec2 screen, centre; uniform float scale, clock, form, beat, glide; uniform vec2 lean;
const float TAU = 6.28318531;
mat2 spinBy(float a) { float c = cos(a), s = sin(a); return mat2(c, s, -s, c); }
vec2 way(float a) { return vec2(cos(a), sin(a)); }
/** The angle of each joint. The outer ones follow the shoulder with a delay, as a real wing does. */
vec3 joints(float t) {
  float flap = beat;
  return vec3(.34 + .4 * flap * sin(t), .84 + .36 * flap * sin(t - .55), .34 + .6 * flap * sin(t - 1.15));
}
vec3 bone(float s, vec3 j) {
  vec2 a = vec2(.05, .12), b = a + way(j.x) * .27, c = b + way(j.y) * .3, d = c + way(j.z) * .42;
  float n = 1. - s;
  vec2 p = a * n * n * n + b * 3. * n * n * s + c * 3. * n * s * s + d * s * s * s;
  return vec3(p, .16 * sin(s * 2.4) - .1 * s);
}
vec2 curve(vec2 a, vec2 b, vec2 c, vec2 d, float t) { float n = 1. - t; return a * n * n * n + b * 3. * n * n * t + c * 3. * n * t * t + d * t * t * t; }
/** From the breast up the neck, over the crown and down to the point of the beak. */
vec2 neck(float t) {
  float nod = .012 * sin(clock * 1.3);
  vec2 p = t < .74 ? curve(vec2(0., .08), vec2(-.07, .27), vec2(-.055, .5), vec2(.055, .515), t / .74) : curve(vec2(.055, .515), vec2(.105, .522), vec2(.15, .508), vec2(.178, .452), (t - .74) / .26);
  return p + vec2(nod, nod * .6) * smoothstep(.2, .8, t);
}
/** A point t of the way along a feather of the finished bird. */
vec3 bird(vec4 a, vec4 b, float t) {
  float kind = a.x, s = a.y, side = a.z, len = a.w, layer = b.y, seed = b.z, T = clock * 2.1;
  if (kind < .5) {
    vec3 j = joints(T); vec3 root = bone(s, j);
    float late = .62 * beat * (sin(T - 1.15) - sin(T - 1.95));
    float aim = mix(-1.95, j.z - .1, pow(s, 1.15)), reach = len * (.4 + .62 * smoothstep(0., .8, s) - .16 * smoothstep(.86, 1., s));
    float curl = mix(-.2, .62, s) * (layer < .5 ? 1. : .6) - late * (.5 + s);
    vec2 p = root.xy; float n = 6.;
    // The feather bends more and more towards its end.
    for (float i = 0.; i < n; i++) { float x = (i + .5) / n * t; p += way(aim + curl * x * x * 1.6 + .05 * sin(x * 7. - T * 1.7 + seed * 6.) * x) * reach * t / n; }
    vec3 q = vec3(p, root.z - .1 * t * (1. - layer * .2) - layer * -.012);
    q.x *= side; return q;
  }
  if (kind < 1.5) {
    float aim = -1.5708 + s * (layer < .5 ? .5 : .8), wave = sin(t * 4.4 - T * .9 + s * 2.4) * .085 * t + sin(t * 2.1 - T * .55 + seed * 5.) * .09 * t * t;
    vec2 d = way(aim), root = vec2(s * .06, -.27);
    // Long plumes fall, sweep out to the sides and lift their ends.
    vec2 p = root + d * len * t + vec2(-d.y, d.x) * (wave + s * .5 * t * t * (layer < .5 ? 1. : .3)) + vec2(0., .5 * abs(s) * t * t * t * (layer < .5 ? 1. : 0.));
    return vec3(p, -.12 * t + .03 * layer);
  }
  if (kind < 2.5) {
    float y = mix(.16, -.36, s), wide = .115 * sqrt(max(0., 1. - pow((s - .32) / .72, 2.)));
    vec2 root = vec2(side * wide + .01, y); float aim = -1.5708 + side * .34;
    return vec3(root + way(aim) * len * t, .12 * (1. - side * side) + .02);
  }
  if (kind < 3.5) {
    vec2 h = neck(.66); float aim = mix(1.75, 2.95, s) + .1 * sin(T * 1.3 + s * 3.);
    vec2 p = h + way(aim) * (.03 + len * t); p += vec2(-.09, -.05) * t * t + vec2(-.02, .05) * t * t * sin(1.2 + T * .7 + s * 4.);
    return vec3(p, .1);
  }
  // Neck and head: strands that run up from the breast and gather towards the beak.
  float o = s * 2. - 1.; vec2 n = neck(t), run = normalize(neck(min(1., t + .02)) - neck(max(0., t - .02)));
  float w = mix(.095, .034, smoothstep(0., .5, t)) + .016 * exp(-pow((t - .74) / .1, 2.)); w *= 1. - smoothstep(.8, 1., t);
  return vec3(n + vec2(-run.y, run.x) * o * w, .1);
}
/** The same strand while it is still gas in orbit. */
vec3 orbit(vec4 a, vec4 b, float t) {
  float seed = b.z, r = .34 + .62 * fract(seed * 7.31 + a.y * .37), az = seed * TAU * 3. + a.y * 5. + clock * .55 / pow(r, 1.5) + t * (1.1 + seed * .8);
  vec3 p = vec3(cos(az) * r, 0., sin(az) * r);
  p.yz = spinBy(.34) * p.yz; p.xy = spinBy(.22) * p.xy;
  return p;
}
vec3 strand(vec4 a, vec4 b, float t) {
  // Each strand leaves its orbit in its own time; the roots go first and the ends are pulled after them.
  float lateBy = b.z * .3 + a.y * .2 * step(a.x, .5), k = clamp((form * 1.75 - lateBy - t * .25) / .95, 0., 1.); k = k * k * (3. - 2. * k);
  vec3 p = orbit(a, b, t), q = bird(a, b, t);
  vec3 m = mix(p, q, k); m.xy += vec2(-p.y, p.x) * sin(k * 3.1416) * .35;
  return m;
}
vec4 project(vec3 p) {
  p.xz = spinBy(lean.x) * p.xz; p.yz = spinBy(lean.y) * p.yz;
  p.y += glide;
  float d = 3.4 / (3.4 - p.z);
  return vec4((centre + p.xy * d * scale) / screen * 2. - 1., 0., 1.);
}
`;

const RIBBON = `${SHAPE}
layout(location = 0) in vec2 at; layout(location = 1) in vec4 a; layout(location = 2) in vec4 b;
out vec2 on; flat out vec4 kind; out float fire;
void main() {
  float t = at.x, h = .02;
  vec4 p = project(strand(a, b, t)), q = project(strand(a, b, min(1., t + h))), o = project(strand(a, b, max(0., t - h)));
  vec2 run = (q.xy - o.xy) * screen; run /= max(length(run), 1e-5);
  // The outline of a feather: a narrow root, the widest part past the middle, a long point.
  float k = a.x, w = b.x * (k < .5 ? pow(t, .4) * pow(1. - t, .55) * 1.75 : k < 1.5 ? (b.y < .5 ? .12 + .85 * pow(t, 1.6) + .62 * exp(-pow((t - .89) / .075, 2.)) : pow(t, .5) * pow(1. - t, .7) * 1.7) * pow(smoothstep(1., .9, t), .8) : k < 2.5 ? pow(t, .4) * pow(1. - t, .7) * 1.9 : k < 3.5 ? pow(1. - t, .6) * 1.2 : 1. - .55 * t);
  w = mix(.012 + .02 * b.z, w, smoothstep(.3, .9, form));
  on = vec2(t, at.y); kind = vec4(a.x, b.y, b.z, a.y);
  fire = form;
  gl_Position = p + vec4(vec2(-run.y, run.x) * at.y * w * scale * 2. / screen, 0., 0.);
}`;

const FEATHER = `
in vec2 on; flat in vec4 kind; in float fire; out vec4 color;
uniform sampler2D gas, body; uniform float clock, light, heat;
vec3 glowing(float t) { return texture(body, vec2(log(clamp(t, 1000., 16000.) / 1000.) / log(16.), .5)).rgb; }
void main() {
  float t = on.x, v = on.y, e = abs(v), layer = kind.y, seed = kind.z;
  // Barbs leave the shaft at an angle; the gas streams along them towards the end of the feather.
  float along = t * (kind.x < 1.5 && kind.x > .5 ? 3.2 : 1.3) - e * .16 - clock * .11;
  float barb = texture(gas, vec2(seed * 3.7 + v * .015, along * 1.1 - e * .32 + seed)).y, flow = texture(gas, vec2(v * .11 + seed * 5., along * .23)).x, fine = texture(gas, vec2(seed + v * .02, along * 3.6 - e * .9)).x;
  bool plume = kind.x > .5 && kind.x < 1.5 && layer < .5;
  float shaft = exp(-e * e * (plume ? 700. : 260.)) * (1. - t * .75) * (plume ? .55 : .8), rim = 1. - smoothstep(.55, 1., e + (barb - .5) * .9);
  float strand = smoothstep(.36, .74, barb) * .9 + smoothstep(.42, .78, fine) * .6 + smoothstep(.4, .8, flow) * .45;
  // It burns away towards its end.
  float whole = smoothstep(0., .22, 1.12 - t - (flow - .3) * .75 - (barb - .5) * .35);
  // A long plume ends in a flame: a bright drop inside a fan of thin strands.
  float drop = length(vec2((t - .9) / .062, v * (1.5 + 5. * max(0., t - .9)))), eye = plume ? exp(-pow(drop / .62, 2.)) * (.45 + 1.1 * barb) : 0.;
  if (plume) { strand *= mix(.5, 1.15, smoothstep(.3, .9, t)); whole = mix(whole, 1., .8) * smoothstep(1., .9, t + (barb - .5) * .1); }
  float dense = mix(strand * (1. - e * e), strand * rim * whole + shaft + eye * 1.6, smoothstep(.25, .9, fire));
  float warm = heat * (1.12 - .6 * t + .05 * layer + .3 * shaft + .35 * eye) * (.8 + .3 * dense);
  if (kind.x > 3.5) { dense *= mix(1.25, .85, smoothstep(.7, 1., t)); warm = heat * (1.02 + .3 * smoothstep(.5, .95, t)); }
  color = vec4(glowing(warm) * pow(warm / heat, 3.2) * dense * light * (kind.x < .5 ? .5 - .07 * layer : .45) * smoothstep(0., .1, t), 0.);
}`;

const EMBER = `${NOISE}${SHAPE}
uniform sampler2D body; uniform float light; uniform sampler2D roll; out vec3 tint;
void main() {
  ivec2 k = ivec2(gl_VertexID, 11); int n = textureSize(roll, 0).x;
  float life = 2.4 + hash(k, 1) * 4.5, age = fract(clock / life + hash(k, 2));
  int f = min(n - 1, int(hash(k, 3) * float(n)));
  vec4 a = texelFetch(roll, ivec2(f, 0), 0), b = texelFetch(roll, ivec2(f, 1), 0);
  // Sparks leave the feathers near their ends and are carried down and away.
  vec3 p = strand(a, b, mix(.35, 1., sqrt(hash(k, 4))));
  float s = age * life, w = hash(k, 5) * TAU;
  p += vec3(cos(w) * .1, -.09 - .07 * hash(k, 6), sin(w) * .16) * s + vec3(sin(s * 1.7 + w), cos(s * 1.3 + w * 2.), 0.) * .035 * s;
  gl_Position = project(p);
  float cool = 1. - age, big = pow(hash(k, 7), 6.);
  gl_PointSize = max(1.5, (1.3 + 3.4 * big) * scale / 420.);
  tint = texture(body, vec2(.12 + .22 * cool, .5)).rgb * cool * cool * smoothstep(0., .08, age) * (.35 + 3.2 * big) * light * (.5 + .5 * sin(clock * (5. + 9. * hash(k, 8)) + w));
}`;
const SPARK = 'in vec3 tint; out vec4 color; void main() { vec2 p = gl_PointCoord * 2. - 1.; float r = dot(p, p); color = vec4(tint * exp(-r * 4.) * smoothstep(1., .6, r), 0.); }';

export function createPhoenix(k, { gas, body }, { few = false } = {}) {
  const { gl, program, shape, texture, nothing } = k;
  const rows = feathers(few), count = rows.length / 8, strip = new Float32Array((STEPS + 1) * 4);
  for (let i = 0; i <= STEPS; i++) strip.set([i / STEPS, -1, i / STEPS, 1], i * 4);
  const { vao, buffers } = shape([[2, strip]]);
  gl.bindVertexArray(vao);
  const each = gl.createBuffer(); gl.bindBuffer(gl.ARRAY_BUFFER, each); gl.bufferData(gl.ARRAY_BUFFER, rows, gl.STATIC_DRAW); buffers.push(each);
  for (const i of [1, 2]) { gl.enableVertexAttribArray(i); gl.vertexAttribPointer(i, 4, gl.FLOAT, false, 32, (i - 1) * 16); gl.vertexAttribDivisor(i, 1); }
  gl.bindVertexArray(null);
  const table = new Float32Array(count * 8);
  for (let i = 0; i < count; i++) { table.set(rows.subarray(i * 8, i * 8 + 4), i * 4); table.set(rows.subarray(i * 8 + 4, i * 8 + 8), (count + i) * 4); }
  const roll = texture({ width: count, height: 2, data: table, format: 'rgba32f', filter: gl.NEAREST });
  const ribbon = program(RIBBON, FEATHER), ember = program(EMBER, SPARK);
  return {
    /** Adds the bird to the picture that is being drawn. */
    draw(view) {
      gl.enable(gl.BLEND); gl.blendFunc(gl.ONE, gl.ONE);
      const all = { gas, body, roll, beat: 1, glide: 0, lean: [0, 0], light: 1, heat: 2500, ...view };
      ribbon(all); gl.bindVertexArray(vao); gl.drawArraysInstanced(gl.TRIANGLE_STRIP, 0, (STEPS + 1) * 2, count);
      ember(all); gl.bindVertexArray(nothing); gl.drawArrays(gl.POINTS, 0, few ? 2500 : 9000);
    },
  };
}
