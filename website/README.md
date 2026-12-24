# PhoenixCodeNav website

Static, package-free product website for PhoenixCodeNav: seven full-window plates on one flight towards a black hole, named after Phoenix A as the product is. The words are ordinary text in the page; the picture behind them is drawn with WebGL 2.

## Files

- `index.html` — all the words, SEO metadata, product examples, and structured data
- `styles.css` — layout, type, and the fallbacks without WebGL or JavaScript
- `script.js` — which plate is in view, the flight between plates, the demonstrations, and accessibility enhancements
- `gl.js` — the few WebGL 2 helpers everything else is built on
- `spacetime.js` — paths of light around a black hole, computed once and read by the shaders
- `hole.js` — the black hole, its disc of gas, the sky, and the final grade
- `words.js` — the headlines and the wall of search hits that stand behind the hole
- `orbits.js` — the project map, the path of light, and the agents in orbit
- `phoenix.js` — the bird on the last plate
- `roslyn.js` — the projects, references, and search hits read from the pinned dotnet/roslyn checkout
- `fonts/` — Syne, Familjen Grotesk, and Cascadia Code, with their Open Font License
- `assets/` — the favicon, and two stills of the flight for browsers that cannot draw it
- `preview.mjs` — a package-free local server
- `verify.mjs` — package-free structural, asset-reference integrity, accessibility-reference, and launch-guard checks

The published page has no package manager, build command, CDN, analytics, or external runtime dependency, and it loads its fonts from this directory. The repository verifier is a development tool and requires Node.js 22 or later plus Git working-tree/index metadata (ordinary or split index) so it can prove every referenced file is tracked; it does not launch the Git executable.

## What is exact in the picture

The page labels its picture the way Phoenix labels an answer. The paths of light are computed from the Schwarzschild metric, and with them the shadow, the ring around it, the bent stars, the light path of the proof, and the clock rate in the corner. The texture, thickness, and temperature of the gas are drawn by hand, and so is the difference in brightness between its two sides, which is weaker than it would be. Headlines are bent by the exact amount only near the hole; further out the bend fades so that they stay readable.

The project map holds the C# and F# projects and the project references of dotnet/roslyn at the commit that the integration baseline pins. References to Visual Basic projects and through unresolved variables are left out. The verifier compares the numbers in the text with that data.

## Local preview

Browsers do not load JavaScript modules from `file://`, or from a server that sends them as plain text, as `python -m http.server` does on some Windows machines. The page then shows its fallback. Run the small server that comes with the page from the repository root:

```powershell
node website/preview.mjs 8080
```

Then open `http://localhost:8080/`.

## Verification

Run the package-free source checks from the repository root (with Node.js and Git working-tree metadata available):

```powershell
node website/verify.mjs
```

That command validates the current prelaunch state. Once licensing and production metadata are in place, run the stricter launch gate:

```powershell
node website/verify.mjs --launch
```

## Deployment

Deploy **only the contents of `website/`** to a static host. Do not publish the repository root, `artifacts/`, `.beads/`, or development configuration.

No production URL is currently configured, so the page intentionally omits a canonical URL, sitemap, `CNAME`, and absolute Open Graph image URL. It also ships with `noindex,nofollow`; change that only when the hosting destination and launch metadata are ready.

Before a public deployment:

1. Choose the hosting URL, update canonical/social metadata, and change the robots directive to `index,follow` at launch.
2. Reconfirm product claims against the intended public commit.
3. Keep the repository's Apache-2.0 `LICENSE`, `NOTICE`, and third-party notices published with every PhoenixCodeNav source or binary distribution.
4. Confirm the host serves CSS, JavaScript, SVG, WebP, and WOFF2 with their correct MIME types. This repository deploys through GitHub Pages. GitHub Pages caches each stable URL independently, so warm clients can briefly mix HTML and asset generations until those entries revalidate or expire; this workflow does not configure custom per-asset cache headers. Before upload, the deployment workflow runs `node ./website/verify.mjs --auto`, selecting prelaunch or launch checks from the committed robots directive while verifying source and asset-reference integrity. That gate proves repository coherence, not cross-resource cache atomicity. After deployment, verify the current HTML and its files with cold requests.

## Accessibility and motion

- All essential content remains available without JavaScript; every step and every example is then in view at once.
- Without WebGL 2, or when the graphics context is lost, two stills stand in for the flight and everything else keeps working.
- The headlines that the hole bends are still text in the page: they can be read aloud, selected, and found.
- A visible control pauses all motion, remembers the choice, and stops the frame loop. The loop also rests while the page is hidden.
- `prefers-reduced-motion` starts the page at rest, with still pictures and direct jumps between plates, and is followed when it changes after page load.
- Wheel, Page Up/Down, arrows, Space, Home, and End move by whole plates on large windows, and the Tab key brings the plate of the focused control into view. Small screens scroll as usual.
- The picture gives up resolution before it gives up frames, and gives way to the stills where even that is not enough.
- Code examples scroll horizontally inside keyboard-focusable, labeled regions instead of widening the page.
