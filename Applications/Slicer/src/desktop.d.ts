interface SliceSettings {
  material: 'PLA' | 'PETG';
  layerHeight: number;
  infill: number;
}

interface Window {
  slicer: {
    exportGcode(request: { meshes: Float32Array[]; settings: SliceSettings; name: string }): Promise<{
      filename?: string;
      layers?: number;
      cancelled?: boolean;
      error?: string;
    }>;
    cancelExport(): Promise<void>;
    onProgress(callback: (stage: string) => void): () => void;
  };
}
