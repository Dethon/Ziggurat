"""The spectra PS4 was trained on, as torch computes them: 512-point frames every 128 samples, centred, the ends
mirrored."""
import numpy as np

SIZE, HOP = 512, 128
_k = 2 * np.pi * np.arange(SIZE) / SIZE
_HANN = .5 - .5 * np.cos(_k)
_HAMMING = .54 - .46 * np.cos(_k)
PRE_EMPHASIS = .97


def _frames(audio):
    padded = np.pad(audio.astype(np.float64), SIZE // 2, mode="reflect")
    return np.lib.stride_tricks.sliding_window_view(padded, SIZE)[::HOP]


def stft(audio):
    """(257, frames) real and imaginary parts."""
    spec = np.fft.rfft(_frames(audio) * _HANN, axis=1).T
    return spec.real.astype(np.float32), spec.imag.astype(np.float32)


def istft(real, imag, length):
    frames = np.fft.irfft((real + 1j * imag).T, SIZE, axis=1) * _HANN
    total = SIZE + HOP * (len(frames) - 1)
    audio, weight = np.zeros(total), np.zeros(total)
    for i, frame in enumerate(frames):
        audio[i * HOP:i * HOP + SIZE] += frame
        weight[i * HOP:i * HOP + SIZE] += _HANN ** 2
    kept = slice(SIZE // 2, SIZE // 2 + length)
    out = audio[kept] / np.maximum(weight[kept], 1e-11)
    return np.pad(out, (0, length - len(out))).astype(np.float32)


def power(audio):
    """(257, frames) of an enrolment, pre-emphasised and under PS4's other window."""
    emphasised = np.concatenate([audio[:1] - PRE_EMPHASIS * audio[1:2], audio[1:] - PRE_EMPHASIS * audio[:-1]])
    return (np.abs(np.fft.rfft(_frames(emphasised) * _HAMMING, axis=1).T) ** 2).astype(np.float32)
