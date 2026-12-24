#!/usr/bin/env node

import { createHash } from "node:crypto";
import { existsSync, readFileSync, realpathSync, statSync } from "node:fs";
import { dirname, isAbsolute, posix, relative, resolve, sep } from "node:path";
import { fileURLToPath } from "node:url";

const root = dirname(fileURLToPath(import.meta.url));
const repoRoot = resolve(root, "..");
const html = readFileSync(resolve(root, "index.html"), "utf8");
const readme = readFileSync(resolve(root, "README.md"), "utf8");
const gitAttributesPath = resolve(repoRoot, ".gitattributes");
const gitAttributesExists = existsSync(gitAttributesPath);
const gitAttributes = gitAttributesExists ? readFileSync(gitAttributesPath, "utf8") : "";
const roslynBaseline = JSON.parse(readFileSync(resolve(repoRoot, "tests/integration/roslyn-mcp-baseline.json"), "utf8"));
const failures = [];
let checks = 0;

function check(condition, message) {
  checks += 1;
  if (!condition) failures.push(message);
}

function structuredDataDiagnostic(source) {
  let data;
  try {
    data = JSON.parse(source);
  } catch (error) {
    return `Structured data must be valid JSON: ${error.message}`;
  }
  if (typeof data !== "object" || data === null || Array.isArray(data)) {
    return "Structured data must be a JSON object.";
  }
  if (data.operatingSystem !== "Windows") {
    return "Structured data must match the Windows setup path documented by this page.";
  }
  return "";
}

function matches(pattern, value = html) {
  return [...value.matchAll(pattern)];
}

function attribute(tag, name) {
  return new RegExp(`\\b${name}="([^"]*)"`, "i").exec(tag)?.[1] ?? "";
}

function decodeIndexVarint(index, offset) {
  if (offset >= index.length) throw new Error("Git index path varint is truncated.");
  let byte = index[offset++];
  let value = byte & 0x7f;
  while ((byte & 0x80) !== 0) {
    if (offset >= index.length || value > 0x00ff_ffff)
      throw new Error("Git index path varint is malformed.");
    value += 1;
    byte = index[offset++];
    value = (value << 7) + (byte & 0x7f);
  }
  return { value, offset };
}

function gitIndexChecksum(index, objectIdBytes) {
  if (objectIdBytes !== 20 && objectIdBytes !== 32)
    throw new Error(`Git index object id length ${objectIdBytes} is unsupported.`);
  if (!Buffer.isBuffer(index) || index.length < 12 + objectIdBytes)
    throw new Error("Git index is too short to contain its checksum.");
  const algorithm = objectIdBytes === 32 ? "sha256" : "sha1";
  return createHash(algorithm).update(index.subarray(0, -objectIdBytes)).digest();
}

function parseGitIndex(index, objectIdBytes) {
  if (!Buffer.isBuffer(index) || index.length < 12 ||
      index.subarray(0, 4).toString("ascii") !== "DIRC") {
    throw new Error("Git index signature is missing.");
  }
  const checksum = gitIndexChecksum(index, objectIdBytes);
  const storedChecksum = index.subarray(-objectIdBytes);
  if (!checksum.equals(storedChecksum)) throw new Error("Git index checksum is invalid.");
  const version = index.readUInt32BE(4);
  if (version < 2 || version > 4) throw new Error(`Git index v${version} is unsupported.`);
  const entryCount = index.readUInt32BE(8);
  if (entryCount > Math.floor(index.length / (42 + objectIdBytes)))
    throw new Error("Git index entry count exceeds the file bound.");

  const entries = [];
  let offset = 12;
  let previousPath = Buffer.alloc(0);
  for (let entry = 0; entry < entryCount; entry += 1) {
    const entryStart = offset;
    const fixedBytes = 40 + objectIdBytes + 2;
    if (offset + fixedBytes > index.length) throw new Error("Git index entry is truncated.");
    offset += 40 + objectIdBytes;
    const flags = index.readUInt16BE(offset);
    offset += 2;
    if ((flags & 0x4000) !== 0) {
      if (offset + 2 > index.length) throw new Error("Extended Git index flags are truncated.");
      offset += 2;
    }

    let pathBytes;
    if (version === 4) {
      const decoded = decodeIndexVarint(index, offset);
      offset = decoded.offset;
      if (decoded.value > previousPath.length)
        throw new Error("Git index path compression exceeds the previous path.");
      const nul = index.indexOf(0, offset);
      if (nul < 0) throw new Error("Git index path is unterminated.");
      pathBytes = Buffer.concat([
        previousPath.subarray(0, previousPath.length - decoded.value),
        index.subarray(offset, nul),
      ]);
      offset = nul + 1;
      previousPath = pathBytes;
    } else {
      const nul = index.indexOf(0, offset);
      if (nul < 0) throw new Error("Git index path is unterminated.");
      pathBytes = index.subarray(offset, nul);
      offset = nul + 1;
      const consumed = offset - entryStart;
      offset += (8 - (consumed % 8)) % 8;
    }
    if (offset > index.length) throw new Error("Git index path entry is malformed.");
    entries.push(pathBytes.toString("utf8"));
  }

  const checksumOffset = index.length - objectIdBytes;
  if (offset > checksumOffset) throw new Error("Git index entries overlap the checksum.");
  const extensions = new Map();
  while (offset < checksumOffset) {
    if (offset + 8 > checksumOffset) throw new Error("Git index extension header is truncated.");
    const signature = index.subarray(offset, offset + 4).toString("ascii");
    const size = index.readUInt32BE(offset + 4);
    offset += 8;
    if (size > checksumOffset - offset) throw new Error(`Git index ${signature} extension is truncated.`);
    if (extensions.has(signature)) throw new Error(`Git index ${signature} extension is duplicated.`);
    extensions.set(signature, index.subarray(offset, offset + size));
    offset += size;
  }
  for (const signature of extensions.keys()) {
    if (/^[a-z]/.test(signature) && signature !== "link")
      throw new Error(`Required Git index extension ${signature} is unsupported.`);
  }
  if (entries.some((path) => path.length === 0) && !extensions.has("link"))
    throw new Error("Ordinary Git index entries must have non-empty paths.");
  return { entries, extensions, checksum };
}

function parseEwahBitmap(data, offset, maximumBits) {
  if (offset + 8 > data.length) throw new Error("Split-index EWAH header is truncated.");
  const bitSize = data.readUInt32BE(offset);
  const wordCount = data.readUInt32BE(offset + 4);
  offset += 8;
  if (bitSize > maximumBits) throw new Error("Split-index EWAH bitmap exceeds the shared index.");
  const wordsBytes = wordCount * 8;
  if (!Number.isSafeInteger(wordsBytes) || offset + wordsBytes + 4 > data.length)
    throw new Error("Split-index EWAH words are truncated.");

  const bits = new Set();
  let wordIndex = 0;
  let outputBit = 0;
  while (wordIndex < wordCount) {
    const rlw = data.readBigUInt64BE(offset + wordIndex * 8);
    wordIndex += 1;
    const runBit = (rlw & 1n) !== 0n;
    const runLength = Number((rlw >> 1n) & 0xffff_ffffn);
    const literalCount = Number(rlw >> 33n);
    if (literalCount > wordCount - wordIndex)
      throw new Error("Split-index EWAH literal count exceeds its word array.");
    const runBits = runLength * 64;
    if (runLength > Math.ceil(Math.max(0, bitSize - outputBit) / 64))
      throw new Error("Split-index EWAH run exceeds its bit size.");
    if (runBit) {
      const end = Math.min(bitSize, outputBit + runBits);
      for (let bit = outputBit; bit < end; bit += 1) bits.add(bit);
    }
    outputBit += runBits;

    if (literalCount > Math.ceil(Math.max(0, bitSize - outputBit) / 64))
      throw new Error("Split-index EWAH literals exceed its bit size.");
    for (let literal = 0; literal < literalCount; literal += 1) {
      const word = data.readBigUInt64BE(offset + wordIndex * 8);
      wordIndex += 1;
      const availableBits = Math.min(64, Math.max(0, bitSize - outputBit));
      for (let bit = 0; bit < availableBits; bit += 1) {
        if ((word & (1n << BigInt(bit))) !== 0n) bits.add(outputBit + bit);
      }
      outputBit += 64;
    }
  }
  if (outputBit < bitSize) throw new Error("Split-index EWAH bitmap is shorter than its bit size.");
  offset += wordsBytes;
  const currentRlw = data.readUInt32BE(offset);
  if ((wordCount === 0 && currentRlw !== 0) || (wordCount > 0 && currentRlw >= wordCount))
    throw new Error("Split-index EWAH current-RLW position is invalid.");
  return { bits, offset: offset + 4 };
}

function splitIndexHash(link, objectIdBytes) {
  if (link.length < objectIdBytes) throw new Error("Split-index link hash is truncated.");
  return link.subarray(0, objectIdBytes);
}

function mergeSplitIndex(overlay, shared, link, objectIdBytes) {
  if (shared.extensions.has("link")) throw new Error("Nested split Git indexes are unsupported.");
  const hash = splitIndexHash(link, objectIdBytes);
  if (hash.some((byte) => byte !== 0) &&
      (!Buffer.isBuffer(shared.checksum) || !hash.equals(shared.checksum))) {
    throw new Error("Split Git index base checksum does not match its link hash.");
  }
  let offset = objectIdBytes;
  const deleted = parseEwahBitmap(link, offset, shared.entries.length);
  offset = deleted.offset;
  const replaced = parseEwahBitmap(link, offset, shared.entries.length);
  offset = replaced.offset;
  if (offset !== link.length) throw new Error("Split-index link extension has trailing data.");
  for (const position of deleted.bits) {
    if (replaced.bits.has(position))
      throw new Error("Split-index entry cannot be both deleted and replaced.");
  }
  if (replaced.bits.size > overlay.entries.length)
    throw new Error("Split-index replacement bitmap exceeds overlay entries.");

  const paths = new Set();
  let replacement = 0;
  for (let position = 0; position < shared.entries.length; position += 1) {
    let path = shared.entries[position];
    if (replaced.bits.has(position)) {
      const overlayPath = overlay.entries[replacement++];
      if (overlayPath) path = overlayPath;
    }
    if (!deleted.bits.has(position)) paths.add(path);
  }
  for (; replacement < overlay.entries.length; replacement += 1) {
    const path = overlay.entries[replacement];
    if (!path) throw new Error("Split-index added entry has an empty path.");
    paths.add(path);
  }
  return { hash, paths };
}

function resolveGitIndex() {
  const marker = resolve(repoRoot, ".git");
  if (!existsSync(marker)) throw new Error("Repository .git metadata is missing.");
  const markerStat = statSync(marker);
  let gitDirectory;
  if (markerStat.isDirectory()) {
    gitDirectory = realpathSync(marker);
  } else if (markerStat.isFile() && markerStat.size <= 4 * 1024) {
    const match = /^gitdir:\s*(.+)\s*$/i.exec(readFileSync(marker, "utf8"));
    if (!match) throw new Error("Repository .git file is malformed.");
    gitDirectory = realpathSync(isAbsolute(match[1])
      ? match[1]
      : resolve(dirname(marker), match[1]));
  } else {
    throw new Error("Repository .git metadata is not a directory or bounded gitdir file.");
  }

  let commonDirectory = gitDirectory;
  const commonMarker = resolve(gitDirectory, "commondir");
  if (existsSync(commonMarker) && statSync(commonMarker).isFile() &&
      statSync(commonMarker).size <= 4 * 1024) {
    const value = readFileSync(commonMarker, "utf8").trim();
    if (!value) throw new Error("Git commondir file is empty.");
    commonDirectory = realpathSync(isAbsolute(value) ? value : resolve(gitDirectory, value));
  }
  return { indexPath: resolve(gitDirectory, "index"), commonDirectory };
}

function readTrackedPaths() {
  try {
    const { indexPath, commonDirectory } = resolveGitIndex();
    const indexStat = statSync(indexPath);
    if (!indexStat.isFile() || indexStat.size > 256 * 1024 * 1024)
      throw new Error("Git index is missing or exceeds the 256 MiB verifier bound.");
    let objectIdBytes = 20;
    const configPath = resolve(commonDirectory, "config");
    if (existsSync(configPath)) {
      const configStat = statSync(configPath);
      if (!configStat.isFile() || configStat.size > 1024 * 1024)
        throw new Error("Git config is not a bounded regular file.");
      if (/^\s*objectFormat\s*=\s*sha256\s*$/im.test(readFileSync(configPath, "utf8")))
        objectIdBytes = 32;
    }
    const index = parseGitIndex(readFileSync(indexPath), objectIdBytes);
    const link = index.extensions.get("link");
    if (!link) return { paths: new Set(index.entries), failure: "" };

    const hash = splitIndexHash(link, objectIdBytes);
    let shared = { entries: [], extensions: new Map() };
    if (hash.some((byte) => byte !== 0)) {
      const sharedPath = resolve(dirname(indexPath), `sharedindex.${hash.toString("hex")}`);
      const sharedStat = statSync(sharedPath);
      if (!sharedStat.isFile() || sharedStat.size > 256 * 1024 * 1024)
        throw new Error("Split Git index base is missing or exceeds the 256 MiB verifier bound.");
      shared = parseGitIndex(readFileSync(sharedPath), objectIdBytes);
    }
    return { paths: mergeSplitIndex(index, shared, link, objectIdBytes).paths, failure: "" };
  } catch (error) {
    const diagnostic = error instanceof Error ? error.message : String(error);
    return { paths: new Set(), failure: `Git index tracking check failed: ${diagnostic}` };
  }
}

const trackedPaths = readTrackedPaths();

function trackedFileStatus(relativePath) {
  if (trackedPaths.failure) return { tracked: false, failure: trackedPaths.failure };
  return {
    tracked: trackedPaths.paths.has(relativePath.replaceAll("\\", "/")),
    failure: "",
  };
}

function checkTracked(relativePath, message) {
  const status = trackedFileStatus(relativePath);
  if (status.failure) {
    check(false, status.failure);
    return;
  }
  check(status.tracked, message);
}

function pathStaysInside(parent, candidate, pathApi = { relative, isAbsolute, sep }) {
  const fromParent = pathApi.relative(parent, candidate);
  return fromParent === "" || (!pathApi.isAbsolute(fromParent) && fromParent !== ".." &&
    !fromParent.startsWith(`..${pathApi.sep}`));
}

function documentedAssetReferences(source) {
  return [...source.matchAll(/`([\w-]+\.(?:css|js))`/gi)]
    .map((match) => match[1])
    .sort();
}

function sameAssetInventory(left, right) {
  const sortedLeft = [...left].sort();
  const sortedRight = [...right].sort();
  return sortedLeft.length === sortedRight.length &&
    sortedLeft.every((asset, index) => asset === sortedRight[index]);
}

function reducedMotionBlocks(source) {
  const blocks = [];
  for (const media of source.matchAll(/@media\s*\(prefers-reduced-motion:\s*reduce\)\s*\{/ig)) {
    const openingBrace = media.index + media[0].lastIndexOf("{");
    let depth = 0;
    let closingBrace = -1;
    for (let index = openingBrace; index < source.length; index += 1) {
      if (source[index] === "{") depth += 1;
      if (source[index] === "}") depth -= 1;
      if (depth === 0) {
        closingBrace = index;
        break;
      }
    }
    if (closingBrace < 0) return null;
    blocks.push(source.slice(openingBrace + 1, closingBrace));
  }
  return blocks;
}

function reducedMotionKeepsPictureVisible(source) {
  const blocks = reducedMotionBlocks(source);
  if (!blocks || blocks.length === 0) return false;
  // The picture stands still for these visitors, but it must not be taken away from them.
  return !blocks.some((block) => matches(/([^{}]+)\{([^{}]*)\}/g, block).some((rule) =>
    /#stage(?![\w-])/.test(rule[1].replace(/\[[^\]]*\]/g, "")) &&
    /(?:^|;)\s*(?:display\s*:\s*none|visibility\s*:\s*hidden|opacity\s*:\s*0(?:\.0*)?)\s*(?:!important\s*)?(?:;|$)/i.test(rule[2])));
}

function metaContents(attributeName, attributeValue) {
  return matches(/<meta\b[^>]*>/gi).map((match) => match[0])
    .filter((candidate) => attribute(candidate, attributeName).toLowerCase() === attributeValue.toLowerCase())
    .map((tag) => attribute(tag, "content"));
}

function metaContent(attributeName, attributeValue) {
  return metaContents(attributeName, attributeValue)[0] ?? "";
}

function isAbsoluteHttps(value) {
  try {
    return new URL(value).protocol === "https:";
  } catch {
    return false;
  }
}

function htmlCode(id) {
  const escaped = id.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
  const match = new RegExp(`<pre\\s+id="${escaped}"[^>]*><code>([\\s\\S]*?)<\\/code><\\/pre>`, "i").exec(html);
  if (!match) return "";
  return match[1]
    .replaceAll("&lt;", "<")
    .replaceAll("&gt;", ">")
    .replaceAll("&amp;", "&");
}

function hasExactRobotsPolicy(robotsTokens, expectedTokens) {
  return robotsTokens.length === expectedTokens.length &&
    new Set(robotsTokens).size === robotsTokens.length &&
    expectedTokens.every((token) => robotsTokens.includes(token));
}

function selectsLaunchMode(argumentsList, robotsTokens) {
  if (argumentsList.includes("--launch")) return true;
  return argumentsList.includes("--auto") &&
    hasExactRobotsPolicy(robotsTokens, ["index", "follow"]);
}

function robotsTokensForContents(contents) {
  if (contents.length !== 1) return [];
  return contents[0].toLowerCase().split(",").map((token) => token.trim()).filter(Boolean);
}

const args = process.argv.slice(2);
const robotsContents = metaContents("name", "robots");
const modeRobots = robotsTokensForContents(robotsContents);
const launchMode = selectsLaunchMode(args, modeRobots);
check(args.length <= 1 && args.every((argument) => argument === "--launch" || argument === "--auto"),
  "Only one optional --launch or --auto argument is supported.");
check(robotsContents.length === 1, "The page must contain exactly one robots meta tag.");
check(robotsTokensForContents(["index,follow", "noindex,nofollow"]).length === 0,
  "Robots parsing must reject multiple robots meta tags instead of selecting the first.");
check(selectsLaunchMode(["--auto"], ["index", "follow"]),
  "Automatic verification mode must select launch checks for index,follow.");
check(!selectsLaunchMode(["--auto"], ["noindex", "nofollow"]),
  "Automatic verification mode must select prelaunch checks for noindex,nofollow.");
check(!selectsLaunchMode(["--auto"], ["index", "follow", "nofollow"]),
  "Automatic verification mode must reject a launch policy containing nofollow.");
check(!selectsLaunchMode(["--auto"], ["index", "follow", "none"]),
  "Automatic verification mode must reject a launch policy containing none.");
check(!selectsLaunchMode(["--auto"], ["index", "follow", "follow"]),
  "Automatic verification mode must reject duplicate launch-policy tokens.");

function finishGitIndexFixture(content, objectIdBytes = 20) {
  const algorithm = objectIdBytes === 32 ? "sha256" : "sha1";
  return Buffer.concat([content, createHash(algorithm).update(content).digest()]);
}

function makeV2IndexFixture(paths, extensions = [], objectIdBytes = 20) {
  const header = Buffer.alloc(12);
  header.write("DIRC", 0, "ascii");
  header.writeUInt32BE(2, 4);
  header.writeUInt32BE(paths.length, 8);
  const entries = paths.map((path) => {
    const pathBytes = Buffer.from(path, "utf8");
    const fixed = Buffer.alloc(40 + objectIdBytes + 2);
    fixed.writeUInt16BE(Math.min(pathBytes.length, 0x0fff), 40 + objectIdBytes);
    const unpadded = Buffer.concat([fixed, pathBytes, Buffer.alloc(1)]);
    return Buffer.concat([unpadded, Buffer.alloc((8 - (unpadded.length % 8)) % 8)]);
  });
  const encodedExtensions = extensions.map(({ signature, data }) => {
    const extensionHeader = Buffer.alloc(8);
    extensionHeader.write(signature, 0, "ascii");
    extensionHeader.writeUInt32BE(data.length, 4);
    return Buffer.concat([extensionHeader, data]);
  });
  return finishGitIndexFixture(Buffer.concat([header, ...entries, ...encodedExtensions]),
    objectIdBytes);
}

function makeV4IndexFixture() {
  const header = Buffer.alloc(12);
  header.write("DIRC", 0, "ascii");
  header.writeUInt32BE(4, 4);
  header.writeUInt32BE(2, 8);
  const fixedA = Buffer.alloc(62);
  const fixedB = Buffer.alloc(62);
  const first = Buffer.from("website/a.js", "utf8");
  const secondSuffix = Buffer.from("b.js", "utf8");
  fixedA.writeUInt16BE(first.length, 60);
  fixedB.writeUInt16BE("website/b.js".length, 60);
  return finishGitIndexFixture(Buffer.concat([
    header,
    fixedA, Buffer.from([0]), first, Buffer.alloc(1),
    fixedB, Buffer.from([4]), secondSuffix, Buffer.alloc(1),
  ]));
}

function makeEwahFixture(bitSize, setBits) {
  const literalCount = Math.ceil(bitSize / 64);
  const words = [BigInt(literalCount) << 33n];
  for (let wordIndex = 0; wordIndex < literalCount; wordIndex += 1) {
    let word = 0n;
    for (const bit of setBits) {
      if (Math.floor(bit / 64) === wordIndex) word |= 1n << BigInt(bit % 64);
    }
    words.push(word);
  }
  const result = Buffer.alloc(8 + words.length * 8 + 4);
  result.writeUInt32BE(bitSize, 0);
  result.writeUInt32BE(words.length, 4);
  words.forEach((word, index) => result.writeBigUInt64BE(word, 8 + index * 8));
  result.writeUInt32BE(0, 8 + words.length * 8);
  return result;
}

function makeSplitLinkFixture(hash, sharedCount, deleted, replaced) {
  return Buffer.concat([
    hash,
    makeEwahFixture(sharedCount, deleted),
    makeEwahFixture(sharedCount, replaced),
  ]);
}

check(parseGitIndex(makeV2IndexFixture(["README.md", "website/script.js"]), 20).entries
  .join("\0") === ["README.md", "website/script.js"].join("\0"),
"The Git index parser must read ordinary v2 staged paths.");
check(parseGitIndex(makeV2IndexFixture(["website/script.js"], [], 32), 32).entries[0] ===
  "website/script.js",
"The Git index parser must validate and read SHA-256 index checksums.");
check(parseGitIndex(makeV4IndexFixture(), 20).entries.join("\0") ===
  ["website/a.js", "website/b.js"].join("\0"),
"The Git index parser must reconstruct v4 prefix-compressed paths.");
const splitShared = parseGitIndex(makeV2IndexFixture([
  "README.md", "website/old.js", "website/styles.css",
]), 20);
const splitHash = splitShared.checksum;
const splitLink = makeSplitLinkFixture(splitHash, splitShared.entries.length,
  [2], [1]);
const splitOverlay = parseGitIndex(makeV2IndexFixture(["", "website/new.js"], [
  { signature: "link", data: splitLink },
]), 20);
check([...mergeSplitIndex(splitOverlay, splitShared, splitLink, 20).paths].sort().join("\0") ===
  ["README.md", "website/new.js", "website/old.js"].join("\0"),
"The Git index parser must merge split-index replacement, deletion, and addition entries.");
const tamperedIndex = makeV2IndexFixture(["website/script.js"]);
tamperedIndex[20] ^= 1;
let tamperedIndexRejected = false;
try { parseGitIndex(tamperedIndex, 20); }
catch { tamperedIndexRejected = true; }
check(tamperedIndexRejected, "The Git index parser must reject a tampered index checksum.");
let mismatchedSharedIndexRejected = false;
try {
  const wrongLink = makeSplitLinkFixture(Buffer.alloc(20, 0x2a),
    splitShared.entries.length, [], []);
  mergeSplitIndex(splitOverlay, splitShared, wrongLink, 20);
} catch { mismatchedSharedIndexRejected = true; }
check(mismatchedSharedIndexRejected,
  "The split-index parser must reject a shared index whose digest differs from the link hash.");
let malformedIndexRejected = false;
try { parseGitIndex(Buffer.from("not-an-index"), 20); }
catch { malformedIndexRejected = true; }
check(malformedIndexRejected, "The Git index parser must fail closed on malformed input.");
check(!trackedFileStatus("website/definitely-untracked-probe.js").tracked,
  "The Git index tracking check must reject an absent path.");
check(pathStaysInside("/repo/website", "/repo/website/asset.js", posix) &&
  !pathStaysInside("/repo/website", "/repo/WEBSITE/asset.js", posix) &&
  !pathStaysInside("/repo/website", "/repo/website-other/asset.js", posix),
"Local-asset containment must reject POSIX case-variant and prefix sibling directories.");

const ids = matches(/\bid="([^"]+)"/g).map((match) => match[1]);
const idSet = new Set(ids);
check(ids.length === idSet.size, "Every id must be unique.");

for (const match of matches(/<a\b[^>]*\bhref="#([^"]+)"[^>]*>/gi)) {
  check(idSet.has(match[1]), `Fragment link #${match[1]} must resolve to an element id.`);
}

for (const match of matches(/\b(?:aria-controls|aria-labelledby)="([^"]+)"/gi)) {
  for (const id of match[1].trim().split(/\s+/)) {
    check(idSet.has(id), `ARIA reference ${id} must resolve to an element id.`);
  }
}

for (const match of matches(/\bdata-copy="([^"]+)"/gi)) {
  check(idSet.has(match[1]), `Copy source ${match[1]} must resolve to an element id.`);
}

for (const match of matches(/<a\b[^>]*\btarget="_blank"[^>]*>/gi)) {
  check(/\brel="[^"]*\bnoopener\b[^"]*"/i.test(match[0]), "Every target=_blank link must use rel=noopener.");
}

const localReferences = matches(/\b(?:href|src)="([^"]+)"/gi)
  .map((match) => match[1])
  .filter((reference) => !/^(?:[a-z]+:|#)/i.test(reference));
const assets = localReferences.map((reference) => {
  const cleanReference = reference.split(/[?#]/, 1)[0];
  const path = resolve(root, cleanReference);
  const contained = pathStaysInside(root, path);
  return { reference, cleanReference, path, contained, exists: contained && existsSync(path) };
});

for (const asset of assets) {
  check(asset.contained, `Local asset ${asset.reference} must stay inside website/.`);
  check(asset.exists, `Local asset ${asset.reference} must exist.`);
}

const stylesheets = assets.filter((asset) => asset.cleanReference.endsWith(".css"));
const scripts = assets.filter((asset) => asset.cleanReference.endsWith(".js"));
check(stylesheets.length === 1, "The page must reference exactly one local stylesheet.");
check(scripts.length === 1, "The page must reference exactly one local JavaScript file.");

// The entry script imports the others, and the stylesheet names the fonts and the stills.
const siteFile = (reference) => {
  const path = resolve(root, reference);
  const contained = pathStaysInside(root, path);
  return { reference, path, contained, exists: contained && existsSync(path) };
};
const modules = [];
for (const queue = scripts.map((asset) => asset.cleanReference); queue.length > 0;) {
  const reference = queue.shift();
  if (modules.some((module) => module.reference === reference)) continue;
  const file = siteFile(reference);
  const source = file.exists ? readFileSync(file.path, "utf8") : "";
  modules.push({ ...file, source });
  queue.push(...matches(/^\s*(?:import|export)\b[^;]*?\bfrom\s*["']\.\/([^"']+)["']/gm, source).map((match) => match[1]));
  check(!/\bfrom\s*["'](?!\.\/)|\bimport\s*\(|\bimport\s*["']/.test(source),
    `${reference} must import only its neighbours, by name.`);
}
const styleFiles = stylesheets.filter((asset) => asset.exists)
  .flatMap((asset) => matches(/url\(\s*["']?([^"')]+)["']?\s*\)/gi, readFileSync(asset.path, "utf8")))
  .map((match) => siteFile(match[1]));
for (const file of [...modules, ...styleFiles]) {
  check(file.contained && file.exists, `Site file ${file.reference} must exist inside website/.`);
}
check(!/<(?:script|img|iframe)\b[^>]*\b(?:src|href)="(?:https?:)?\/\//i.test(html) &&
  !/<link\b(?=[^>]*\brel="(?:stylesheet|preload|modulepreload|icon)")[^>]*\bhref="(?:https?:)?\/\//i.test(html) &&
  !/\bfetch\(|XMLHttpRequest|sendBeacon|WebSocket|EventSource/.test(modules.map((module) => module.source).join("\n")),
"The page must not load anything from, or report anything to, another host.");
check(existsSync(resolve(root, "fonts/OFL.txt")), "The bundled fonts must carry their Open Font License.");
for (const [name, family] of [["syne", "Syne"], ["familjen", "Familjen Grotesk"], ["cascadia", "Cascadia Code"]]) {
  check(!styleFiles.some((file) => file.reference.startsWith(`fonts/${name}`)) ||
    (existsSync(resolve(root, "fonts/OFL.txt")) && readFileSync(resolve(root, "fonts/OFL.txt"), "utf8").includes(`${family}: Copyright`)),
  `fonts/OFL.txt must name the copyright holders of ${family}.`);
}

const referencedAssets = [...stylesheets.map((asset) => asset.cleanReference), ...modules.map((module) => module.reference)]
  .sort();
const documentedAssets = documentedAssetReferences(readme);
check(sameAssetInventory(documentedAssets, referencedAssets),
"The website README must list the exact CSS and JavaScript assets referenced by index.html.");
check(sameAssetInventory(
  documentedAssetReferences("`styles.css` `script.js`"),
  ["styles.css", "script.js"]),
"The README asset verifier must accept the stable asset inventory.");
check(!sameAssetInventory(
  documentedAssetReferences("`styles.css`"),
  ["styles.css", "script.js"]),
"The README asset verifier must reject an incomplete asset inventory.");
check(!sameAssetInventory(
  documentedAssetReferences("`script.js` `script.js`"),
  ["styles.css", "script.js"]),
"The README asset verifier must reject an equal-length mismatched asset inventory.");
check(/GitHub Pages caches each stable URL independently, so warm clients can briefly mix HTML and asset generations/i.test(readme),
"The website README must disclose the residual mixed-generation cache window for stable asset names.");

check(gitAttributesExists, "The repository must keep .gitattributes for website line-ending normalization.");
checkTracked(".gitattributes", "The repository .gitattributes file must be tracked in Git.");
check(/^website\/\*\.css text eol=lf$/m.test(gitAttributes),
  ".gitattributes must normalize top-level website CSS to LF.");
check(/^website\/\*\.js text eol=lf$/m.test(gitAttributes),
  ".gitattributes must normalize top-level website JavaScript to LF.");
check(/^website\/\*\*\/\*\.css text eol=lf$/m.test(gitAttributes),
  ".gitattributes must normalize nested website CSS to LF.");
check(/^website\/\*\*\/\*\.js text eol=lf$/m.test(gitAttributes),
  ".gitattributes must normalize nested website JavaScript to LF.");

for (const reference of new Set([...assets.map((asset) => asset.cleanReference),
  ...modules.map((module) => module.reference), ...styleFiles.map((file) => file.reference), "fonts/OFL.txt"])) {
  checkTracked(`website/${reference}`, `Site file ${reference} must be tracked in Git.`);
}

const structuredData = matches(/<script\b[^>]*type="application\/ld\+json"[^>]*>([\s\S]*?)<\/script>/gi);
check(structuredData.length === 1, "The page must contain exactly one JSON-LD block.");
if (structuredData.length === 1) {
  const diagnostic = structuredDataDiagnostic(structuredData[0][1]);
  check(diagnostic === "", diagnostic || "Structured data must be valid and match the documented shape.");
}
check(structuredDataDiagnostic("{").startsWith("Structured data must be valid JSON:"),
  "The JSON-LD verifier must classify syntax errors as invalid JSON.");
check(structuredDataDiagnostic("null") === "Structured data must be a JSON object.",
  "The JSON-LD verifier must classify valid non-object JSON as a shape error.");
check(structuredDataDiagnostic('{"operatingSystem":"Linux"}') ===
  "Structured data must match the Windows setup path documented by this page.",
  "The JSON-LD verifier must keep the Windows operating-system contract.");
check(structuredDataDiagnostic('{"operatingSystem":"Windows"}') === "",
  "The JSON-LD verifier must accept the documented Windows object.");

check(/<html\b[^>]*\bclass="[^"]*\bno-js\b[^"]*"[^>]*\blang="en"/i.test(html), "The document must ship with the no-JavaScript fallback class and language.");
check(!/<button\b(?![^>]*\btype="button")[^>]*>/i.test(html), "Every button must declare type=button.");
const plain = (markup) => markup.replace(/<[^>]+>/g, " ").replace(/\s+/g, " ").trim();
const page = (id) => new RegExp(`<section\\b[^>]*\\bid="${id}"[\\s\\S]*?</section>`, "i").exec(html)?.[0] ?? "";
check(matches(/<section\b[^>]*\bid="([^"]+)"/gi).map((match) => match[1]).join(" ") === "top find map proof trust connect rise",
  "The page must keep its seven parts in the order of the flight.");
check(matches(/<h1\b/gi).length === 1 && matches(/<h2\b/gi).length === 6, "Every part must have one headline of its own.");
check(/large C# and mixed C#\/F# repositories/.test(plain(page("top"))) && /\bMCP\b/.test(plain(page("top"))) &&
  /\bterminal\b/.test(plain(page("top"))) && /how far it can be trusted/.test(plain(page("top"))),
  "The first part must introduce local navigation, MCP and CLI access, and confidence labels.");

// The numbers on the page are read from the same data that the map draws.
const { PROJECTS, FOUND, HITS } = await import("./roslyn.js");
const users = PROJECTS.map(() => []);
PROJECTS.forEach((project, index) => project[4].forEach((other) => users[other].push(index)));
const felt = new Set([0]);
for (const index of felt) users[index].forEach((user) => felt.add(user));
check(PROJECTS.length === roslynBaseline.counts.projects,
  "The map must hold as many projects as the pinned Roslyn baseline.");
check(plain(page("map")).includes(`${PROJECTS.length} C# and F# projects`) &&
  plain(page("map")).includes(`Change one project, ${felt.size - 1} feel it.`) &&
  plain(page("map")).includes(`${users[0].length} projects refer to it, ${felt.size - 1 - users[0].length} more reach it`),
"The numbers beside the map must agree with the projects and references that it draws.");
check(plain(page("find")).startsWith(`One name, ${FOUND.lines} lines.`) &&
  plain(page("find")).includes(`${FOUND.lines} lines in ${FOUND.files} files`) && HITS.length < FOUND.lines,
"The numbers of the text search must agree with the data of the wall behind them.");
check(plain(page("find")).includes(`line: ${roslynBaseline.understandingTarget.calleeLine}, column: ${roslynBaseline.understandingTarget.calleeColumn}`),
  "The question to the compiler must name the integration-tested symbol position.");

const understanding = roslynBaseline.understandingTarget;
const understandingSource = htmlCode("anatomy-raw");
const understandingRequest = htmlCode("anatomy-enriched");
const understandingChain = htmlCode("anatomy-edges");
const definitionExampleText = htmlCode("anatomy-envelope");
const understandingConclusion = htmlCode("anatomy-workspace");
const understandingPathSlash = understanding.path.lastIndexOf("/") + 1;
const understandingPathPrefix = understanding.path.slice(0, understandingPathSlash);
const understandingFileName = understanding.path.slice(understandingPathSlash);

check(understandingSource.includes(understanding.propertySignature), "The code-understanding walkthrough must show the receiver's real declared type.");
check(understandingSource.includes(understanding.followOnText), "The code-understanding walkthrough must show the real follow-on Compilation use.");
check(understandingRequest.includes(`path: "${understandingPathPrefix}"`) &&
  understandingRequest.includes(`"${understandingFileName}"`),
"The definition request must target the pinned Roslyn understanding fixture.");
check(understandingRequest.includes(`name: "${understanding.calleeName}"`) &&
  understandingRequest.includes(`line: ${understanding.calleeLine}`) &&
  understandingRequest.includes(`column: ${understanding.calleeColumn}`),
"The definition request must preserve the integration-tested symbol position.");
check(/mode:\s*"semantic"/.test(understandingRequest) && /includeBody:\s*true/.test(understandingRequest),
  "The code-understanding request must require semantic resolution with live declaration source.");
check(understandingChain.includes("Task<Compilation>") &&
  understandingChain.includes("newCompilation : Compilation"),
"The reasoning chain must connect the bound task return to the awaited variable type.");
check(Boolean(definitionExampleText), "The code-understanding walkthrough must publish a definition response example.");
if (definitionExampleText) {
  try {
    const example = JSON.parse(definitionExampleText);
    check(example.name === understanding.calleeName, "The definition example must name the integration-tested callee.");
    check(typeof example.symbol === "object" && example.symbol !== null &&
      example.symbol.kind === "method" &&
      example.symbol.containingType === "RegularCompilationTracker",
    "The definition example must expose the compiler-bound method identity.");
    check(Array.isArray(example.declarations) &&
      example.declarations.some((declaration) =>
        declaration.path === understanding.calleeDefinitionPath &&
        Number.isInteger(declaration.startLine) &&
        Number.isInteger(declaration.endLine)),
    "The definition example must point at the pinned Roslyn declaration.");
    check(example.declarations[0]?.startLine === roslynBaseline.methodTarget.line &&
      plain(page("find")).includes(`on lines ${example.declarations[0].startLine} to ${example.declarations[0].endLine} of`),
    "The compiler's answer beside the search must name the lines of the definition example.");
    check(example.body?.path === understanding.calleeDefinitionPath &&
      example.body.source.includes(understanding.calleeSignature) &&
      example.body.freshness === "live",
    "The definition example must carry the real live Task<Compilation> declaration source.");
    check(typeof example.meta === "object" && example.meta !== null, "The definition example must contain meta.");
    check(!Object.hasOwn(example, "implementations") &&
      !Object.hasOwn(example, "totalReferences") &&
      !Object.hasOwn(example, "groups"),
    "The definition example must not borrow fields from other MCP operations.");
    check(example.meta.confidence === "exact" && example.meta.navigationLayer === "semantic", "The definition example must label compiler evidence as exact semantic navigation.");
    check(/^[0-9a-f]{32}$/.test(example.meta.indexVersion), "The representative indexVersion must preserve the emitted opaque GUID format.");
    check(/^\d+\.\d+\.\d+\+(?:[0-9a-f]{12}|unknown)$/.test(example.meta.build),
      "The representative build stamp must use Phoenix's standard twelve-character lowercase hexadecimal commit suffix or unknown.");
    check(example.meta.indexMode === "daemon",
      "The representative indexMode must show the shared-daemon runtime, the ordinary topology since the transparent daemon default.");
  } catch (error) {
    check(false, `The definition response example must be valid JSON after HTML entity decoding: ${error.message}`);
  }
}

const anatomySection = page("proof");
check(/compile ownership comes from the index[\s\S]*bounded live source read supplies the declared receiver type/i.test(anatomySection),
  "The walkthrough must distinguish indexed compile ownership from live receiver-type evidence.");
check(!/same bytes|same immutable solution snapshot|live body\s*·\s*pinned snapshot/i.test(anatomySection),
  "The walkthrough must not collapse separately captured text and semantic evidence into one snapshot.");
check(/does not claim[\s\S]*full expression inference/i.test(anatomySection),
  "The walkthrough must distinguish its proof chain from unsupported full expression inference.");
check(/semantic_unavailable/i.test(anatomySection),
  "The walkthrough must disclose the honest semantic-unavailable boundary.");
check(/indexed ownership[\s\S]*text\s*·\s*live receiver context[\s\S]*exact\s*·\s*semantic call binding[\s\S]*separately read\s*·\s*live declaration body/i.test(understandingConclusion),
  "The agent conclusion must label every evidence hop separately.");

check(/one shared Phoenix daemon per workspace/i.test(html),
  "The trust boundary must state that attached agents share one Phoenix daemon per workspace.");
check(/one shared Phoenix daemon per workspace: one index writer, one watcher and one warm semantic state/i.test(plain(page("connect"))),
  "The page must describe the shared-daemon runtime that agents join transparently.");
check(/typed, actionable cause/i.test(plain(page("connect"))),
  "The page must explain the typed startup-failure surface.");
check(!/\bread-only follower\b|\bwriter\/follower\b/i.test(html),
  "The site must not describe the retired writer/follower topology as the current runtime.");
check(/Bounded F# support includes search, indexed declarations, outlines, position lookups, definitions through a supported F# project-reference closure, implementations, callers and callees, compiler-bound references across proven workspace dependents, and single-target netstandard2\.0\/2\.1 semantics\./i.test(html) &&
  /F# type hierarchy, semantic navigation through C# project references, compatibility fallback from multi-target children, and netstandard1\.x compile inputs remain unsupported\./i.test(html) &&
  !/references (?:only )?in the selected project|project-to-project F# references remain unsupported|F# implementations, callers, callees, and hierarchy remain unsupported|callers, callees[^.]*remain unsupported/i.test(html),
  "The F# summary must state supported workspace navigation and the remaining language boundaries without retaining retired restrictions.");

check(["exact", "indexed", "heuristic"].every((label) => page("trust").includes(`>${label}</dt>`)),
  "The page must explain all three confidence labels.");
const portalLink = matches(/<a\b[^>]*href="https:\/\/github\.com\/grlap\/PhoenixCodeNav\/blob\/main\/src\/CodeNav\.Portal\/README\.md"[^>]*>([^<]*)<\/a>/gi);
check(portalLink.length === 1 && /early access/i.test(portalLink[0][1]),
  "The link to the Operations portal must disclose its early-access status.");

const installGuideUrl = "https://github.com/grlap/PhoenixCodeNav#install-work-machine";
const installGuideLinks = matches(/<a\b[^>]*>/gi)
  .map((match) => match[0])
  .filter((tag) => attribute(tag, "href") === installGuideUrl);
check(!/<section\b[^>]*\bid="setup"/i.test(html) && !/From source to first answer/i.test(html),
  "The website must leave installation guidance to the README instead of embedding a setup walkthrough.");
check(!/href="#setup"/i.test(html),
  "The website must not retain links to the removed setup section.");
check(installGuideLinks.length === 2 && installGuideLinks.every((tag) =>
  attribute(tag, "target") === "_blank" && attribute(tag, "rel").split(/\s+/).includes("noopener")),
"The first and the last part must link safely to the README installation guide.");

const robots = modeRobots;
if (launchMode) {
  check(hasExactRobotsPolicy(robots, ["index", "follow"]),
    "Launch mode requires the exact index,follow robots directive without duplicate or conflicting tokens.");
  const canonicalTag = matches(/<link\b[^>]*>/gi).map((match) => match[0]).find((tag) => attribute(tag, "rel").toLowerCase() === "canonical");
  check(isAbsoluteHttps(canonicalTag ? attribute(canonicalTag, "href") : ""), "Launch mode requires an absolute HTTPS canonical URL.");
  check(isAbsoluteHttps(metaContent("property", "og:url")), "Launch mode requires an absolute HTTPS og:url.");
  check(isAbsoluteHttps(metaContent("property", "og:image")), "Launch mode requires an absolute HTTPS og:image.");
  check(existsSync(resolve(root, "sitemap.xml")), "Launch mode requires website/sitemap.xml.");
  const termsFiles = ["LICENSE", "LICENSE.md", "LICENSE.txt", "COPYING", "COPYING.md", "TERMS.md", "EULA.md"];
  check(termsFiles.some((name) => existsSync(resolve(repoRoot, name))), "Launch mode requires a root license or explicit use-terms file.");
} else {
  check(hasExactRobotsPolicy(robots, ["noindex", "nofollow"]),
    "Prelaunch mode requires the exact noindex,nofollow guard without duplicate or conflicting tokens.");
}

const stylesheet = stylesheets.length === 1 && stylesheets[0].exists ? readFileSync(stylesheets[0].path, "utf8") : "";
const script = scripts.length === 1 && scripts[0].exists ? readFileSync(scripts[0].path, "utf8") : "";
const readableFontSize = (value) => {
  const normalized = value.trim();
  const supported = /^\d+(?:\.\d+)?px$/i.test(normalized) ||
    /^clamp\(\s*\d+(?:\.\d+)?px\s*,\s*(?:\d+(?:\.\d+)?(?:px|vw|vh)|min\(\s*\d+(?:\.\d+)?vw\s*,\s*\d+(?:\.\d+)?vh\s*\))\s*,\s*\d+(?:\.\d+)?px\s*\)$/i.test(normalized);
  const pixelSizes = matches(/\d+(?:\.\d+)?px/gi, normalized).map((match) => Number.parseFloat(match[0]));
  return supported && pixelSizes.length > 0 && pixelSizes.every((size) => size >= 12);
};
const isCssWhitespace = (character) => character === " " || character === "\t" ||
  character === "\n" || character === "\r" || character === "\f";
const isCssHexDigit = (character) => character !== undefined && /^[0-9a-f]$/i.test(character);
const isCssNameCharacter = (character) => character !== undefined &&
  (/[a-z0-9_-]/i.test(character) || character.codePointAt(0) >= 0x80);

function skipCssComment(value, start) {
  const end = value.indexOf("*/", start + 2);
  return end < 0 ? { index: value.length, complete: false } : { index: end + 2, complete: true };
}

function skipCssString(value, start) {
  const quote = value[start];
  let index = start + 1;
  while (index < value.length) {
    const character = value[index];
    if (character === quote) return { index: index + 1, complete: true };
    if (character === "\n" || character === "\r" || character === "\f") {
      return { index, complete: false };
    }
    if (character === "\\") {
      index += 1;
      if (index >= value.length) return { index, complete: false };
      if (value[index] === "\r" && value[index + 1] === "\n") index += 2;
      else index += 1;
      continue;
    }
    index += 1;
  }
  return { index, complete: false };
}

function readCssEscape(value, start) {
  let index = start + 1;
  if (index >= value.length || value[index] === "\n" || value[index] === "\r" || value[index] === "\f") {
    return { index, decoded: "", complete: false };
  }
  if (!isCssHexDigit(value[index])) {
    const decoded = value[index];
    return { index: index + 1, decoded, complete: true };
  }
  let hex = "";
  while (index < value.length && hex.length < 6 && isCssHexDigit(value[index])) {
    hex += value[index];
    index += 1;
  }
  if (isCssWhitespace(value[index])) {
    if (value[index] === "\r" && value[index + 1] === "\n") index += 2;
    else index += 1;
  }
  const codePoint = Number.parseInt(hex, 16);
  const decoded = codePoint === 0 || codePoint > 0x10ffff || (codePoint >= 0xd800 && codePoint <= 0xdfff)
    ? "\ufffd"
    : String.fromCodePoint(codePoint);
  return { index, decoded, complete: true };
}

function readCssIdentifier(value, start) {
  let index = start;
  let decoded = "";
  while (index < value.length) {
    if (isCssNameCharacter(value[index])) {
      decoded += value[index];
      index += 1;
      continue;
    }
    if (value[index] !== "\\") break;
    const escaped = readCssEscape(value, index);
    if (!escaped.complete) return { index: escaped.index, decoded, complete: false };
    decoded += escaped.decoded;
    index = escaped.index;
  }
  return { index, decoded, complete: decoded.length > 0 };
}

function skipCssTrivia(value, start) {
  let index = start;
  while (index < value.length) {
    if (isCssWhitespace(value[index])) {
      index += 1;
      continue;
    }
    if (value[index] === "/" && value[index + 1] === "*") {
      const comment = skipCssComment(value, index);
      if (!comment.complete) return comment;
      index = comment.index;
      continue;
    }
    break;
  }
  return { index, complete: true };
}

function skipUnquotedCssUrl(value, start) {
  let index = start;
  while (index < value.length) {
    const character = value[index];
    if (character === ")") return { index: index + 1, complete: true };
    if (isCssWhitespace(character)) {
      while (isCssWhitespace(value[index])) index += 1;
      return value[index] === ")"
        ? { index: index + 1, complete: true }
        : { index, complete: false };
    }
    if (character === "\\") {
      const escaped = readCssEscape(value, index);
      if (!escaped.complete) return { index: escaped.index, complete: false };
      index = escaped.index;
      continue;
    }
    if (character === "\"" || character === "'" || character === "(" ||
        character === "\n" || character === "\r" || character === "\f") {
      return { index, complete: false };
    }
    index += 1;
  }
  return { index, complete: false };
}

function scanCssItem(value, start) {
  let index = start;
  let parentheses = 0;
  let brackets = 0;
  while (index < value.length) {
    const character = value[index];
    if (character === "/" && value[index + 1] === "*") {
      const comment = skipCssComment(value, index);
      if (!comment.complete) return { index: comment.index, terminator: "", complete: false };
      index = comment.index;
      continue;
    }
    if (character === "\"" || character === "'") {
      const string = skipCssString(value, index);
      if (!string.complete) return { index: string.index, terminator: "", complete: false };
      index = string.index;
      continue;
    }
    if (isCssNameCharacter(character) || character === "\\") {
      const identifier = readCssIdentifier(value, index);
      if (!identifier.complete) return { index: identifier.index, terminator: "", complete: false };
      if (identifier.decoded.toLowerCase() === "url" && value[identifier.index] === "(") {
        let contentStart = identifier.index + 1;
        while (isCssWhitespace(value[contentStart])) contentStart += 1;
        if (value[contentStart] !== "\"" && value[contentStart] !== "'") {
          const url = skipUnquotedCssUrl(value, contentStart);
          if (!url.complete) return { index: url.index, terminator: "", complete: false };
          index = url.index;
          continue;
        }
      }
      index = identifier.index;
      continue;
    }
    if (character === "(") parentheses += 1;
    else if (character === ")") {
      if (parentheses === 0) return { index, terminator: "", complete: false };
      parentheses -= 1;
    } else if (character === "[") brackets += 1;
    else if (character === "]") {
      if (brackets === 0) return { index, terminator: "", complete: false };
      brackets -= 1;
    } else if (parentheses === 0 && brackets === 0 && (character === ";" || character === "{" || character === "}")) {
      return { index, terminator: character, complete: true };
    }
    index += 1;
  }
  return { index, terminator: "", complete: parentheses === 0 && brackets === 0 };
}

function inspectFontSizeDeclarations(value) {
  let index = 0;
  let depth = 0;
  let atItemStart = false;
  let lexicallyComplete = true;
  let discovered = 0;
  const values = [];

  while (index < value.length) {
    const trivia = skipCssTrivia(value, index);
    if (!trivia.complete) {
      lexicallyComplete = false;
      break;
    }
    index = trivia.index;
    if (index >= value.length) break;

    if (depth > 0 && value[index] === "}") {
      depth -= 1;
      index += 1;
      atItemStart = depth > 0;
      continue;
    }
    if (depth > 0 && value[index] === ";") {
      index += 1;
      atItemStart = true;
      continue;
    }

    let property = null;
    let valueStart = index;
    if (depth > 0 && atItemStart && (isCssNameCharacter(value[index]) || value[index] === "\\")) {
      const identifier = readCssIdentifier(value, index);
      if (!identifier.complete) {
        lexicallyComplete = false;
        break;
      }
      const afterIdentifier = skipCssTrivia(value, identifier.index);
      if (!afterIdentifier.complete) {
        lexicallyComplete = false;
        break;
      }
      if (value[afterIdentifier.index] === ":") {
        property = identifier.decoded.toLowerCase();
        const afterColon = skipCssTrivia(value, afterIdentifier.index + 1);
        if (!afterColon.complete) {
          if (property === "font-size") discovered += 1;
          lexicallyComplete = false;
          break;
        }
        valueStart = afterColon.index;
      }
    }

    const item = scanCssItem(value, valueStart);
    if (!item.complete || !item.terminator) {
      if (property === "font-size") discovered += 1;
      lexicallyComplete = false;
      break;
    }
    if (item.terminator === "{") {
      depth += 1;
      index = item.index + 1;
      atItemStart = true;
      continue;
    }
    if (property === "font-size") {
      discovered += 1;
      values.push(value.slice(valueStart, item.index).trim());
    }
    if (item.terminator === ";") {
      index = item.index + 1;
      atItemStart = depth > 0;
      continue;
    }
    if (depth === 0) {
      lexicallyComplete = false;
      break;
    }
    depth -= 1;
    index = item.index + 1;
    atItemStart = depth > 0;
  }

  return { lexicallyComplete: lexicallyComplete && depth === 0, discovered, values };
}

const fontSizeInspection = inspectFontSizeDeclarations(stylesheet);
const fontSizeDeclarations = fontSizeInspection.values;
check(fontSizeInspection.lexicallyComplete,
  "The stylesheet must not contain an unterminated comment or string.");
check(fontSizeInspection.discovered === fontSizeDeclarations.length,
  "Every discovered font-size declaration must be parsed and validated.");
check(fontSizeDeclarations.length > 0 && fontSizeDeclarations.every(readableFontSize),
  "Readable site text must use a supported font-size with no pixel bound below 12px.");
check([
  "11px",
  "calc(8px + 1vw)",
  "clamp(12px, calc(8px + 1vw), 14px)",
  "clamp(12px, 1vw, 11px)",
  "clamp(8px, min(1vw, 2vh), 14px)",
  "clamp(12px, min(1vw, 2em), 14px)",
  "0.75rem",
].every((value) => !readableFontSize(value)),
  "The font-size guard must fail closed for sub-12px and unsupported computed values.");
check([
  ".good{font-size:12px;}.bad{font-size : 8px;}",
  ".good{font-size:12px;}.bad{font-size:8px}",
  String.raw`.good{font-size:12px}.bad{font-\73ize:8px}`,
  ".good{font-size:12px}.outer{.inner{color:red}font-size:8px}",
].every((fixture) => {
  const inspection = inspectFontSizeDeclarations(fixture);
  return inspection.lexicallyComplete && inspection.discovered === 2 &&
    inspection.values.length === inspection.discovered &&
    !inspection.values.every(readableFontSize);
}), "The font-size declaration parser must reject whitespace, closing-brace, escaped-name, and nested-rule bypasses.");
check([
  "/*font-size:8px*/.a{font-size:12px;}",
  '.a{content:";}/*";font-size:12px;}',
  ".a{background:url(a/*b);font-size:12px;}",
].every((fixture) => {
  const inspection = inspectFontSizeDeclarations(fixture);
  return inspection.lexicallyComplete && inspection.discovered === 1 &&
    inspection.values.length === 1 && readableFontSize(inspection.values[0]);
}), "The font-size declaration parser must ignore comments, strings, and unquoted URL token contents.");
check([
  ".a{/*",
  '.a{content:"unterminated',
  '.a{content:"raw newline\nclosed later";font-size:12px;}',
].every((fixture) => !inspectFontSizeDeclarations(fixture).lexicallyComplete),
"The font-size declaration parser must fail closed on unterminated comments and strings.");
const malformedFontSizeFixture = inspectFontSizeDeclarations(`{font-size:${" ".repeat(32768)}`);
check(!malformedFontSizeFixture.lexicallyComplete && malformedFontSizeFixture.discovered === 1 &&
  malformedFontSizeFixture.values.length === 0,
"The font-size declaration parser must scan large malformed values deterministically and fail closed.");
check(["#stage", ".motion", ".course", ".choice", ".search", ".steps", ".ways", ".code button"]
  .every((control) => stylesheet.includes(`.no-js ${control}`)),
"CSS must hide the controls that do nothing without JavaScript.");
check(/\.no-js \[hidden\]\s*\{[^}]*display:\s*block/i.test(stylesheet), "Without JavaScript every answer and every example must be in view.");
check(stylesheet.includes(".motion-paused *"), "CSS must pause continuous animation in the global motion-paused state.");
check(reducedMotionKeepsPictureVisible("@media (prefers-reduced-motion: reduce) { #stage { opacity: 1; } }"),
  "The reduced-motion guard must accept a visible still picture.");
check(!reducedMotionKeepsPictureVisible("@media (prefers-reduced-motion: reduce) { html #stage { display: none !important; } }"),
  "The reduced-motion guard must reject a hidden picture.");
check(!reducedMotionKeepsPictureVisible("@media (prefers-reduced-motion: reduce) { #stage { opacity: 1; } } @media (prefers-reduced-motion: reduce) { #stage { visibility: hidden; } }"),
  "The reduced-motion guard must inspect every matching media block.");
check(reducedMotionKeepsPictureVisible("@media (prefers-reduced-motion: reduce) { #stage-note, [href='#stage'] { display: none; } }"),
  "The reduced-motion guard must not mistake another name for the picture.");
check(reducedMotionKeepsPictureVisible(stylesheet), "Reduced-motion visitors must still see the picture.");
check(/let paused = calmQuery\.matches \|\| store\.get\(\);/.test(script) &&
  /calmQuery\.addEventListener\('change', \(\) => setPaused\(calmQuery\.matches \|\| store\.get\(\)\)\)/.test(script),
"The motion state must combine the live media preference with the visitor's own choice.");
check(/if \(\(!paused \|\| [^)]*\) && !document\.hidden\) raf = requestAnimationFrame\(frame\);/.test(script),
  "The frame loop must rest while motion is paused and while the page is hidden.");
check(/catch \(error\) \{[^}]*flat\(\);/.test(script) && /'webglcontextlost', \(e\) => \{[^}]*flat\(\);/.test(script),
  "Without WebGL 2, or when its context is lost, the page must fall back to its stills.");
check(/navigator\.clipboard\.writeText[\s\S]*?catch \{[\s\S]*?selection\.addRange\(range\);[\s\S]*?button\.textContent = 'Selected'/.test(script),
  "When the clipboard is not available, the copy button must select the text and say so.");
check(/classList\.replace\('no-js', 'js'\);[\s\S]*?window\.__phoenixReady = true/.test(script), "Successful initialization must reveal JavaScript controls before setting the readiness marker.");
check(!/<script>[^<]*classList\.replace\("no-js", "js"\)/i.test(html), "Inline markup must not disable the fallback before the external script loads.");

if (failures.length) {
  console.error(`Website ${launchMode ? "launch" : "prelaunch"} verification failed (${failures.length}/${checks} checks):`);
  failures.forEach((failure) => console.error(`- ${failure}`));
  process.exit(1);
}

console.log(`Website ${launchMode ? "launch" : "prelaunch"} verification passed (${checks} checks).`);
