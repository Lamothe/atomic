import { apiGet, apiPost } from "./api";

export interface DeviceDto {
  id: string;
  relationId: string | null;
  name: string;
  deviceType: string;
  isReachable: boolean;
  isOn: boolean | null;
  currentTemperature: number | null;
  currentHumidity: number | null;
  roomName: string | null;
  remoteLinks: string[];
}

export interface LightStatusDto {
  deviceId: string;
  name: string;
  isOn: boolean;
  brightness: number | null;
  colorTemperature: number | null;
  hue: number | null;
  saturation: number | null;
  isReachable: boolean;
}

export interface VoiceDto {
  id: string;
  name: string;
  accent: string;
  gender: string;
}

export const getHubStatus = (): Promise<{ data: { isPaired: boolean }; success: boolean }> =>
  apiGet("atomic-home/hub-status");

export const startPairing = (): Promise<{
  data: { code: string; message: string };
  success: boolean;
}> => apiPost("atomic-home/pair");

export const confirmPairing = (): Promise<{
  data: { success: boolean; message: string };
  success: boolean;
}> => apiPost("atomic-home/pair/confirm");

export const getDevices = (): Promise<{ data: DeviceDto[]; success: boolean }> =>
  apiGet("atomic-home/devices");

export const getLightStatus = (id: string): Promise<{ data: LightStatusDto; success: boolean }> =>
  apiGet(`atomic-home/devices/${id}`);

export const turnOn = (
  id: string,
  brightness?: number,
): Promise<{ data: LightStatusDto; success: boolean }> => {
  const qs = brightness != null ? `?brightness=${brightness}` : "";
  return apiPost(`atomic-home/lights/${id}/on${qs}`);
};

export const turnOff = (id: string): Promise<{ data: LightStatusDto; success: boolean }> =>
  apiPost(`atomic-home/lights/${id}/off`);

export const toggle = (id: string): Promise<{ data: LightStatusDto; success: boolean }> =>
  apiPost(`atomic-home/lights/${id}/toggle`);

export const dim = (
  id: string,
  brightness: number,
): Promise<{ data: LightStatusDto; success: boolean }> =>
  apiPost(`atomic-home/lights/${id}/dim`, { brightness });

export const setTemperature = (
  id: string,
  kelvin: number,
): Promise<{ data: LightStatusDto; success: boolean }> =>
  apiPost(`atomic-home/lights/${id}/temperature`, { kelvin });

export const setColor = (
  id: string,
  r: number,
  g: number,
  b: number,
): Promise<{ data: LightStatusDto; success: boolean }> =>
  apiPost(`atomic-home/lights/${id}/color`, { r, g, b });

export interface OutletStatusDto {
  deviceId: string;
  name: string;
  isOn: boolean;
  isReachable: boolean;
}

export const toggleOutlet = (id: string): Promise<{ data: OutletStatusDto; success: boolean }> =>
  apiPost(`atomic-home/outlets/${id}/toggle`);

export const getVoices = (): Promise<{ data: VoiceDto[]; success: boolean }> =>
  apiGet("atomic-home/voices");

export const announce = (
  message: string,
  voice?: string,
): Promise<{ data: { id: string; message: string }; success: boolean }> =>
  apiPost("atomic-home/announce", { message, voice });
