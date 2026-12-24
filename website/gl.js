/* Small WebGL 2 helpers. No library is loaded by this page. */
export const VERSION = '#version 300 es\nprecision highp float;\nprecision highp int;\n';

export function kit(canvas) {
  const gl = canvas.getContext('webgl2', { alpha: false, antialias: false, depth: false, stencil: false, powerPreference: 'high-performance' });
  if (!gl) throw new Error('WebGL 2 is not available');
  // The picture is composed in linear light, brighter than a screen can show, and graded at the end.
  if (!gl.getExtension('EXT_color_buffer_float') && !gl.getExtension('EXT_color_buffer_half_float')) throw new Error('No floating-point targets');

  function program(vertex, fragment) {
    const p = gl.createProgram(), shaders = [[gl.VERTEX_SHADER, vertex], [gl.FRAGMENT_SHADER, fragment]].map(([type, source]) => {
      const s = gl.createShader(type);
      gl.shaderSource(s, VERSION + source); gl.compileShader(s); gl.attachShader(p, s);
      return s;
    });
    gl.linkProgram(p);
    if (!gl.getProgramParameter(p, gl.LINK_STATUS)) throw new Error([...shaders.map((s) => gl.getShaderInfoLog(s)), gl.getProgramInfoLog(p)].filter(Boolean).join('\n'));
    const at = {}, sampler = {};
    let units = 0;
    for (let i = 0, n = gl.getProgramParameter(p, gl.ACTIVE_UNIFORMS); i < n; i++) {
      const { name, type } = gl.getActiveUniform(p, i), key = name.replace('[0]', '');
      at[key] = [gl.getUniformLocation(p, name), type, name.endsWith('[0]')];
      if (type === gl.SAMPLER_2D) sampler[key] = units++;
    }
    /** Uniforms by name; textures find their own units. */
    return (values) => {
      gl.useProgram(p);
      for (const key in values) {
        const slot = at[key], v = values[key];
        if (!slot || v === undefined) continue;
        const [where, type, many] = slot;
        if (type === gl.SAMPLER_2D) { gl.activeTexture(gl.TEXTURE0 + sampler[key]); gl.bindTexture(gl.TEXTURE_2D, v.texture || v); gl.uniform1i(where, sampler[key]); }
        else if (type === gl.FLOAT) { if (many) gl.uniform1fv(where, v); else gl.uniform1f(where, v); }
        else if (type === gl.FLOAT_VEC2) gl.uniform2fv(where, v);
        else if (type === gl.FLOAT_VEC3) gl.uniform3fv(where, v);
        else if (type === gl.FLOAT_VEC4) gl.uniform4fv(where, v);
        else if (type === gl.FLOAT_MAT3) gl.uniformMatrix3fv(where, false, v);
        else gl.uniform1i(where, v);
      }
    };
  }

  function texture({ width, height, data = null, format = 'rgba16f', filter = gl.LINEAR, wrap = gl.CLAMP_TO_EDGE, wrapY = wrap, mip = false }) {
    const F = { rgba16f: [gl.RGBA16F, gl.RGBA, gl.HALF_FLOAT], rgba32f: [gl.RGBA32F, gl.RGBA, gl.FLOAT], r32f: [gl.R32F, gl.RED, gl.FLOAT], rgba8: [gl.RGBA8, gl.RGBA, gl.UNSIGNED_BYTE], r8: [gl.R8, gl.RED, gl.UNSIGNED_BYTE] }[format];
    const t = gl.createTexture();
    gl.bindTexture(gl.TEXTURE_2D, t);
    gl.pixelStorei(gl.UNPACK_ALIGNMENT, 1);
    gl.texImage2D(gl.TEXTURE_2D, 0, F[0], width, height, 0, F[1], F[2], data);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, mip ? gl.LINEAR_MIPMAP_LINEAR : filter);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, filter);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, wrap);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, wrapY);
    if (mip) gl.generateMipmap(gl.TEXTURE_2D);
    return { texture: t, width, height, write(d) { gl.bindTexture(gl.TEXTURE_2D, t); gl.pixelStorei(gl.UNPACK_ALIGNMENT, 1); gl.texSubImage2D(gl.TEXTURE_2D, 0, 0, 0, width, height, F[1], F[2], d); }, drop() { gl.deleteTexture(t); } };
  }

  function target(width, height, options = {}) {
    const t = texture({ width, height, ...options }), frame = gl.createFramebuffer();
    gl.bindFramebuffer(gl.FRAMEBUFFER, frame);
    gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.TEXTURE_2D, t.texture, 0);
    return { ...t, frame, bind() { gl.bindFramebuffer(gl.FRAMEBUFFER, frame); gl.viewport(0, 0, width, height); }, drop() { gl.deleteFramebuffer(frame); t.drop(); } };
  }

  const nothing = gl.createVertexArray();
  /** One triangle that covers the whole target. */
  function fill() { gl.bindVertexArray(nothing); gl.drawArrays(gl.TRIANGLES, 0, 3); }
  /** A static vertex array: [size, Float32Array, divisor]. */
  function shape(attributes) {
    const vao = gl.createVertexArray();
    gl.bindVertexArray(vao);
    const buffers = attributes.map(([size, data, divisor = 0], i) => {
      const buffer = gl.createBuffer();
      gl.bindBuffer(gl.ARRAY_BUFFER, buffer); gl.bufferData(gl.ARRAY_BUFFER, data, gl.STATIC_DRAW);
      gl.enableVertexAttribArray(i); gl.vertexAttribPointer(i, size, gl.FLOAT, false, 0, 0);
      if (divisor) gl.vertexAttribDivisor(i, divisor);
      return buffer;
    });
    gl.bindVertexArray(null);
    return { vao, buffers };
  }
  return { gl, program, texture, target, fill, shape, nothing };
}

export const FILL = 'out vec2 uv; void main() { uv = vec2((gl_VertexID << 1) & 2, gl_VertexID & 2); gl_Position = vec4(uv * 2. - 1., 0., 1.); }';
