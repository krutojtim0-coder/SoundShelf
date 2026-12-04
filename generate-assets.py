from pathlib import Path
import math
import random
import struct
import wave
import zlib

project = Path(__file__).resolve().parent
arms = (10, 18, 28, 18, 10)
fill = (189, 242, 125)
base = (33, 48, 30)
size = 64
pixels = bytearray()
for y in range(size):
    pixels.append(0)
    for x in range(size):
        # Antialias the outer rounded square and rounded waveform bars.
        rgba = [0, 0, 0, 0]
        for sx in (.125, .375, .625, .875):
            for sy in (.125, .375, .625, .875):
                px, py = x + sx, y + sy
                d = math.hypot(max(15 - px, 0, px - 49), max(15 - py, 0, py - 49))
                if d > 13.5:
                    continue
                note = any(math.hypot(px - (16 + i * 8), max(abs(py - 32) - height / 2 + 2, 0)) <= 2
                           for i, height in enumerate(arms))
                color = fill if note else base
                for c, value in enumerate((*color, 255)):
                    rgba[c] += value
        if rgba[3]:
            for c in range(3):
                rgba[c] = round(rgba[c] * 255 / rgba[3])
        rgba[3] = round(rgba[3] / 16)
        pixels.extend(rgba)

def chunk(kind, value):
    payload = kind + value
    return struct.pack('>I', len(value)) + payload + struct.pack('>I', zlib.crc32(payload))

png = (b'\x89PNG\r\n\x1a\n' + chunk(b'IHDR', struct.pack('>2I5B', size, size, 8, 6, 0, 0, 0))
       + chunk(b'IDAT', zlib.compress(bytes(pixels))) + chunk(b'IEND', b''))
(project / 'SoundShelf.ico').write_bytes(struct.pack('<3H4B2H2I', 0, 1, 1, size, size, 0, 0, 1, 32, len(png), 22) + png)
sample_rate = 48000
rng = random.Random(27)
tau = 2 * math.pi

def signal(t):
    step, local = divmod(t, 0.16)
    freq = (523.25, 659.25, 783.99)[min(int(step), 2)]
    envelope = min(1, local / 0.01) * math.exp(-local * 17) * min(1, (0.16 - local) / 0.018)
    return envelope * (0.34 * math.sin(tau * freq * local) + 0.09 * math.sin(tau * freq * 2 * local))

def click(t):
    return min(1, t / 0.002) * (0.36 * math.exp(-t * 95) * rng.uniform(-1, 1)
            + 0.24 * math.exp(-t * 38) * math.sin(tau * (350 * t - 240 * t * t)))

def rise(t):
    phase = (190 * t + 355 * t * t) * tau
    envelope = math.sin(math.pi * t / 0.70) ** 1.4
    return envelope * (0.27 * math.sin(phase) + 0.10 * math.sin(2 * phase))

for synth, duration in ((signal, 0.48), (click, 0.28), (rise, 0.70)):
    frames = b''.join(struct.pack('<h', round(32767 * synth(i / sample_rate)))
                      for i in range(round(sample_rate * duration)))
    with wave.open(str(project / 'demo' / f'{synth.__name__}.wav'), 'wb') as out:
        out.setparams((1, 2, sample_rate, 0, 'NONE', 'not compressed'))
        out.writeframes(frames)
