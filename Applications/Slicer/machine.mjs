export const machine = Object.freeze({
  name: 'Creality Ender-5 Pro',
  width: 220,
  depth: 220,
  height: 300,
  nozzle: 0.4,
  filament: 1.75,
  // The left strip is reserved for the purge lines at X3 and X3.6.
  plate: Object.freeze({ left: 6, right: 218, front: 2, back: 218, gap: 4 }),
});

export const materials = Object.freeze({
  PLA: Object.freeze({ nozzle: 200, bed: 60, speed: 50, fan: 100 }),
  PETG: Object.freeze({ nozzle: 235, bed: 75, speed: 35, fan: 40 }),
});

export const layerHeights = Object.freeze([0.12, 0.20, 0.24]);
export const defaultSettings = Object.freeze({ material: 'PLA', layerHeight: 0.20, infill: 20 });
export const maxTriangles = 2_000_000;
export const maxStlBytes = 128 * 1024 * 1024;
