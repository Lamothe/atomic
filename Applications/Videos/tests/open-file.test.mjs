import assert from "node:assert/strict";
import { test } from "node:test";
import { pathToFileURL } from "node:url";
import { parseOpenFileArg } from "../desktop/open-file.mjs";

const cwd = "/home/viewer/Downloads";

test("launching Videos without a file leaves the library and streaming launchers available", () => {
  assert.equal(parseOpenFileArg(["electron", ".", "--streaming=jellyfin"], cwd), null);
  assert.equal(parseOpenFileArg(["electron", ".", "--open-file"], cwd), null);
});

test("keeps the selected filename intact and resolves paths in the caller's directory", () => {
  const name = "--clip #1 50% café 's.mkv";
  assert.deepEqual(parseOpenFileArg(["electron", ".", "--open-file", name], cwd), { path: `${cwd}/${name}` });
});

test("converts a file URI without confusing encoded characters with URL syntax", () => {
  const path = "/media/USB/测试 #100%.mp4";
  assert.deepEqual(parseOpenFileArg(["--open-file", pathToFileURL(path).href], cwd), { path });
  assert.deepEqual(parseOpenFileArg(["--open-file", path], cwd), { path });
});

test("rejects non-local and malformed URIs", () => {
  for (const uri of ["smb://server/video.mp4", "https://example.test/video.mp4", "file://server/video.mp4", "file:///video%zz.mp4"]) {
    assert.equal(parseOpenFileArg(["--open-file", uri], cwd)?.error, "Choose a local video file.");
  }
});
