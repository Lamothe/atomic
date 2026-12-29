const assert = require('node:assert/strict');
const { mkdtempSync, rmSync } = require('node:fs');
const { tmpdir } = require('node:os');
const path = require('node:path');
const { test } = require('node:test');
const { permissionOrigin, SitePermissions } = require('../src/permissions.cjs');
const { Preferences } = require('../src/profile.cjs');

const origin = 'https://example.org';
const notifications = 'notifications';

function profile(t) {
  const directory = mkdtempSync(path.join(tmpdir(), 'atomic-permissions-'));
  t.after(() => rmSync(directory, { recursive: true, force: true }));
  return () => new SitePermissions(new Preferences(directory));
}

test('promptable site permissions use exact HTTPS origins', t => {
  assert.equal(permissionOrigin('https://EXAMPLE.ORG:443/page'), origin);
  assert.equal(permissionOrigin('https://example.org:8443/page'), 'https://example.org:8443');
  assert.equal(permissionOrigin('http://example.org'), null);
  assert.equal(permissionOrigin('https://user@example.org'), null);
  assert.equal(permissionOrigin('atomic://ui/index.html'), null);
  const permissions = profile(t)();
  assert.equal(permissions.offer({}, null, notifications), false);
  assert.equal(permissions.offer({}, origin, 'clipboard-read'), false);
});

test('notices are deduplicated, scoped to a tab and discarded on document replacement', t => {
  const permissions = profile(t)();
  const tab = {};
  assert.equal(permissions.allowed(origin, notifications), false);
  assert.equal(permissions.offer(tab, origin, notifications), true);
  assert.equal(permissions.offer(tab, origin, notifications), false);
  assert.equal(permissions.offer(tab, origin, 'media'), true);
  const notice = permissions.notice(tab, origin);
  assert.equal(notice.permission, notifications);
  assert.equal(permissions.notice({}, origin), null);
  assert.equal(permissions.notice(tab, 'https://other.example.org'), null);
  assert.equal(permissions.decide({}, origin, notice.id, 'allow'), false);
  assert.equal(permissions.decide(tab, 'https://other.example.org', notice.id, 'allow'), false);
  assert.equal(permissions.decide(tab, origin, notice.id, 'dismiss'), true);
  assert.equal(permissions.offer(tab, origin, notifications), false);
  assert.equal(permissions.notice(tab, origin).permission, 'media');
  permissions.forget(tab);
  assert.equal(permissions.notice(tab, origin), null);
  assert.equal(permissions.offer(tab, origin, notifications), true);
  assert.equal(permissions.decide(tab, origin, notice.id, 'allow'), false);
  assert.equal(permissions.allowed(origin, notifications), false);
});

test('allow applies to future requests for the exact permission and only for the session', t => {
  const reopen = profile(t);
  const permissions = reopen();
  const tab = {};
  const otherTab = {};
  permissions.offer(tab, origin, notifications);
  permissions.offer(otherTab, origin, notifications);
  assert.equal(permissions.decide(tab, origin, permissions.notice(tab, origin).id, 'allow'), true);
  assert.equal(permissions.allowed(origin, notifications), true);
  assert.equal(permissions.allowed(origin, 'media'), false);
  assert.equal(permissions.allowed('https://www.example.org', notifications), false);
  assert.equal(permissions.allowed('https://example.org:8443', notifications), false);
  assert.equal(permissions.notice(otherTab, origin), null);
  assert.equal(permissions.offer({}, origin, notifications), false);
  assert.equal(reopen().allowed(origin, notifications), false);
});

test('don’t ask again persists across sessions and can be reset without granting access', t => {
  const reopen = profile(t);
  const firstSession = reopen();
  const tab = {};
  const otherTab = {};
  firstSession.offer(tab, origin, notifications);
  firstSession.offer(otherTab, origin, notifications);
  assert.equal(firstSession.decide(tab, origin, firstSession.notice(tab, origin).id, 'block'), true);
  assert.equal(firstSession.notice(otherTab, origin), null);
  const permissions = reopen();
  assert.deepEqual(permissions.blocked(), [{ origin, permission: notifications, label: 'Notifications' }]);
  assert.equal(permissions.allowed(origin, notifications), false);
  assert.equal(permissions.offer(tab, origin, notifications), false);
  assert.equal(permissions.offer(tab, origin, 'media'), true);
  assert.equal(permissions.offer(otherTab, 'https://other.example.org', notifications), true);
  assert.equal(permissions.reset(origin, 'media'), false);
  assert.equal(permissions.reset(origin, notifications), true);
  assert.equal(permissions.allowed(origin, notifications), false);
  assert.equal(permissions.offer(tab, origin, notifications), true);
  const nextSession = reopen();
  assert.deepEqual(nextSession.blocked(), []);
  assert.equal(nextSession.offer(tab, origin, notifications), true);
});
