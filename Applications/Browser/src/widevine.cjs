class WidevinePlayback {
  static forRuntime(components, experimental) {
    // ECS v46 and later wait for an explicit start instead of auto-installing the CDM.
    if (!experimental || typeof components?.start !== 'function' ||
        typeof components.whenReady !== 'function' || !components.WIDEVINE_CDM_ID) return null;
    return new WidevinePlayback(components);
  }

  constructor(components) {
    this.components = components;
    this.status = 'off';
    this.version = '';
  }

  async start(enabled) {
    if (enabled !== true) return;
    let timer;
    try {
      const [component] = await Promise.race([
        this.components.whenReady([this.components.WIDEVINE_CDM_ID]),
        new Promise((_, reject) => { timer = setTimeout(() => reject(new Error('Widevine setup timed out.')), 15_000); })
      ]);
      if (!component?.version) throw new Error('No active Widevine version was reported.');
      this.version = component.version;
      this.status = 'ready';
    } catch (error) {
      this.status = 'failed';
      console.warn('ATOMIC Widevine:', error.message);
    } finally {
      clearTimeout(timer);
    }
  }

  state(preference) {
    const enabled = preference === true;
    const active = this.status !== 'off';
    return { enabled, restartRequired: enabled !== active, status: this.status, version: this.version };
  }
}

module.exports = { WidevinePlayback };
