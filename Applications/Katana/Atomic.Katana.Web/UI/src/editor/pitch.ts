const lowestFrequency = 45;
const highestFrequency = 1500;
const noteNames = ['C', 'C♯', 'D', 'D♯', 'E', 'F', 'F♯', 'G', 'G♯', 'A', 'A♯', 'B'];

export function createPitchDetector(sampleRate: number, frameSize: number) {
  const firstLag = Math.ceil(sampleRate / highestFrequency);
  const lastLag = Math.floor(sampleRate / lowestFrequency);
  const windowSize = frameSize - lastLag - 1;

  return (samples: Float32Array): number | null => {
    let sum = 0;
    let squares = 0;
    for (const sample of samples) {
      sum += sample;
      squares += sample * sample;
    }
    const mean = sum / samples.length;
    if (squares / samples.length - mean * mean < 0.001 ** 2) return null;

    // YIN: find the first strong minimum in the normalized difference curve.
    // Taking the first minimum avoids choosing a multiple of the string's period.
    let totalDifference = 0;
    let left = 1;
    let middle = 1;
    for (let lag = 1; lag <= lastLag + 1; lag++) {
      let squaredDifference = 0;
      for (let index = 0; index < windowSize; index++) {
        const delta = samples[index]! - samples[index + lag]!;
        squaredDifference += delta * delta;
      }
      totalDifference += squaredDifference;
      const right = totalDifference > 0 ? squaredDifference * lag / totalDifference : 1;

      const period = lag - 1;
      if (period >= firstLag && middle < 0.15 && middle <= left && middle < right) {
        const adjustment = (left - right) / (2 * (left + right - 2 * middle));
        return sampleRate / (period + adjustment);
      }
      left = middle;
      middle = right;
    }
    return null;
  };
}

export function closestNote(frequency: number) {
  const pitch = 69 + 12 * Math.log2(frequency / 440);
  const note = Math.round(pitch);
  return {
    name: noteNames[note % 12]!,
    octave: Math.floor(note / 12) - 1,
    cents: Math.round((pitch - note) * 100),
  };
}
