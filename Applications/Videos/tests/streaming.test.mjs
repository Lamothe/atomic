import assert from "node:assert/strict";
import { mkdtempSync, writeFileSync, existsSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { isServicePage, migrateLegacyProfile, parseStreamingArg } from "../desktop/streaming.mjs";

test("each service accepts only its own HTTPS pages as top-level navigation", () => {
  for (const url of ["https://www.netflix.com/browse", "https://netflix.com/login", "https://help.netflix.com/"]) {
    assert.equal(isServicePage("netflix", url), true, url);
  }
  for (const url of ["https://www.crunchyroll.com/", "https://crunchyroll.com/premium", "https://static.crunchyroll.com/x"]) {
    assert.equal(isServicePage("crunchyroll", url), true, url);
  }
  for (const [service, url] of [
    ["netflix", "https://www.crunchyroll.com/"],
    ["crunchyroll", "https://www.netflix.com/browse"],
    ["netflix", "http://www.netflix.com/"],
    ["netflix", "https://www.netflix.com:8443/"],
    ["netflix", "https://netflix.com.example.org/"],
    ["netflix", "https://notnetflix.com/"],
    ["crunchyroll", "https://crunchyroll.com@other.org/"],
    ["crunchyroll", "https://www.fake-crunchyroll.com/"],
    ["netflix", "file:///tmp/video"],
    ["netflix", "not a url"],
    ["unknown", "https://www.netflix.com/"],
  ]) {
    assert.equal(isServicePage(service, url), false, `${service} ${url}`);
  }
});

test("the streaming launch argument selects a known service only", () => {
  assert.equal(parseStreamingArg(["electron", ".", "--streaming=netflix"]), "netflix");
  assert.equal(parseStreamingArg(["--streaming", "crunchyroll"]), "crunchyroll");
  assert.equal(parseStreamingArg(["--streaming=hulu"]), null);
  assert.equal(parseStreamingArg([]), null);
});

test("the legacy Netflix profile is copied only into an empty partition", () => {
  const source = mkdtempSync(join(tmpdir(), "legacy-netflix-"));
  const dest = mkdtempSync(join(tmpdir(), "videos-partition-"));
  writeFileSync(join(source, "Cookies"), "session");
  assert.equal(migrateLegacyProfile("netflix", source, dest), true);
  assert.equal(existsSync(join(dest, "Cookies")), true);
  // A partition that already has cookies (a Videos sign-in) is never overwritten.
  assert.equal(migrateLegacyProfile("netflix", source, dest), false);
  assert.equal(migrateLegacyProfile("netflix", join(dest, "missing"), dest), false);
});
