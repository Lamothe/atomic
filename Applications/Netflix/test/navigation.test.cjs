const assert = require('node:assert/strict');
const { test } = require('node:test');
const { home, isNetflixPage } = require('../navigation.cjs');

test('the viewer accepts ordinary HTTPS Netflix pages and rejects off-site navigation', () => {
  for (const url of [home, 'https://netflix.com/login', 'https://www.netflix.com:443/watch/123', 'https://help.netflix.com/']) {
    assert.equal(isNetflixPage(url), true, url);
  }
  for (const url of ['http://www.netflix.com/', 'https://www.netflix.com:8443/', 'https://netflix.com.example.org/',
    'https://notnetflix.com/', 'https://netflix.com@other.org/', 'https://someone@netflix.com/',
    'https://www.nflxvideo.net/', 'file:///tmp/video', 'javascript:void(0)', 'not a url']) {
    assert.equal(isNetflixPage(url), false, url);
  }
});
