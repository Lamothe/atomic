/* global AudioWorkletProcessor, registerProcessor, currentFrame */
// No monitoring: input is captured, while silent output keeps the graph running.
class AtomicCapture extends AudioWorkletProcessor {
  constructor(options) {
    super();
    this.meterOnly = options.processorOptions.meterOnly === true;
    this.channel = options.processorOptions.channel;
    this.startFrame = options.processorOptions.startFrame;
    this.maxFrames = options.processorOptions.maxFrames;
    this.total = 0;
    this.firstFrame = null;
    this.used = 0;
    this.peak = 0;
    this.done = false;
    this.buffers = Array.from({ length: this.channel === -1 ? 2 : 1 }, () => new Float32Array(4096));
    this.port.onmessage = event => { if (event.data === 'stop') this.finish(); };
  }
  flush() {
    if (!this.used) return;
    const chunks = this.buffers.map(buffer => buffer.slice(0, this.used));
    this.port.postMessage({ type: 'chunk', channels: chunks, frame: this.firstFrame }, chunks.map(chunk => chunk.buffer));
    this.used = 0;
  }
  finish() {
    if (this.done) return;
    if (!this.meterOnly) this.flush();
    this.done = true;
    this.port.postMessage({ type: 'ended' });
  }
  process(inputs) {
    if (this.done) return false;
    const input = inputs[0];
    if (!input?.length) return true;
    for (let frame = 0; frame < input[0].length; frame++) {
      if (currentFrame + frame < this.startFrame) continue;
      if (this.firstFrame === null) this.firstFrame = currentFrame + frame;
      if (this.total >= this.maxFrames) { this.finish(); return false; }
      for (let channel = 0; channel < this.buffers.length; channel++) {
        const source = this.channel === -1 ? channel : this.channel;
        const value = input[source]?.[frame] ?? 0;
        if (!this.meterOnly) this.buffers[channel][this.used] = value;
        this.peak = Math.max(this.peak, Math.abs(value));
      }
      this.total++; this.used++;
      if (this.used === 4096) { if (this.meterOnly) this.used = 0; else this.flush(); this.port.postMessage({ type: 'meter', peak: this.peak }); this.peak = 0; }
    }
    return true;
  }
}
registerProcessor('atomic-audio-capture', AtomicCapture);
