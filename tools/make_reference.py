"""Generates a program-like test signal and its reference loudness.

The reference comes from pyloudnorm (an independent BS.1770-4 implementation),
so comparing it with the meter checks our own DSP rather than ourselves.
"""

import numpy as np
from scipy.io import wavfile
from scipy.io.wavfile import write as wav_write
import pyloudnorm

FS = 48000
OUT = "reference_signal.wav"


def segment(seconds, level_db, seed):
    n = int(FS * seconds)
    t = np.arange(n) / FS
    rng = np.random.default_rng(seed)

    sig = np.zeros(n)
    for k, (ratio, amp) in enumerate([(1, 1.0), (2, 0.6), (3, 0.35), (4.5, 0.2), (6, 0.12)]):
        sig += amp * np.sin(2 * np.pi * 110 * ratio * t + rng.uniform(0, 2 * np.pi))

    sig *= 0.6 + 0.4 * np.sin(2 * np.pi * 0.7 * t)
    sig += 0.05 * rng.standard_normal(n)
    sig /= np.max(np.abs(sig))

    target = 10 ** (level_db / 20)
    sig *= target / np.sqrt(np.mean(sig ** 2))
    return sig


parts = [
    segment(6, -40, 1),
    segment(14, -18, 2),
    np.zeros(int(FS * 4)),
    segment(10, -28, 3),
    segment(6, -14, 4),
]

left = np.concatenate(parts)
right = np.concatenate([segment(6, -40, 11), segment(14, -18, 12), np.zeros(int(FS * 4)),
                        segment(10, -28, 13), segment(6, -14, 14)])

stereo = np.stack([left, right], axis=1)
peak = np.max(np.abs(stereo))
print(f"peak before normalise: {20 * np.log10(peak):.2f} dBFS")
if peak >= 1.0:
    stereo /= peak * 1.02

pcm = np.clip(np.round(stereo * 32767), -32768, 32767).astype(np.int16)
wav_write(OUT, FS, pcm)

rate, data = wavfile.read(OUT)
audio = data.astype(np.float64) / 32768.0
print(f"file: {OUT}  {rate} Hz  {audio.shape[1]} ch  {audio.shape[0] / rate:.2f} s")

meter = pyloudnorm.Meter(rate, block_size=0.4)
integrated = meter.integrated_loudness(audio)
print(f"pyloudnorm integrated: {integrated:.2f} LUFS")
print(f"peak sample: {20 * np.log10(np.max(np.abs(audio))):.2f} dBFS")
