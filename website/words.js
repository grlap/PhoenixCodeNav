/*
 * The words that stand behind the black hole. The page keeps its real text; what is drawn here is
 * the same headlines, letter by letter where the browser has set them, on a sheet of light that the
 * hole then bends. Red holds the headlines, green the wall of search hits, blue the one answer.
 */
import { HITS } from './roslyn.js';

const PASTE = `uniform vec4 box; out vec2 uv; void main() { uv = vec2(gl_VertexID & 1, gl_VertexID >> 1); gl_Position = vec4(mix(box.xy, box.zw, uv) * 2. - 1., 0., 1.); uv.y = 1. - uv.y; }`;
const INK = 'in vec2 uv; out vec4 color; uniform sampler2D from; uniform vec3 as; void main() { color = vec4(texture(from, uv).r * as, 1.); }';

export const ANSWER = 'SolutionCompilationState.RegularCompilationTracker.cs:216  public async Task<Compilation> GetCompilationAsync(…)';

export function createWords(k) {
  const { gl, program, texture, target, nothing } = k;
  const paste = program(PASTE, INK);
  let sheets = [], wall = null, one = null, page = null;

  function upload(canvas) {
    const t = texture({ width: canvas.width, height: canvas.height, format: 'rgba8' });
    gl.bindTexture(gl.TEXTURE_2D, t.texture); gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA8, gl.RGBA, gl.UNSIGNED_BYTE, canvas);
    return t;
  }
  function sheet(w, h) {
    const c = document.createElement('canvas'); c.width = Math.max(1, Math.ceil(w)); c.height = Math.max(1, Math.ceil(h));
    const x = c.getContext('2d'); x.fillStyle = '#000'; x.fillRect(0, 0, c.width, c.height); x.fillStyle = '#fff';
    return [c, x];
  }

  /** Copies a headline as the browser has laid it out: kerning, line breaks and all. */
  function headline(e, top, dpr) {
    const all = e.getBoundingClientRect(), edge = 30, css = getComputedStyle(e), [c, x] = sheet((all.width + edge * 2) * dpr, (all.height + edge * 2) * dpr);
    x.scale(dpr, dpr); x.font = `${css.fontWeight} ${css.fontSize} ${css.fontFamily}`;
    const rise = x.measureText('H').fontBoundingBoxAscent, range = document.createRange(), walk = document.createTreeWalker(e, NodeFilter.SHOW_TEXT);
    for (let node; (node = walk.nextNode());) {
      const own = getComputedStyle(node.parentElement); x.font = `${own.fontWeight} ${own.fontSize} ${own.fontFamily}`;
      for (let i = 0; i < node.length; i++) {
        if (/\s/.test(node.data[i])) continue;
        range.setStart(node, i); range.setEnd(node, i + 1);
        const r = range.getBoundingClientRect();
        x.fillText(node.data[i], r.left - all.left + edge, r.top - all.top + edge + (node.parentElement === e ? rise : x.measureText('H').fontBoundingBoxAscent));
      }
    }
    return { ink: upload(c), x: all.left - edge, y: all.top - top - edge, w: c.width / dpr, h: c.height / dpr };
  }

  return {
    /** Draws all sheets again after the layout has changed. `plates`: [{ top, headline }], in page pixels. */
    set({ width, height, dpr, plates, wallOn, code }) {
      sheets.forEach((s) => s?.ink.drop()); wall?.drop(); one?.drop(); wall = one = null;
      sheets = plates.map(({ top, title }) => title && headline(title, top, dpr));
      if (!wallOn) return;
      const [c, x] = sheet(width * dpr, height * dpr), [d, y] = sheet(width * dpr, height * dpr), size = Math.max(12, Math.min(17, height / 58)), lead = size * 1.62, rows = Math.floor(height / lead);
      for (const pen of [x, y]) { pen.scale(dpr, dpr); pen.font = `400 ${size}px ${code}`; }
      // The hits run on from row to row until the window is full; the answer gets a row's end to itself.
      const mine = Math.round(rows * 0.885), long = x.measureText(ANSWER).width; let n = 0;
      for (let r = 0; r < rows; r++) {
        let at = -((r * 137) % 260) - 20;
        while (at < width) {
          const line = HITS[n++ % HITS.length];
          if (r === mine && at < width * 0.05 + long + 40) { at = width * 0.05 + long + 40; continue; }
          x.globalAlpha = 0.45 + 0.55 * ((n * 29) % 17) / 17; x.fillText(line, at, (r + 0.8) * lead);
          at += x.measureText(line).width + size * 3;
        }
      }
      y.fillText(ANSWER, width * 0.05, (mine + 0.8) * lead);
      wall = upload(c); one = upload(d); wall.box = one.box = [0, 0, width, height];
    },
    /** Lays the sheets that are in view on the page behind the hole. */
    page(w, h, dpr, tops, scroll, wallAt) {
      if (!page || page.width !== w || page.height !== h) { page?.drop(); page = target(w, h, { format: 'rgba8' }); }
      page.bind(); gl.disable(gl.BLEND); gl.clearColor(0, 0, 0, 1); gl.clear(gl.COLOR_BUFFER_BIT); gl.enable(gl.BLEND); gl.blendFunc(gl.ONE, gl.ONE);
      gl.bindVertexArray(nothing);
      const lay = (ink, x, y, wide, high, as) => {
        // Whole pixels, or the letters go soft.
        const l = Math.round(x * dpr), t = Math.round(y * dpr), W = Math.round(wide * dpr), H = Math.round(high * dpr);
        if (t > h || t + H < 0) return;
        paste({ from: ink, box: [l / w, 1 - (t + H) / h, (l + W) / w, 1 - t / h], as }); gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
      };
      sheets.forEach((s, i) => s && lay(s.ink, s.x, s.y + tops[i] - scroll, s.w, s.h, [1, 0, 0]));
      if (wall) { const y = tops[wallAt] - scroll; lay(wall, 0, y, wall.box[2], wall.box[3], [0, 1, 0]); lay(one, 0, y, one.box[2], one.box[3], [0, 0, 1]); }
      return page;
    },
  };
}
