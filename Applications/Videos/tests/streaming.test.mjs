import assert from "node:assert/strict";
import { mkdtempSync, writeFileSync, existsSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { SERVICES, isServicePage, migrateLegacyProfile, parseStreamingArg } from "../desktop/streaming.mjs";

test("each public service accepts only its own HTTPS pages as top-level navigation", () => {
  for (const url of ["https://www.netflix.com/browse", "https://netflix.com/login", "https://help.netflix.com/"]) {
    assert.equal(isServicePage("netflix", url), true, url);
  }
  for (const url of ["https://www.crunchyroll.com/", "https://crunchyroll.com/premium", "https://static.crunchyroll.com/x"]) {
    assert.equal(isServicePage("crunchyroll", url), true, url);
  }
  for (const [service, url] of [
    ["netflix", "https://www.crunchyroll.com/"],
    ["jellyfin", "https://www.netflix.com/browse"],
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

test("Jellyfin accepts only its own pinned platinum origin as top-level navigation", () => {
  for (const url of [
    "http://platinum:8096/",
    "http://platinum:8096/web/",
    "http://platinum:8096/web/index.html#!/home",
    "http://platinum:8096/Items?foo=bar",
  ]) {
    assert.equal(isServicePage("jellyfin", url), true, url);
  }
  for (const url of [
    "https://platinum:8096/",
    "http://platinum/",
    "http://platinum:8920/",
    "http://192.168.86.78:8096/",
    "http://pt:8096/",
    "http://platinum.local:8096/",
    "http://platinum:8096@evil.example.org/",
    "http://evilplatinum:8096/",
    "https://www.netflix.com/browse",
    "file:///tmp/video",
  ]) {
    assert.equal(isServicePage("jellyfin", url), false, url);
  }
  assert.equal(SERVICES.jellyfin.home, "http://platinum:8096/");
  assert.equal(isServicePage("jellyfin", SERVICES.jellyfin.home), true);
  // Jellyfin serves its own files without DRM, so it must never wait on or
  // warn about Widevine; the public services still require it.
  assert.equal(SERVICES.jellyfin.requiresWidevine, false);
  assert.equal(SERVICES.netflix.requiresWidevine, true);
  assert.equal(SERVICES.crunchyroll.requiresWidevine, true);
});

test("the streaming launch argument selects a known service only", () => {
  assert.equal(parseStreamingArg(["electron", ".", "--streaming=netflix"]), "netflix");
  assert.equal(parseStreamingArg(["--streaming", "crunchyroll"]), "crunchyroll");
  assert.equal(parseStreamingArg(["--streaming=jellyfin"]), "jellyfin");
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
