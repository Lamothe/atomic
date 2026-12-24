import { apiGet, apiPut } from '../../services/api';
import type { PowerApi, PowerDevice } from './client';

export function createPowerApi(): PowerApi {
  return {
    devices: signal => apiGet<PowerDevice[]>('capabilities/power/devices', signal),
    setPower: (id, isOn, signal) => apiPut<PowerDevice>(`capabilities/power/devices/${encodeURIComponent(id)}`, { isOn }, signal),
  };
}
