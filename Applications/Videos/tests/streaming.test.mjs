import assert from "node:assert/strict";
import { mkdtempSync, writeFileSync, existsSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { SERVICES, isServicePage, migrateLegacyProfile, parseStreamingArg } from "../desktop/streaming.mjs";

test("Netflix and Crunchyroll accept only their own HTTPS pages as top-level navigation", () => {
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

test("Jellyfin accepts only its own pinned videos.atomic.lan origin as top-level navigation", () => {
  for (const url of [
    "https://videos.atomic.lan/",
    "https://videos.atomic.lan/web/",
    "https://videos.atomic.lan/web/index.html#!/home",
    "https://videos.atomic.lan/Items?foo=bar",
  ]) {
    assert.equal(isServicePage("jellyfin", url), true, url);
  }
  for (const url of [
    "http://videos.atomic.lan/",
    "https://videos.atomic.lan:8443/",
    "https://www.videos.atomic.lan/",
    "https://ai.atomic.lan/",
    "http://platinum:8096/",
    "https://platinum:8096/",
    "http://192.168.86.78:8096/",
    "https://videos.atomic.lan@evil.example.org/",
    "https://evilvideos.atomic.lan/",
    "https://www.netflix.com/browse",
    "file:///tmp/video",
  ]) {
    assert.equal(isServicePage("jellyfin", url), false, url);
  }
  assert.equal(SERVICES.jellyfin.home, "https://videos.atomic.lan/");
  assert.equal(isServicePage("jellyfin", SERVICES.jellyfin.home), true);
  // Jellyfin serves its own files without DRM, so it must never wait on or
  // warn about Widevine; Netflix and Crunchyroll still require it.
  assert.equal(SERVICES.jellyfin.requiresWidevine, false);
  assert.equal(SERVICES.netflix.requiresWidevine, true);
  assert.equal(SERVICES.crunchyroll.requiresWidevine, true);
});

test("YouTube allows its own HTTPS pages and the exact Google sign-in origin", () => {
  for (const url of [
    "https://www.youtube.com/",
    "https://youtube.com/watch?v=test",
    "https://consent.youtube.com/",
    "https://accounts.google.com/ServiceLogin",
  ]) {
    assert.equal(isServicePage("youtube", url), true, url);
  }
  for (const url of [
    "http://www.youtube.com/",
    "https://www.youtube.com:8443/",
    "https://notyoutube.com/",
    "https://youtube.com.example.org/",
    "https://youtube.com@example.org/",
    "https://www.google.com/",
    "http://accounts.google.com/",
    "https://accounts.google.com:8443/",
    "https://other.accounts.google.com/",
    "https://accounts.google.com.example.org/",
    "blob:https://accounts.google.com/test",
  ]) {
    assert.equal(isServicePage("youtube", url), false, url);
  }
  for (const service of ["netflix", "crunchyroll", "jellyfin"]) {
    assert.equal(isServicePage(service, "https://accounts.google.com/"), false, service);
  }
  assert.equal(SERVICES.youtube.home, "https://www.youtube.com/");
  assert.equal(SERVICES.youtube.requiresWidevine, false);
});

test("the streaming launch argument selects a known service only", () => {
  assert.equal(parseStreamingArg(["electron", ".", "--streaming=netflix"]), "netflix");
  assert.equal(parseStreamingArg(["--streaming", "crunchyroll"]), "crunchyroll");
  assert.equal(parseStreamingArg(["--streaming=jellyfin"]), "jellyfin");
  assert.equal(parseStreamingArg(["--streaming=youtube"]), "youtube");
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
