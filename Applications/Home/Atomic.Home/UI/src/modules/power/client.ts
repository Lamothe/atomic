export interface PowerDevice { id: string; name: string; isReachable: boolean; isOn: boolean | null }
export interface PowerApi {
  devices: (signal?: AbortSignal) => Promise<PowerDevice[]>;
  setPower: (id: string, isOn: boolean, signal?: AbortSignal) => Promise<PowerDevice>;
}
/** Small capability controller: independent of amp protocols and hub providers. */
export class PowerControl {
  devices: PowerDevice[] = [];
  selectedId = '';
  busy = false;
  fresh = false;
  error = '';
  private disposed = false;
  private readonly abort = new AbortController();
  constructor(private readonly api: PowerApi, private readonly changed: () => void) {}
  get selected(): PowerDevice | undefined { return this.devices.find(device => device.id === this.selectedId); }
  select(id: string): void { if (this.busy) return; this.selectedId = id; this.error = ''; this.changed(); }
  async refresh(): Promise<void> {
    if (this.busy || this.disposed) return;
    this.busy = true; this.changed();
    try { const devices = await this.api.devices(this.abort.signal); if (!this.disposed) { this.devices = devices; this.fresh = true; this.error = ''; } }
    catch { if (!this.disposed) { this.fresh = false; this.error = 'Power devices unavailable'; } }
    finally { this.busy = false; if (!this.disposed) this.changed(); }
  }
  async setPower(isOn: boolean): Promise<void> {
    const device = this.selected;
    if (this.disposed || this.busy || !this.fresh || !device?.isReachable || device.isOn === null) return;
    this.busy = true; this.changed();
    try {
      const updated = await this.api.setPower(device.id, isOn, this.abort.signal);
      if (!this.disposed) {
        if (updated.id !== device.id || !updated.isReachable || updated.isOn !== isOn) throw new Error('Unverified state');
        this.devices = this.devices.map(item => item.id === updated.id ? updated : item); this.error = '';
      }
    } catch { if (!this.disposed) { this.fresh = false; this.error = 'Power change could not be verified'; } }
    finally { this.busy = false; if (!this.disposed) this.changed(); }
  }
  dispose(): void { this.disposed = true; this.abort.abort(); }
}
