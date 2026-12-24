/*
 * The black hole and the sky behind it.
 *
 * Exact here: the paths of light, and with them the shadow, the ring and the bent stars. Drawn by hand:
 * the texture of the gas, its thickness and its temperature. Its side that comes towards you is
 * brighter, as it has to be, but less than it would be (`beam`), and the words are bent by the exact
 * amount only near the hole, so that a headline can be read (`wordBend`).
 */
import { FILL } from './gl.js';
import { LIGHT, lens, paths } from './spacetime.js';

export const NOISE = `
uint mixed(uint x) { x ^= x >> 16; x *= 0x7feb352du; x ^= x >> 15; x *= 0x846ca68bu; x ^= x >> 16; return x; }
float hash(ivec2 p, int s) { return float(mixed(uint(p.x) * 1597334677u ^ uint(p.y) * 3812015801u ^ uint(s) * 2798796415u)) / 4294967295.; }
`;

/** The colour of a glowing body from 1000 K to 16000 K, in linear light, without its brightness. */
function glow() {
  const n = 256, out = new Float32Array(n * 4), g = (x, m, a, b) => Math.exp(-0.5 * ((x - m) / (x < m ? a : b)) ** 2);
  for (let i = 0; i < n; i++) {
    const T = 1000 * 16 ** (i / (n - 1));
    let X = 0, Y = 0, Z = 0;
    for (let l = 380; l <= 780; l += 5) {
      const w = 1 / (l ** 5 * (Math.exp(1.4388e7 / (l * T)) - 1));
      X += w * (1.056 * g(l, 599.8, 37.9, 31) + 0.362 * g(l, 442, 16, 26.7) - 0.065 * g(l, 501.1, 20.4, 26.2));
      Y += w * (0.821 * g(l, 568.8, 46.9, 40.5) + 0.286 * g(l, 530.9, 16.3, 31.1));
      Z += w * (1.217 * g(l, 437, 11.8, 36) + 0.681 * g(l, 459, 26, 13.8));
    }
    X /= Y; Z /= Y;
    const c = [3.2406 * X - 1.5372 - 0.4986 * Z, -0.9689 * X + 1.8758 + 0.0415 * Z, 0.0557 * X - 0.204 + 1.057 * Z].map((v) => Math.max(0, v)), top = Math.max(...c);
    out.set([c[0] / top, c[1] / top, c[2] / top, 1], i * 4);
  }
  return out;
}

const GAS = `${NOISE}
in vec2 uv; out vec4 color;
float lattice(vec2 p, ivec2 n, int s) {
  vec2 i = floor(p), f = p - i; f = f * f * f * (f * (f * 6. - 15.) + 10.);
  ivec2 a = ivec2(i), b = a + 1;
  a = ((a % n) + n) % n; b = ((b % n) + n) % n;
  return mix(mix(hash(a, s), hash(ivec2(b.x, a.y), s), f.x), mix(hash(ivec2(a.x, b.y), s), hash(b, s), f.x), f.y);
}
float strands(vec2 p, ivec2 n, int s) {
  float v = 0., w = .5;
  for (int i = 0; i < 6; i++) { v += w * lattice(p * vec2(n), n, s + i); n *= 2; w *= .56; }
  return v;
}
void main() {
  // Along x once around the hole, along y outwards: gas is drawn out into strands along its orbit.
  float warp = strands(uv, ivec2(4, 6), 90) - .5;
  vec2 p = uv + vec2(warp * .06, warp * .035);
  color = vec4(strands(p, ivec2(3, 22), 1), strands(p, ivec2(5, 60), 20), strands(p, ivec2(7, 9), 40), strands(p, ivec2(24, 40), 60));
}`;

const FIELD_POINT = `${NOISE}
uniform float count; out vec4 tint; flat out vec4 form;
void main() {
  int i = gl_VertexID; ivec2 k = ivec2(i, 7);
  float a = hash(k, 1), size = mix(3., 22., pow(hash(k, 2), 9.)) * (hash(k, 11) > .985 ? 2.2 : 1.);
  // Most galaxies of the cluster gather in one part of the sky, as they do around the real Phoenix A.
  vec2 p = hash(k, 3) < .34 ? vec2(.25, .5) + (vec2(hash(k, 4), hash(k, 5)) - .5) * .34 * sqrt(a) : vec2(hash(k, 4), hash(k, 5));
  float turn = hash(k, 6) * 6.2832;
  form = vec4(cos(turn), sin(turn), mix(1., 4.2, pow(hash(k, 8), 1.6)), 0.);
  tint = vec4(mix(vec3(1., .66, .38), vec3(.5, .7, 1.), step(.72, hash(k, 9))) * mix(.05, .4, pow(hash(k, 10), 3.)), 1.);
  gl_Position = vec4(p * 2. - 1., 0., 1.); gl_PointSize = size * 2.6;
}`;
const FIELD = `
in vec4 tint; flat in vec4 form; out vec4 color;
void main() {
  vec2 p = (gl_PointCoord - .5) * 2.; p = mat2(form.x, -form.y, form.y, form.x) * p; p.y *= form.z;
  float r = length(p);
  color = vec4(tint.rgb * (exp(-r * 7.) * 1.6 + exp(-r * 26.) * 3.) * smoothstep(1., .6, r), 0.);
}`;

export const VIEW = `
uniform vec2 screen, centre; uniform float focal, spin, away, clock;
uniform vec3 outward, right, up;
/** Where on the screen something is seen that shows at angle a from the hole, in the direction side. */
vec4 place(float a, vec2 side, float keep) {
  float f = cos(a);
  if (f < .02) return vec4(3., 3., 0., 1.);
  vec2 p = centre + side * tan(a) * focal;
  return vec4(p / screen * 2. - 1., 0., 1.);
}
`;

const STARS = `${NOISE}${LIGHT}${VIEW}
uniform float amount; uniform mat3 sky;
out vec3 tint;
void main() {
  int i = gl_VertexID / 2; ivec2 k = ivec2(i, 3); bool second = (gl_VertexID & 1) == 1;
  float z = hash(k, 1) * 2. - 1., az = hash(k, 2) * 6.28318531;
  vec3 d = sky * vec3(sqrt(1. - z * z) * vec2(cos(az), sin(az)), z);
  float along = dot(d, outward), psi = acos(clamp(along, -1., 1.));
  vec2 side = normalize(vec2(dot(d, right), dot(d, up)) + 1e-9);
  // Straight behind the hole every star has a second image on the other side of the shadow.
  float want = second ? 2. * PI - psi : psi, a = seek(want, 0.);
  float b = seek(want - .004, 0.), swell = abs(sin(a) * (b - a) / .004 / max(.02, sin(psi)));
  float loud = pow(hash(k, 4), 14.) * 9. + pow(hash(k, 5), 3.) * .55 + .05;
  float seenAs = loud * min(swell, 14.) * amount;
  tint = mix(vec3(1., .62, .36), vec3(.66, .8, 1.), smoothstep(.15, .85, hash(k, 6))) * seenAs;
  gl_Position = place(a, second ? -side : side, 1.);
  float scale = screen.y / 1000.;
  gl_PointSize = clamp(1.7 * scale + sqrt(seenAs) * 2.3 * scale, 1.6, 15. * scale);
  tint *= min(1., 5. / (gl_PointSize * gl_PointSize) * scale * scale * 3.);
  if (seenAs < .012) gl_Position = vec4(3., 3., 0., 1.);
}`;
const STAR = `
in vec3 tint; out vec4 color;
void main() { vec2 p = gl_PointCoord * 2. - 1.; float r = dot(p, p); color = vec4(tint * (exp(-r * 9.) * 2.2 + exp(-r * 3.) * .16) * smoothstep(1., .7, r), 0.); }`;

const HOLE = `${LIGHT}${VIEW}
in vec2 uv; out vec4 color;
uniform sampler2D gas, body, field, words;
uniform vec4 disc;      // inner and outer radius, brightness, how much gas
uniform float heat, beam, thick, fieldLight;
uniform vec2 wordBend;  // how far from the hole its pull is felt by the headlines, and by the wall
uniform vec4 calm;      // where the text of the page stands: the picture stays darker behind it
uniform float hush;     // and by how much
uniform vec3 wordLight; // headlines, the wall of search hits, and the one line that is the answer
uniform mat3 sky;

vec3 glowing(float t) { return texture(body, vec2(log(clamp(t, 1000., 16000.) / 1000.) / log(16.), .5)).rgb; }

/** Two copies of the gas wind up with the orbit and take turns, so that it never winds up for good. */
vec4 swirl(float az, float r, float level) {
  float turn = sqrt(.5 / (r * r * r)) * spin, y = log2(r / 2.4) * .42 + level * .013;
  const float T = 26.;
  float t = clock / T, a = fract(t), b = fract(t + .5), wa = 1. - abs(a * 2. - 1.), wb = 1. - wa;
  float x = az / 6.28318531;
  vec2 pa = vec2(x - turn * (a - .5) * T, y), pb = vec2(x - turn * (b - .5) * T + .37, y + .31);
  // The seam at ±π must not blur the texture, nor may a neighbour that has already left the loop: its
  // difference can be anything, so it is held within bounds.
  vec2 gx = vec2(dFdx(x), dFdx(y)), gy = vec2(dFdy(x), dFdy(y));
  gx.x -= floor(gx.x + .5); gy.x -= floor(gy.x + .5);
  gx = clamp(gx, -.12, .12); gy = clamp(gy, -.12, .12);
  vec4 v = (textureGrad(gas, pa, gx, gy) - .5) * wa + (textureGrad(gas, pb, gx, gy) - .5) * wb;
  return .5 + v / sqrt(wa * wa + wb * wb);
}

vec4 trace(vec2 q) {
  vec2 copy = (centre + q - calm.xy) / calm.zw; copy *= copy; copy *= copy;
  float inside = pow(copy.x + copy.y, .25), still = 1. - smoothstep(.72, 1.5, inside);
  float off = max(length(q), 1e-4), a = atan(off, focal);
  vec2 side = q / off;
  vec3 e = outward, t = right * side.x + up * side.y;
  Path path = look(a);
  vec3 lit = vec3(0.); float clear = 1.;
  // Where the path ends if it gets away, and how much of the sky one pixel takes in.
  vec3 d = cos(path.left) * e + sin(path.left) * t;
  float wide = max(length(dFdx(d)), length(dFdy(d)));

  // The gas: each time the path crosses the plane of the disc, from the front to the back.
  float A = e.y, B = t.y, M = length(vec2(A, B)), first = mod(atan(-A, B), PI), twist = impact(path) * cross(e, t).y;
  float slow = sqrt(1. - 1. / away);
  if (disc.w > .001) for (int k = 0; k < 2; k++) {
    float base = first + float(k) * PI;
    if (base > path.left + .3) break;
    for (int layer = 0; layer < 3; layer++) {
      float level = float(1 - layer), lift = thick * level / M;
      if (abs(lift) > .98) continue;
      float swept = base - asin(lift);
      if (swept < 0. || swept > path.left) continue;
      float u = depth(path, swept), r = 1. / max(u, 1e-4);
      if (r < disc.x || r > disc.y) continue;
      vec3 p = cos(swept) * e + sin(swept) * t;
      vec4 g = swirl(atan(p.z, p.x), r, level);
      float inner = smoothstep(disc.x, disc.x * 1.16, r), rim = 1. - smoothstep(mix(disc.x, disc.y, .38), disc.y, r + (g.z - .5) * 5.);
      float strand = smoothstep(.26, .8, g.x) * (.35 + 1.3 * smoothstep(.3, .74, g.y)) + (g.w - .5) * .45, dense = max(0., strand * inner * rim);
      float cover = 1. - exp(-dense * disc.w * (layer == 1 ? 2.8 : 1.));
      float omega = sqrt(.5 * u * u * u), shift = sqrt(max(.02, 1. - 1.5 * u)) / max(.2, 1. + omega * twist * beam) / slow;
      float warm = heat * pow(disc.x / r, .75) * pow(max(.02, 1. - sqrt(disc.x / r * .96)), .25) * 2.05;
      float power = pow(warm / heat, 3.4) * pow(shift, 3.6);
      // Dense strands are hotter than the thin gas between them.
      vec3 c = glowing(warm * shift * (.74 + .42 * dense)) * power * (.12 + 2.1 * dense * dense) * disc.z;
      lit += clear * cover * c; clear *= 1. - cover;
    }
    if (clear < .01) break;
  }
  // The third and all later images of the disc crowd into one line, thinner than a pixel.
  if (disc.w > .001) {
    float line = (off - focal * tan(min(edge, 1.53)) * 1.0015) / (screen.y / 900. * .8), shift = 1. / max(.2, 1. + .17 * twist * beam);
    lit += clear * exp(-line * line) * glowing(heat * 1.3 * shift) * pow(shift, 3.) * disc.z * .55;
  }

  float quiet = hush * (1. - smoothstep(.8, 1.2, inside));
  lit *= 1. - .6 * quiet; clear *= 1. - .62 * quiet;

  // The sky.
  if (path.fate > .5) {
    vec3 o = transpose(sky) * d; o /= abs(o.x) + abs(o.y) + abs(o.z);
    vec2 m = o.z >= 0. ? o.xy : (1. - abs(o.yx)) * vec2(o.x >= 0. ? 1. : -1., o.y >= 0. ? 1. : -1.);
    lit += clear * textureLod(field, m * .5 + .5, clamp(log2(max(wide * 900., 1.)), 0., 7.)).rgb * fieldLight;
    // Words stand behind the hole as well. Far from it they are exactly where the page puts them.
    if (dot(wordLight, vec3(1.)) > .001) {
      float bent = path.left > PI ? -1. : 1., psi = path.left > PI ? 2. * PI - path.left : path.left, straight = PI - psi;
      if (path.left < 2. * PI && straight < 1.45) {
        float src = tan(straight) * focal * bent;
        vec2 k = smoothstep(wordBend, wordBend * .32, vec2(off));
        vec2 at = (centre + side * mix(off, src, k.x)) / screen, on = (centre + side * mix(off, src, k.y)) / screen;
        // Small letters turned inside out on the far side of the hole would look like dirt, so headlines have one image.
        if (bent > 0. && at.x > 0. && at.y > 0. && at.x < 1. && at.y < 1.) {
          float ink = textureLod(words, at, 0.).r * smoothstep(.035, .1, 1. - uv.y);
          clear = mix(clear, 1., ink * quiet); lit += clear * ink * wordLight.r * vec3(1., .95, .87); clear *= 1. - .96 * ink;
        }
        if (on.x > 0. && on.y > 0. && on.x < 1. && on.y < 1.) {
          vec2 bars = smoothstep(vec2(.0, .0), vec2(.16, .13), vec2(1. - uv.y, uv.y));
          float dark = (1. - .94 * still) * (.12 + .88 * bars.x * bars.y);
          vec2 ink = textureLod(words, on, 0.).gb * wordLight.gb;
          lit += clear * (ink.x * dark * vec3(1., .56, .27) + ink.y * vec3(1., .86, .6));
        }
      }
    }
  } else clear = 0.;
  return vec4(lit, clear);
}
void main() {
  vec2 q = uv * screen - centre;
  float shadow = focal * tan(min(edge, 1.53)), ring = length(q) / shadow;
  // Around the shadow whole worlds are squeezed into a pixel, so there each pixel is asked six times.
  // A hole that is small in the window is squeezed all over.
  if (ring > .985 && ring < (shadow < screen.y * .08 ? 4. : 1.1)) { color = vec4(0.); for (int i = 0; i < 6; i++) color += trace(q + vec2[6](vec2(-.08, -.42), vec2(.42, -.25), vec2(.25, .08), vec2(-.25, .42), vec2(-.42, -.08), vec2(.08, .25))[i]) / 6.; }
  else color = trace(q);
}`;

const SOFTER = `
in vec2 uv; out vec4 color; uniform sampler2D from; uniform vec2 texel; uniform float first;
vec3 tap(vec2 o) { return min(texture(from, uv + o * texel).rgb, vec3(60.)); }
void main() {
  vec3 c = tap(vec2(0.)) * .125 + (tap(vec2(-2., -2.)) + tap(vec2(2., -2.)) + tap(vec2(-2., 2.)) + tap(vec2(2., 2.))) * .03125
    + (tap(vec2(0., -2.)) + tap(vec2(-2., 0.)) + tap(vec2(2., 0.)) + tap(vec2(0., 2.))) * .0625 + (tap(vec2(-1., -1.)) + tap(vec2(1., -1.)) + tap(vec2(-1., 1.)) + tap(vec2(1., 1.))) * .125;
  color = vec4(c, 1.);
}`;
const WIDER = `
in vec2 uv; out vec4 color; uniform sampler2D from; uniform vec2 texel; uniform float part;
void main() {
  vec3 c = texture(from, uv).rgb * 4.;
  for (int i = 0; i < 8; i++) { vec2 o = vec2[8](vec2(-1., -1.), vec2(0., -1.), vec2(1., -1.), vec2(-1., 0.), vec2(1., 0.), vec2(-1., 1.), vec2(0., 1.), vec2(1., 1.))[i]; c += texture(from, uv + o * texel).rgb * (abs(o.x) + abs(o.y) > 1.5 ? 1. : 2.); }
  color = vec4(c / 16. * part, 1.);
}`;
const GRADE = `${NOISE}
in vec2 uv; out vec4 color; uniform sampler2D scene, halo; uniform float halation, exposure, fade; uniform vec3 bars; uniform int tick;
vec3 film(vec3 x) { // the shape of a print film: a toe, a straight middle and a long shoulder
  const mat3 inside = mat3(.59719, .076, .0284, .35458, .90834, .13383, .04823, .01566, .83777), outside = mat3(1.60475, -.10208, -.00327, -.53108, 1.10813, -.07276, -.07367, -.00605, 1.07602);
  x = inside * x; x = (x * (x + .0245786) - .000090537) / (x * (.983729 * x + .432951) + .238081);
  return clamp(outside * x, 0., 1.);
}
void main() {
  vec3 c = (texture(scene, uv).rgb + texture(halo, uv).rgb * halation) * exposure;
  // The bars of the page stay readable whatever passes behind them.
  c *= mix(1., smoothstep(.04, 1.1, (1. - uv.y) / bars.x), bars.z) * mix(1., smoothstep(.12, 1.1, uv.y / bars.y), bars.z);
  c = film(c) * fade;
  c = mix(c * 12.92, 1.055 * pow(max(c, vec3(1e-6)), vec3(1. / 2.4)) - .055, step(.0031308, c));
  // Fine grain: it also keeps the long dark gradients from breaking into bands.
  ivec2 p = ivec2(gl_FragCoord.xy);
  float n = hash(p, tick) + hash(p, tick + 7) - 1.;
  color = vec4(c + n * (.0065 + .011 * (1. - c)), 1.);
}`;

export function createHole(k) {
  const { gl, program, texture, target, fill, nothing } = k;
  const table = paths(), view = lens(table);
  const tables = {
    paths: texture({ width: table.width, height: table.rows, data: table.bend, format: 'r32f', filter: gl.NEAREST }),
    ends: texture({ width: table.width, height: 1, data: table.end, format: 'r32f', filter: gl.NEAREST }),
    seen: texture({ width: view.columns * 2, height: 1, format: 'rgba32f', filter: gl.NEAREST }),
  };
  const body = texture({ width: 256, height: 1, data: glow(), format: 'rgba32f', filter: gl.NEAREST });
  const drawStars = program(STARS, STAR), drawHole = program(FILL, HOLE), soften = program(FILL, SOFTER), widen = program(FILL, WIDER), grade = program(FILL, GRADE);

  // The gas and the far galaxies are drawn once, here, and only read afterwards.
  const gas = target(1024, 1024, { format: 'rgba8', wrap: gl.REPEAT, wrapY: gl.REPEAT });
  gas.bind(); gl.disable(gl.BLEND); program(FILL, GAS)({}); fill();
  gl.bindTexture(gl.TEXTURE_2D, gas.texture); gl.generateMipmap(gl.TEXTURE_2D); gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR_MIPMAP_LINEAR);
  const sharp = gl.getExtension('EXT_texture_filter_anisotropic');
  if (sharp) gl.texParameterf(gl.TEXTURE_2D, sharp.TEXTURE_MAX_ANISOTROPY_EXT, 8);
  const field = target(2048, 2048, { format: 'rgba16f' });
  field.bind(); gl.clearColor(0, 0, 0, 1); gl.clear(gl.COLOR_BUFFER_BIT); gl.enable(gl.BLEND); gl.blendFunc(gl.ONE, gl.ONE);
  program(FIELD_POINT, FIELD)({ count: 1 }); gl.bindVertexArray(nothing); gl.drawArrays(gl.POINTS, 0, 1500);
  gl.bindTexture(gl.TEXTURE_2D, field.texture); gl.generateMipmap(gl.TEXTURE_2D); gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR_MIPMAP_LINEAR);

  let scene = null, halos = [];
  function resize(w, h) {
    if (scene && scene.width === w && scene.height === h) return;
    scene?.drop(); halos.forEach((x) => x.drop()); halos = [];
    scene = target(w, h);
    for (let i = 0, a = w, b = h; i < 7 && Math.min(a, b) > 8; i++) { a = Math.max(2, a >> 1); b = Math.max(2, b >> 1); halos.push(target(a, b)); }
  }

  /** Everything a shader needs to know about where the camera is. Sizes are in pixels of the picture. */
  function camera(c, w, h) {
    if (view.at(c.r)) tables.seen.write(view.data);
    const ci = Math.cos(c.tilt), outward = [ci * Math.sin(c.turn), Math.sin(c.tilt), ci * Math.cos(c.turn)];
    const side = [Math.cos(c.turn), 0, -Math.sin(c.turn)], top = [outward[1] * side[2] - outward[2] * side[1], outward[2] * side[0] - outward[0] * side[2], outward[0] * side[1] - outward[1] * side[0]];
    const cr = Math.cos(c.roll), sr = Math.sin(c.roll), right = side.map((v, i) => v * cr + top[i] * sr), up = side.map((v, i) => top[i] * cr - v * sr);
    // Close to the hole the shadow covers more than a flat window can show, and the picture is simply dark.
    const focal = c.size * h / Math.tan(Math.min(view.edge, 1.53));
    const s = Math.sin(c.sky || 0), o = Math.cos(c.sky || 0);
    return { ...tables, edge: view.edge, away: c.r, screen: [w, h], centre: [c.x * w, (1 - c.y) * h], focal, outward, right, up, sky: [o, 0, -s, 0, 1, 0, s, 0, o] };
  }

  /** The place on the screen, in pixels of the picture, where something at a point in space is seen. */
  function locate(cam, p) {
    const r = Math.hypot(...p), d = p.map((v) => v / r), dot = (a) => a[0] * d[0] + a[1] * d[1] + a[2] * d[2];
    const x = dot(cam.right), y = dot(cam.up), n = Math.hypot(x, y) || 1e-9, a = view.find(Math.acos(Math.max(-1, Math.min(1, dot(cam.outward)))), 1 / r);
    if (Math.cos(a) < 0.05) return null;
    const far = Math.tan(a) * cam.focal / n;
    return [cam.centre[0] + x * far, cam.screen[1] - cam.centre[1] - y * far];
  }

  return {
    locate, k, camera, resize, view, tables, body, gas,
    get scene() { return scene; },
    /** The sky and the hole. What stands in front is added by others before `finish`. */
    draw(cam, look) {
      scene.bind(); gl.disable(gl.BLEND); gl.clearColor(0, 0, 0, 1); gl.clear(gl.COLOR_BUFFER_BIT);
      gl.enable(gl.BLEND); gl.blendFunc(gl.ONE, gl.ONE);
      if (look.stars > 0.01) { drawStars({ ...cam, amount: look.stars }); gl.bindVertexArray(nothing); gl.drawArrays(gl.POINTS, 0, look.few ? 9000 : 24000); }
      gl.blendFunc(gl.ONE, gl.SRC_ALPHA);
      drawHole({ ...cam, gas, body, field, spin: look.spin ?? 0.16, clock: look.clock, disc: [look.inner ?? 3, look.outer ?? 12, look.light ?? 1, look.gas ?? 1], heat: look.heat ?? 5200, beam: look.beam ?? 0.8, thick: look.thick ?? 0.022, fieldLight: look.field ?? 0.5, wordLight: look.words ? look.wordLight : [0, 0, 0], words: look.words || body, wordBend: (look.wordBend || [0.5, 0.5]).map((v) => v * cam.screen[1]), calm: look.calm || [-9, -9, 1, 1], hush: look.hush ?? 0 });
      fill();
      gl.blendFunc(gl.ONE, gl.ONE);
    },
    finish(look, tick) {
      gl.disable(gl.BLEND);
      let from = scene;
      for (const h of halos) { h.bind(); soften({ from, texel: [1 / from.width, 1 / from.height] }); fill(); from = h; }
      gl.enable(gl.BLEND); gl.blendFunc(gl.ONE, gl.ONE);
      for (let i = halos.length - 1; i > 0; i--) { halos[i - 1].bind(); widen({ from: halos[i], texel: [1 / halos[i].width, 1 / halos[i].height], part: 0.86 }); fill(); }
      gl.disable(gl.BLEND);
      gl.bindFramebuffer(gl.FRAMEBUFFER, null); gl.viewport(0, 0, scene.width, scene.height);
      grade({ scene, halo: halos[0], halation: look.halo ?? 0.055, exposure: look.exposure ?? 1, fade: look.fade ?? 1, bars: look.bars || [1, 1, 0], tick }); fill();
    },
  };
}
