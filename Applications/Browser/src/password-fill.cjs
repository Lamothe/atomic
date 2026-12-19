// Runs in an isolated world in the top-level frame.
function pageLogin({ origin, url, automatic, chosen, credential, waitForForm }) {
  const onPage = () => window === window.top && location.origin === origin && location.href === url &&
    (!automatic || document.visibilityState === 'visible');
  const autocomplete = field => field.autocomplete.toLowerCase().split(/\s+/);
  const sameOrigin = address => URL.parse(address?.trim() || location.href, document.baseURI)?.origin === origin;

  function editable(field) {
    if (field.matches(':disabled, [readonly]') || !field.getClientRects().length ||
        getComputedStyle(field).visibility !== 'visible') return false;
    if (!automatic) return true;
    if (!field.checkVisibility({ opacityProperty: true, visibilityProperty: true })) return false;
    const { left, right, top, bottom } = field.getBoundingClientRect();
    const x = (Math.max(0, left) + Math.min(innerWidth, right)) / 2;
    const y = (Math.max(0, top) + Math.min(innerHeight, bottom)) / 2;
    return x >= 0 && x < innerWidth && y >= 0 && y < innerHeight && document.elementFromPoint(x, y) === field;
  }

  function fieldsFor(password) {
    const form = password.form;
    if (form && !sameOrigin(form.getAttribute('action'))) return null;
    const fields = form ? [...form.elements] : [...document.querySelectorAll('input')].filter(field => !automatic || !field.form);
    const accountFields = fields.filter(field => field instanceof HTMLInputElement &&
      ['text', 'email', 'tel'].includes(field.type) && editable(field));
    const login = accountFields.find(field => autocomplete(field).includes('username')) ||
      accountFields.find(field => /email|user|login/i.test(field.name + field.id)) ||
      accountFields.find(field => [
        field.name, field.id, field.placeholder, field.getAttribute('aria-label'),
        ...Array.from(field.labels || [], label => label.textContent)
      ].some(label => /\b(?:member(?:ship)?|customer|client)[\s_-]*(?:number|no\.?|id)\b/i.test(label))) ||
      (!automatic && accountFields[0]);

    if (automatic) {
      const passwords = fields.filter(field => field instanceof HTMLInputElement && field.type === 'password' &&
        (autocomplete(field).includes('new-password') || editable(field)));
      if (passwords.length !== 1 || (!chosen && password.value)) return null;
      const submitters = fields.filter(field => (field instanceof HTMLButtonElement || field instanceof HTMLInputElement) &&
        ['submit', 'image'].includes(field.type) && !field.matches(':disabled'));
      const overrides = [...document.querySelectorAll('input[formaction], button[formaction]')]
        .filter(field => form && field.form === form && !field.matches(':disabled') && ['submit', 'image'].includes(field.type));
      if (overrides.some(field => !sameOrigin(field.getAttribute('formaction')))) return null;
      const declared = autocomplete(password).includes('current-password');
      const labels = submitters.map(field => (field.textContent || field.value).trim());
      const signIn = form && login && (
        labels.some(label => /\b(?:sign\s*in|log\s*in|log\s*on)\b/i.test(label)) ||
        (!labels.some(label => /\b(?:sign\s*up|register|create\s+account|reset\s+password)\b/i.test(label)) &&
          /(?:^|\/)(?:log[-_]?in|sign[-_]?in|sessions?|authenticate)(?:[/.]|$)/i.test(location.pathname + '/'))
      );
      if (!declared && !signIn) return null;
      if (credential && !chosen && login?.value && login.value !== credential.username) return null;
    }

    if (credential?.username && !login) return null;
    return { login, password };
  }

  function findFields() {
    if (!onPage()) return null;
    const passwords = [...document.querySelectorAll('input[type=password]')]
      .filter(field => !autocomplete(field).includes('new-password') && editable(field));
    if (!automatic) return passwords.length ? fieldsFor(passwords[0]) : null;
    const matches = passwords.map(fieldsFor).filter(Boolean);
    return matches.length === 1 ? matches[0] : null;
  }

  const fields = findFields();
  if (credential) {
    if (!fields) return false;
    const values = [[fields.password, credential.password]];
    if (fields.login && credential.username && fields.login.value !== credential.username) {
      values.unshift([fields.login, credential.username]);
    }
    const setValue = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set;
    for (const [field, value] of values) setValue.call(field, value);
    for (const [field] of values) {
      field.dispatchEvent(new Event('input', { bubbles: true }));
      field.dispatchEvent(new Event('change', { bubbles: true }));
    }
    return true;
  }

  if (fields || !waitForForm || !onPage()) return Boolean(fields);
  // A sign-in form can be rendered after the main document finishes loading.
  return new Promise(resolve => {
    let frame;
    const observer = new MutationObserver(schedule);
    const timeout = setTimeout(() => finish(false), 8000);
    function finish(found) {
      observer.disconnect();
      cancelAnimationFrame(frame);
      clearTimeout(timeout);
      document.removeEventListener('visibilitychange', check);
      document.removeEventListener('scroll', schedule, true);
      window.removeEventListener('pagehide', stop);
      resolve(found);
    }
    function check() {
      frame = undefined;
      if (!onPage()) finish(false);
      else if (findFields()) finish(true);
    }
    function schedule() {
      if (frame === undefined) frame = requestAnimationFrame(check);
    }
    function stop() { finish(false); }
    observer.observe(document, { subtree: true, childList: true, attributes: true,
      attributeFilter: ['class', 'style', 'hidden', 'type', 'autocomplete', 'disabled', 'readonly'] });
    document.addEventListener('visibilitychange', check);
    document.addEventListener('scroll', schedule, true);
    window.addEventListener('pagehide', stop, { once: true });
  });
}

function runPasswordFill(contents, options) {
  return contents.executeJavaScriptInIsolatedWorld(1001, [{
    code: `(${pageLogin.toString()})(${JSON.stringify(options)})`
  }]);
}

module.exports = { runPasswordFill };
