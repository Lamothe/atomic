type WaveformBuffer = Pick<AudioBuffer, 'numberOfChannels' | 'length' | 'sampleRate' | 'getChannelData'>;

const blockSize = 256;
const peakCache = new WeakMap<WaveformBuffer, Float32Array>();

/** Draw one min/max range per visible pixel, at the clip's current time scale. */
export function waveformPath(buffer: WaveformBuffer, offset: number, duration: number, width: number, left: number, right: number): string {
  const channels = Array.from({ length: buffer.numberOfChannels }, (_, channel) => buffer.getChannelData(channel));
  let peaks = peakCache.get(buffer);
  if (!peaks) {
    peaks = new Float32Array(Math.ceil(buffer.length / blockSize) * 2);
    peaks.fill(NaN);
    peakCache.set(buffer, peaks);
  }
  const first = Math.floor(offset * buffer.sampleRate);
  const end = Math.min(buffer.length, Math.ceil((offset + duration) * buffer.sampleRate));
  const framesPerPixel = duration * buffer.sampleRate / width;
  const upper: string[] = [];
  const lower: string[] = [];

  for (let pixel = left; pixel < right && first < end; pixel++) {
    let frame = Math.min(end - 1, Math.floor(offset * buffer.sampleRate + pixel * framesPerPixel));
    const limit = Math.min(end, Math.max(frame + 1, Math.floor(offset * buffer.sampleRate + (pixel + 1) * framesPerPixel)));
    let low = Infinity;
    let high = -Infinity;
    while (frame < limit) {
      if (frame % blockSize === 0 && frame + blockSize <= limit) {
        const index = frame / blockSize * 2;
        if (Number.isNaN(peaks[index])) {
          let blockLow = Infinity;
          let blockHigh = -Infinity;
          for (const data of channels) {
            for (let sample = frame; sample < frame + blockSize; sample++) {
              blockLow = Math.min(blockLow, data[sample]);
              blockHigh = Math.max(blockHigh, data[sample]);
            }
          }
          peaks[index] = blockLow;
          peaks[index + 1] = blockHigh;
        }
        low = Math.min(low, peaks[index]);
        high = Math.max(high, peaks[index + 1]);
        frame += blockSize;
      } else {
        for (const data of channels) {
          low = Math.min(low, data[frame]);
          high = Math.max(high, data[frame]);
        }
        frame++;
      }
    }
    const x = pixel - left + 0.5;
    upper.push(`${x},${(24 - Math.max(-1, Math.min(1, high)) * 23).toFixed(2)}`);
    lower.push(`${x},${(24 - Math.max(-1, Math.min(1, low)) * 23).toFixed(2)}`);
  }

  return upper.length ? `M${upper.join(' ')} L${lower.reverse().join(' ')} Z` : '';
}
