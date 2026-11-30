// The microphone tap for audio-layer.js, on the audio thread: it gathers the 128-sample render quanta into
// 4096-sample chunks (a quarter of a second at 16 kHz) and posts each one to the page. Nothing is kept.
class MicTap extends AudioWorkletProcessor {
  constructor() {
    super();
    this.chunk = new Float32Array(4096);
    this.filled = 0;
  }

  process(inputs) {
    const samples = inputs[0]?.[0];
    if (samples) {
      let read = 0;
      while (read < samples.length) {
        const take = Math.min(samples.length - read, this.chunk.length - this.filled);
        this.chunk.set(samples.subarray(read, read + take), this.filled);
        this.filled += take;
        read += take;
        if (this.filled === this.chunk.length) {
          this.port.postMessage(this.chunk, [this.chunk.buffer]);
          this.chunk = new Float32Array(4096);
          this.filled = 0;
        }
      }
    }
    return true;
  }
}

registerProcessor('powatch-mic-tap', MicTap);
