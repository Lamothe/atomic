const assert = require('node:assert/strict');
const { test } = require('node:test');
const { configureSiteUserAgents } = require('../src/site-user-agents.cjs');

test('BOM compatibility is scoped to its HTTPS hosts and removes only the Electron token', () => {
  let beforeSend;
  configureSiteUserAgents({ onBeforeSendHeaders(filter, listener) {
    assert.deepEqual(filter.urls, ['https://bom.gov.au/*', 'https://www.bom.gov.au/*']);
    beforeSend = listener;
  } });
  const requestHeaders = {
    'user-agent': 'Mozilla/5.0 Chrome/156.0.8078.159 Electron/45.8.2 Safari/537.36',
    'Accept-Language': 'en-AU'
  };
  beforeSend({ requestHeaders }, result => assert.deepEqual(result, { requestHeaders: {
    'user-agent': 'Mozilla/5.0 Chrome/156.0.8078.159 Safari/537.36',
    'Accept-Language': 'en-AU'
  } }));
  assert.match(requestHeaders['user-agent'], /Electron\/45\.8\.2/);
  beforeSend({ requestHeaders: { 'User-Agent': 'Chrome/156.0.8078.159' } }, result => assert.deepEqual(result, {}));
  beforeSend({ requestHeaders: {} }, result => assert.deepEqual(result, {}));
});
